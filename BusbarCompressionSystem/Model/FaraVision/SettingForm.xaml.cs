using BusbarCompressionSystem.Model.FaraVision.Tool;
using BusbarCompressionSystem.ViewModel;
using HalconDotNet;
using Microsoft.Win32;
using Panuon.WPF.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Runtime.InteropServices; // 用于GDI句柄管理

namespace BusbarCompressionSystem.Model.FaraVision
{


    /// <summary>
    /// SettingForm.xaml 的交互逻辑
    /// </summary>
    public partial class SettingForm : WindowX
    {
        /// <summary>
        /// 释放GDI句柄，防止句柄泄漏
        /// </summary>
        [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
        private static extern bool DeleteObject(IntPtr hObject);

        ViewModelLocator vml;
        ToolModel t = null;


        bool selectbroi = false;
        bool selectproi = false;
        bool selectdroi = false;
        bool selectmeasureobject1roi = false;
        bool selectmeasureobject2roi = false;
        bool selectlinedetectroi = false;

        // 线段ROI绘制状态（两次点击模式）
        private bool _lineDrawingInProgress = false;  // 是否正在绘制线段（已点击第一个点）
        private System.Windows.Point _lineStartPoint;  // 线段起点
        private System.Windows.Threading.DispatcherTimer _metrologyPreviewTimer;  // Metrology参数变更防抖定时器
        
        // 圆形ROI绘制状态（点击圆心 + 拖动半径模式）
        private bool _circleDrawingInProgress = false;  // 是否正在绘制圆形（已点击圆心）
        private System.Windows.Point _circleCenter;  // 圆心位置
        private System.Windows.Shapes.Ellipse _previewCircle;  // 预览圆形控件
        private bool _isFirstCircleClick = true;  // 是否是第一次点击（记录圆心），用于区分MouseUp事件

        /// <summary>
        /// 只读查看模式：允许浏览参数与执行测试类操作，禁止写回 ToolModel、ROI 或模板图片。
        /// 由主界面在未开启动态密码编辑权限时传入；编辑模式保持原有参数配置与审计口径。
        /// </summary>
        private readonly bool _isReadOnly;

        private static readonly HashSet<string> ReadOnlyAllowedTestButtonNames = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(DimensionApply),
            nameof(DimensionApply_Pic),
            nameof(DimensionMeasureApply),
            nameof(DimensionMeasureApply_Pic),
            nameof(LineDetectApply),
            nameof(LineDetectApply_Pic),
        };

        public SettingForm(bool isReadOnly = false)
        {
            _isReadOnly = isReadOnly;
            InitializeComponent();
            vml = this.FindResource("Locator") as ViewModelLocator;
            t = (ToolModel)DataContext;
        }

        /// <summary>
        /// 窗体加载时初始化尺寸测量UI与ROI显示，避免工具切换后的状态残留
        ///
        /// 业务场景：
        /// - 用户从主界面打开工具配置窗口，或在多个工具间切换时触发
        /// - 需要根据当前工具的配置状态，同步UI控件的显示状态
        ///
        /// 核心逻辑（职责分离设计）：
        /// 1. 同步ROI类型设置（根据测量类型自动设置Line/Circle）
        /// 2. 更新参数面板的显隐状态（线段参数/圆形参数）
        /// 3. 刷新WPF Canvas上的ROI叠加层（矩形/线段/圆形框）
        /// 4. 清理临时绘制状态（避免上次绘制的残留）
        /// 5. 清空HALCON窗口（避免工具切换时的旧图像叠加）
        ///
        /// 与其他模块关联：
        /// - ApplyMeasureTypeToROIType：同步测量类型与ROI类型
        /// - UpdateROIParamsUIVisibility：控制参数面板显隐
        /// - refreshrectangle：刷新WPF Canvas上的ROI框
        /// - ResetDrawingStates：清理绘制状态
        /// 只读查看模式下跳过会写回 ToolModel 的 ROI 类型同步，仅刷新界面展示与测试所需叠加层。
        /// </summary>
        private void WindowX_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_isReadOnly)
                {
                    if (DimensionCompensationPanel != null)
                    {
                        DimensionCompensationPanel.Visibility = Visibility.Visible;
                    }

                    // 按当前测量类型同步 ROI 类型（Line/Circle），无需用户再次切换下拉框
                    ApplyMeasureTypeToROIType();
                    t.NormalizeDimensionLineMetrologyParametersForProjectLoad(out _);
                    t.NormalizeDimensionCircleMetrologyParametersForProjectLoad(out _);

                    if (t.TestMode == TestModes.直线检测)
                    {
                        t.LineDetectROI.Type = ROIType.Line;
                    }

                    if (t.TestMode == TestModes.模板定位)
                    {
                        t.SendStatus = false;
                    }
                }

                // 同步参数区显隐
                UpdateROIParamsUIVisibility();

                // 刷新已保存的 ROI 叠加显示（仅WPF Canvas，不触发HALCON预览）
                refreshrectangle();

                // 清理临时绘制状态与按钮高亮
                ResetDrawingStates();

                // 清理 HALCON 预览残留，防止工具切换时出现旧图像叠加
                if (vml?.Main?.DataModel?.FaraVisionDataModel?.Settingmodel?.HWindow != null)
                {
                    vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow.ClearWindow();
                }

            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"窗口初始化失败: {ex.Message}");
            }
            finally
            {
                if (_isReadOnly)
                {
                    try
                    {
                        ApplyReadOnlyState();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"只读状态应用失败: {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// 将工具配置窗体切换为只读查看态：仅约束右侧工具参数面板内的可写控件，保留各检测模式的模板/照片测试入口。
        /// 图像预览区与 WindowX 标题栏（关闭、最小化、最大化）不在处理范围内。
        ///
        /// 调用时机与局限（重要）：
        /// - 窗口加载完成时调用一次，覆盖当时已渲染的可视化内容。
        /// - 参数页签内容来自 ContentTemplate，只有页签被选中时模板才展开、Slider/ComboBox 才实例化，
        ///   因此未激活页签与后续切换出的页签不在本次遍历范围内；
        ///   这些延迟创建的控件由 <see cref="DimensionMetrologyTabs_SelectionChanged"/> 在页签切换后补禁用。
        /// - 新增参数页签的 TabControl 必须挂接该 SelectionChanged，否则只读会话下会出现可拖动参数。
        /// </summary>
        private void ApplyReadOnlyState()
        {
            Title = "工具设置（只读查看）";
            if (DimensionCompensationPanel != null)
            {
                // 固定补偿属于受控校正参数，普通查看会话隐藏其数值。
                DimensionCompensationPanel.Visibility = Visibility.Collapsed;
            }
            ApplyReadOnlyToElement(ToolParameterPanel);
        }

        /// <summary>
        /// 递归禁用参数面板内可写控件，仅保留 <see cref="ReadOnlyAllowedTestButtonNames"/> 中的测试按钮可用。
        /// </summary>
        /// <param name="element">工具参数面板内的视觉树节点；不得传入窗体根节点或 WindowX 模板节点。</param>
        private void ApplyReadOnlyToElement(DependencyObject element)
        {
            if (element == null || ToolParameterPanel == null)
            {
                return;
            }

            int childCount = VisualTreeHelper.GetChildrenCount(element);
            for (int i = 0; i < childCount; i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                ApplyReadOnlyToControl(child);
                ApplyReadOnlyToElement(child);
            }
        }

        /// <summary>
        /// 按控件类型禁用单个可写控件。
        /// 从视觉树遍历中抽出，便于对单个已渲染控件重复调用（如页签切换后新增的可视内容）。
        /// 新增可写控件类型时只需在此处补充一处分支。
        /// </summary>
        /// <param name="child">待处理的控件节点；不在工具参数面板内或为标题栏控件时跳过。</param>
        private void ApplyReadOnlyToControl(DependencyObject child)
        {
            if (child == null || ToolParameterPanel == null)
            {
                return;
            }

            if (child is Button button)
            {
                if (IsWindowChromeControl(button))
                {
                    return;
                }

                if (IsVisualDescendantOf(button, ToolParameterPanel) &&
                    !ReadOnlyAllowedTestButtonNames.Contains(button.Name))
                {
                    button.IsEnabled = false;
                }
            }
            else if (child is TextBox textBox)
            {
                if (IsVisualDescendantOf(textBox, ToolParameterPanel))
                {
                    textBox.IsReadOnly = true;
                }
            }
            else if (child is ComboBox comboBox)
            {
                if (IsVisualDescendantOf(comboBox, ToolParameterPanel))
                {
                    comboBox.IsEnabled = false;
                }
            }
            else if (child is CheckBox checkBox)
            {
                if (IsVisualDescendantOf(checkBox, ToolParameterPanel))
                {
                    checkBox.IsEnabled = false;
                }
            }
            else if (child is Slider slider)
            {
                if (IsVisualDescendantOf(slider, ToolParameterPanel))
                {
                    slider.IsEnabled = false;
                }
            }
        }

        /// <summary>
        /// 判断控件是否位于 WindowX 标题栏模板内，避免只读处理误伤关闭、最小化等系统按钮。
        /// </summary>
        /// <param name="element">待检查的控件或其视觉树祖先链上的节点。</param>
        /// <returns>true 表示属于标题栏模板，应跳过只读禁用。</returns>
        private static bool IsWindowChromeControl(DependencyObject element)
        {
            while (element != null)
            {
                string typeName = element.GetType().FullName ?? string.Empty;
                if (typeName.IndexOf("Panuon.WPF.UI", StringComparison.Ordinal) >= 0 &&
                    typeName.IndexOf("Caption", StringComparison.Ordinal) >= 0)
                {
                    return true;
                }

                element = VisualTreeHelper.GetParent(element);
            }

            return false;
        }

        /// <summary>
        /// 判断目标节点是否位于指定容器节点的视觉树下级。
        /// </summary>
        /// <param name="element">待判断的控件节点。</param>
        /// <param name="ancestor">期望的上级容器节点，通常为工具参数面板根节点。</param>
        /// <returns>true 表示 element 是 ancestor 的视觉后代。</returns>
        private static bool IsVisualDescendantOf(DependencyObject element, DependencyObject ancestor)
        {
            while (element != null)
            {
                if (element == ancestor)
                {
                    return true;
                }

                element = VisualTreeHelper.GetParent(element);
            }

            return false;
        }

        /// <summary>
        /// 校验当前窗体是否允许执行会写回 ToolModel、ROI 或模板资源的操作。
        /// 测试类按钮在只读模式下仍可调用，不在此方法拦截范围内。
        /// </summary>
        /// <returns>true 表示可继续参数编辑流程；false 表示当前为只读查看，应中止写回。</returns>
        private bool EnsureEditable()
        {
            return !_isReadOnly;
        }

        /// <summary>
        /// 提交当前尺寸补偿输入框的待写回值。
        /// 动态密码到期可能在输入框仍获得焦点时触发权限回收；主窗口保存工程前调用此方法，保证屏幕上的最后一次补偿输入进入 ToolModel。
        /// 只读查看会话保持模型值和界面状态稳定。
        /// </summary>
        public void CommitDimensionCompensationEdit()
        {
            if (_isReadOnly || DimensionFixedCompensationTextBox == null)
            {
                return;
            }

            BindingExpression binding = DimensionFixedCompensationTextBox.GetBindingExpression(TextBox.TextProperty);
            binding?.UpdateSource();
        }

        /// <summary>
        /// 选择图片按钮点击事件（参数配置界面）
        /// 
        /// 业务场景：
        /// - 用户在配置工具参数时，需要选择标准样本图片用于ROI绘制、参数调试、校准等操作
        /// - 选中的图片会保存到项目目录，后续生产流程会加载该图片进行模板匹配
        /// 
        /// 核心逻辑：
        /// 1. 弹出文件选择对话框，限定.jpg格式
        /// 2. 调用LoadAndConvertImage加载图片并转换为HALCON和WPF格式
        /// 3. 保存图片副本到项目目录（{Prjdir}\{Name}\Tool{Index}.jpg）
        /// 4. 缩放图片适应窗口大小（zoom_all）
        /// 
        /// 与其他模块关联：
        /// - LoadAndConvertImage：统一图片加载逻辑，避免重复读取
        /// - refreshrectangle：刷新矩形/线段/圆形ROI的WPF显示控件
        /// - ResetDrawingStates：重置所有选择标志和绘制状态，确保交互流程正确
        /// </summary>
        private void Button_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            try
            {
                OpenFileDialog ofd = new OpenFileDialog();
                ofd.Filter = "*.jpg|*.jpg";
                if (ofd.ShowDialog() == true)
                {
                    string filename = ofd.FileName;

                    // 1. 加载并转换图片
                    if (!LoadAndConvertImage(filename))
                    {
                        return; // 加载失败，LoadAndConvertImage已显示错误提示
                    }

                    // 2. 保存图片到项目目录
                    string newfilename = $"{vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Prjdir}\\{vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Name}\\Tool{t.Index}.jpg";
                    string dir = System.IO.Path.GetDirectoryName(newfilename);
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.Copy(filename, newfilename, true);

                    // 3. 缩放图片以适应窗口
                    zoom_all();
                    
                    // 4. 刷新已保存的ROI显示（修复切换图片后ROI不显示的问题）
                    refreshrectangle();
                    
                    // 5. 重置绘制状态（修复无法重新绘制ROI的问题）
                    ResetDrawingStates();
                }
            }
            catch (Exception ex)
            {
                NoticeBox.Show(ex.Message, "错误", MessageBoxIcon.Error, true, 10000);
            }
            GC.Collect();
        }

        #region 画矩形

        private System.Windows.Point _downPoint;
        private bool _started = false;
        
        /// <summary>
        /// 统一的鼠标移动事件处理器（Canvas层MouseMove事件）
        /// 
        /// 职责：
        /// - 圆形ROI：鼠标移动时实时更新预览圆的半径
        /// - 线段ROI：鼠标移动时实时更新预览线的终点位置
        /// - 矩形ROI：鼠标拖动时实时更新矩形框的大小和位置
        /// 
        /// 调用链：
        /// ContentControl_MouseMove → rectange_MouseMove → [分支处理]
        /// </summary>
        private void rectange_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isReadOnly &&
                (_circleDrawingInProgress || _lineDrawingInProgress || _started ||
                 selectbroi || selectproi || selectdroi || selectmeasureobject1roi || selectmeasureobject2roi || selectlinedetectroi))
            {
                return;
            }

            // === 分支1：圆形ROI实时预览 ===
            if (_circleDrawingInProgress)
            {
                var currentPoint = e.GetPosition(show_image_canvas);
                // 计算当前半径
                double radius = Math.Sqrt(
                    Math.Pow(currentPoint.X - _circleCenter.X, 2) +
                    Math.Pow(currentPoint.Y - _circleCenter.Y, 2)
                );
                
                // 更新圆形预览
                UpdateCirclePreview(_circleCenter, radius);
                return;
            }
            
            // === 分支2：线段ROI实时预览 ===
            if (_lineDrawingInProgress && (selectmeasureobject1roi || selectmeasureobject2roi || selectlinedetectroi))
            {
                var currentPoint = e.GetPosition(show_image_canvas);

                if (selectmeasureobject1roi)
                {
                    LineMeasureObject1.X2 = currentPoint.X;
                    LineMeasureObject1.Y2 = currentPoint.Y;
                }
                else if (selectmeasureobject2roi)
                {
                    LineMeasureObject2.X2 = currentPoint.X;
                    LineMeasureObject2.Y2 = currentPoint.Y;
                }
                else if (selectlinedetectroi)
                {
                    LineLineDetect.X2 = currentPoint.X;
                    LineLineDetect.Y2 = currentPoint.Y;
                }
                return;
            }

            // === 分支3：矩形ROI拖动绘制实时预览 ===
            if (_started)
            {
                var point = e.GetPosition(show_image_canvas);
                var rect = new Rect(_downPoint, point);
                if (selectbroi)
                {
                    RectangleBarcode.Margin = new Thickness(rect.Left, rect.Top, 0, 0);
                    RectangleBarcode.Width = rect.Width;
                    RectangleBarcode.Height = rect.Height;
                }
                else if (selectproi)
                {
                    RectanglePosition.Margin = new Thickness(rect.Left, rect.Top, 0, 0);
                    RectanglePosition.Width = rect.Width;
                    RectanglePosition.Height = rect.Height;
                }
                else if (selectdroi)
                {
                    RectangleDimension.Margin = new Thickness(rect.Left, rect.Top, 0, 0);
                    RectangleDimension.Width = rect.Width;
                    RectangleDimension.Height = rect.Height;
                }
            }
        }

        /// <summary>
        /// 统一的鼠标按下事件处理器（Canvas层MouseDown事件）
        /// 
        /// 职责：
        /// - 圆形ROI：记录圆心位置，初始化预览控件
        /// - 线段ROI：记录起点位置，初始化预览线段
        /// - 矩形ROI：记录起点位置，标记拖动开始
        /// 
        /// 调用链：
        /// ContentControl_MouseLeftButtonDown → rectange_MouseDown → [分支处理]
        /// </summary>
        private void rectange_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_isReadOnly &&
                (selectbroi || selectproi || selectdroi || selectmeasureobject1roi || selectmeasureobject2roi || selectlinedetectroi))
            {
                return;
            }

            // === 分支1：圆形ROI第一次点击（记录圆心） ===
            if ((selectmeasureobject1roi && t.MeasureObject1ROI.Type == ROIType.Circle) ||
                (selectmeasureobject2roi && t.MeasureObject2ROI.Type == ROIType.Circle))
            {
                if (!_circleDrawingInProgress)
                {
                    // 第一次点击：记录圆心
                    var clickPoint = e.GetPosition(show_image_canvas);
                    _circleCenter = clickPoint;
                    _circleDrawingInProgress = true;
                    _isFirstCircleClick = true;  // 标记这是第一次点击
                    
                    // 初始化预览圆形控件
                    InitializeCirclePreview();
                }
                // 第二次点击在MouseUp中处理
                return;
            }
            
            // === 分支2：线段ROI第一次点击（记录起点） ===
            if ((selectmeasureobject1roi && t.MeasureObject1ROI.Type == ROIType.Line) ||
                (selectmeasureobject2roi && t.MeasureObject2ROI.Type == ROIType.Line) ||
                selectlinedetectroi)
            {
                var clickPoint = e.GetPosition(show_image_canvas);

                if (!_lineDrawingInProgress)
                {
                    // 第一次点击：记录起点
                    _lineStartPoint = clickPoint;
                    _lineDrawingInProgress = true;

                    // 更新Line控件起点
                    if (selectmeasureobject1roi)
                    {
                        LineMeasureObject1.X1 = clickPoint.X;
                        LineMeasureObject1.Y1 = clickPoint.Y;
                        LineMeasureObject1.X2 = clickPoint.X;  // 终点暂时与起点相同
                        LineMeasureObject1.Y2 = clickPoint.Y;
                    }
                    else if (selectmeasureobject2roi)
                    {
                        LineMeasureObject2.X1 = clickPoint.X;
                        LineMeasureObject2.Y1 = clickPoint.Y;
                        LineMeasureObject2.X2 = clickPoint.X;
                        LineMeasureObject2.Y2 = clickPoint.Y;
                    }
                    else if (selectlinedetectroi)
                    {
                        LineLineDetect.X1 = clickPoint.X;
                        LineLineDetect.Y1 = clickPoint.Y;
                        LineLineDetect.X2 = clickPoint.X;
                        LineLineDetect.Y2 = clickPoint.Y;
                    }
                }
                // 第二次点击在MouseUp中处理
                return;
            }

            // === 分支3：矩形ROI拖动开始（记录起点） ===
            if (selectproi || selectbroi || selectdroi)
            {
                _downPoint = e.GetPosition(show_image_canvas);
                _started = true;
            }
        }

        /// <summary>
        /// 统一的鼠标释放事件处理器（Canvas层MouseUp事件）
        /// 
        /// 设计说明：
        /// - 本方法作为Canvas的统一MouseUp事件处理器，根据当前激活的ROI选择标志，分发到对应的ROI完成逻辑
        /// - 支持三类ROI绘制模式：
        ///   1. 圆形ROI：两次点击模式（点圆心 → 点半径）
        ///   2. 线段ROI：两次点击模式（点起点 → 点终点）
        ///   3. 矩形ROI：拖动模式（按下拖动 → 释放完成），用于二维码/位置/面积检测
        /// 
        /// 重构建议：
        /// - 当前方法职责过多（150+ 行），建议拆分为：
        ///   - HandleCircleROIMouseUp() - 圆形ROI完成处理
        ///   - HandleLineROIMouseUp() - 线段ROI完成处理
        ///   - HandleRectangleROIMouseUp() - 矩形ROI完成处理
        /// - 主方法仅负责分发调用，提升可读性和可维护性
        /// 
        /// 调用链：
        /// ContentControl_MouseLeftButtonUp → rectange_MouseUp → [分支处理]
        /// </summary>
        private void rectange_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isReadOnly &&
                (selectbroi || selectproi || selectdroi || selectmeasureobject1roi || selectmeasureobject2roi || selectlinedetectroi ||
                 _circleDrawingInProgress || _lineDrawingInProgress || _started))
            {
                return;
            }

            // === 分支1：圆形ROI完成处理 ===
            if (_circleDrawingInProgress && (selectmeasureobject1roi || selectmeasureobject2roi))
            {
                // 如果是第一次点击的MouseUp，忽略它，等待用户移动鼠标后的第二次点击
                if (_isFirstCircleClick)
                {
                    _isFirstCircleClick = false;  // 标记下次点击为第二次
                    return;  // 忽略第一次点击的MouseUp
                }
                
                // 第二次点击：确定半径
                var endPoint = e.GetPosition(show_image_canvas);
                
                // 计算半径
                double radius = Math.Sqrt(
                    Math.Pow(endPoint.X - _circleCenter.X, 2) +
                    Math.Pow(endPoint.Y - _circleCenter.Y, 2)
                );
                
                // 检查半径是否有效（至少5像素）
                if (radius < 5)
                {
                    // 半径太小，忽略
                    RemoveCirclePreview();
                    _circleDrawingInProgress = false;
                    _isFirstCircleClick = true;  // 重置状态
                    return;
                }
                
                // 保存圆形ROI数据（Row=Y, Col=X）
                if (selectmeasureobject1roi)
                {
                    t.MeasureObject1ROI.CircleCenterRow = _circleCenter.Y;
                    t.MeasureObject1ROI.CircleCenterCol = _circleCenter.X;
                    t.MeasureObject1ROI.CircleRadius = radius;
                    
                    selectmeasureobject1roi = false;
                    SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
                }
                else if (selectmeasureobject2roi)
                {
                    t.MeasureObject2ROI.CircleCenterRow = _circleCenter.Y;
                    t.MeasureObject2ROI.CircleCenterCol = _circleCenter.X;
                    t.MeasureObject2ROI.CircleRadius = radius;
                    
                    selectmeasureobject2roi = false;
                    SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
                }
                
                // 清理WPF预览圆形
                RemoveCirclePreview();
                _circleDrawingInProgress = false;
                _isFirstCircleClick = true;  // 重置状态，准备下次绘制

                // 刷新UI上保存的ROI显示（包含新增的圆形ROI持久化显示）
                refreshrectangle();
                
                // 更新UI参数显示
                UpdateROIParamsUIVisibility();
                
                
                return;
            }
            
            // === 分支2：线段ROI完成处理 ===
            if (_lineDrawingInProgress && (selectmeasureobject1roi || selectmeasureobject2roi || selectlinedetectroi))
            {
                var endPoint = e.GetPosition(show_image_canvas);

                // 检查线段长度是否有效（至少5像素）
                double lineLength = Math.Sqrt(
                    Math.Pow(endPoint.X - _lineStartPoint.X, 2) +
                    Math.Pow(endPoint.Y - _lineStartPoint.Y, 2)
                );

                if (lineLength < 5)
                {
                    // 线段太短，忽略
                    _lineDrawingInProgress = false;
                    return;
                }

                // 保存线段ROI数据（Row=Y, Col=X）
                if (selectmeasureobject1roi)
                {
                    t.MeasureObject1ROI.Row1 = (int)_lineStartPoint.Y;
                    t.MeasureObject1ROI.Col1 = (int)_lineStartPoint.X;
                    t.MeasureObject1ROI.Row2 = (int)endPoint.Y;
                    t.MeasureObject1ROI.Col2 = (int)endPoint.X;

                    selectmeasureobject1roi = false;
                    SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
                }
                else if (selectmeasureobject2roi)
                {
                    t.MeasureObject2ROI.Row1 = (int)_lineStartPoint.Y;
                    t.MeasureObject2ROI.Col1 = (int)_lineStartPoint.X;
                    t.MeasureObject2ROI.Row2 = (int)endPoint.Y;
                    t.MeasureObject2ROI.Col2 = (int)endPoint.X;

                    selectmeasureobject2roi = false;
                    SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
                }
                else if (selectlinedetectroi)
                {
                    t.LineDetectROI.Type = ROIType.Line;
                    t.LineDetectROI.Row1 = (int)_lineStartPoint.Y;
                    t.LineDetectROI.Col1 = (int)_lineStartPoint.X;
                    t.LineDetectROI.Row2 = (int)endPoint.Y;
                    t.LineDetectROI.Col2 = (int)endPoint.X;

                    selectlinedetectroi = false;
                    SelectLineDetectROI.Background = System.Windows.Media.Brushes.Gray;
                }

                _lineDrawingInProgress = false;

                // 刷新UI显示（仅WPF Canvas叠加层）
                refreshrectangle();
                UpdateROIParamsUIVisibility();
              
                return;
            }

            // === 分支3：矩形ROI拖动完成处理（二维码/位置/面积检测） ===
            if (selectbroi)
            {
                _started = false;
                if (RectangleBarcode.Width == 0 || RectangleBarcode.Height == 0) { return; }
                if (double.IsNaN(RectangleBarcode.Width) || double.IsNaN(RectangleBarcode.Height)) { return; }
                t.BarCodeROI.Row1 = (int)RectangleBarcode.Margin.Top;
                t.BarCodeROI.Col1 = (int)RectangleBarcode.Margin.Left;
                t.BarCodeROI.Row2 = (int)(RectangleBarcode.Margin.Top + RectangleBarcode.Height);
                t.BarCodeROI.Col2 = (int)(RectangleBarcode.Margin.Left + RectangleBarcode.Width);
                selectbroi = false;
                SelectBarcodeROI.Background = selectproi ? System.Windows.Media.Brushes.OrangeRed : System.Windows.Media.Brushes.Gray;
            }
            else if (selectproi)
            {
                _started = false;
                if (RectanglePosition.Width == 0 || RectanglePosition.Height == 0) { return; }
                if (double.IsNaN(RectanglePosition.Width) || double.IsNaN(RectanglePosition.Height)) { return; }
                t.PositionROI.Row1 = (int)RectanglePosition.Margin.Top;
                t.PositionROI.Col1 = (int)RectanglePosition.Margin.Left;
                t.PositionROI.Row2 = (int)(RectanglePosition.Margin.Top + RectanglePosition.Height);
                t.PositionROI.Col2 = (int)(RectanglePosition.Margin.Left + RectanglePosition.Width);
                selectproi = false;
                SelectPositionROI.Background = selectproi ? System.Windows.Media.Brushes.Orange : System.Windows.Media.Brushes.Gray;
            }
            else if (selectdroi)
            {
                _started = false;
                if (RectangleDimension.Width == 0 || RectangleDimension.Height == 0) { return; }
                if (double.IsNaN(RectangleDimension.Width) || double.IsNaN(RectangleDimension.Height)) { return; }
                t.DimensionROI.Row1 = (int)RectangleDimension.Margin.Top;
                t.DimensionROI.Col1 = (int)RectangleDimension.Margin.Left;
                t.DimensionROI.Row2 = (int)(RectangleDimension.Margin.Top + RectangleDimension.Height);
                t.DimensionROI.Col2 = (int)(RectangleDimension.Margin.Left + RectangleDimension.Width);
                selectdroi = false;
                SelectDimensionROI.Background = selectdroi ? System.Windows.Media.Brushes.Orange : System.Windows.Media.Brushes.Gray;

            }

        }



        /// <summary>
        /// 刷新WPF Canvas上的ROI叠加层显示（根据保存的ROI参数更新UI控件）
        /// 
        /// 业务场景：
        /// - 绘制完ROI后，需要将已保存的ROI参数可视化显示在图片上
        /// - 切换工具时，需要加载并显示该工具已配置的ROI
        /// - 切换测量类型时，需要切换显示线段ROI或圆形ROI
        /// 
        /// 核心逻辑：
        /// 1. 刷新3个矩形ROI（二维码、位置检测、面积检测）的位置和尺寸
        /// 2. 刷新测量对象1的ROI（圆形或线段）
        /// 3. 刷新测量对象2的ROI（圆形或线段）
        /// 4. 所有ROI叠加在show_image_canvas上，不触发HALCON预览
        /// 
        /// 调用时机：
        /// - WindowX_Loaded、Button_Click、rectange_MouseUp、MeasureType_SelectionChanged等
        /// </summary>
        private void refreshrectangle()
        {
            try
            {

                var t = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool;
                // 刷新二维码ROI
                RectangleBarcode.Margin = new Thickness(t.BarCodeROI.Col1, t.BarCodeROI.Row1, 0, 0);
                RectangleBarcode.Width = t.BarCodeROI.Col2 - t.BarCodeROI.Col1;
                RectangleBarcode.Height = t.BarCodeROI.Row2 - t.BarCodeROI.Row1;

                // 刷新位置检测ROI
                RectanglePosition.Margin = new Thickness(t.PositionROI.Col1, t.PositionROI.Row1, 0, 0);
                RectanglePosition.Width = t.PositionROI.Col2 - t.PositionROI.Col1;
                RectanglePosition.Height = t.PositionROI.Row2 - t.PositionROI.Row1;

                // 刷新面积检测ROI
                RectangleDimension.Margin = new Thickness(t.DimensionROI.Col1, t.DimensionROI.Row1, 0, 0);
                RectangleDimension.Width = t.DimensionROI.Col2 - t.DimensionROI.Col1;
                RectangleDimension.Height = t.DimensionROI.Row2 - t.DimensionROI.Row1;

                // 刷新测量对象1 ROI
                if (t.MeasureObject1ROI.Type == ROIType.Circle && t.MeasureObject1ROI.CircleRadius > 0)
                {
                    LineMeasureObject1.Visibility = Visibility.Collapsed;
                    CircleMeasureObject1.Visibility = Visibility.Visible;
                    double r = t.MeasureObject1ROI.CircleRadius;
                    CircleMeasureObject1.Width = r * 2;
                    CircleMeasureObject1.Height = r * 2;
                    CircleMeasureObject1.Margin = new Thickness(
                        t.MeasureObject1ROI.CircleCenterCol - r,
                        t.MeasureObject1ROI.CircleCenterRow - r,
                        0, 0);
                }
                else
                {
                    // 线段/矩形模式：显示线段
                    LineMeasureObject1.Visibility = Visibility.Visible;
                    CircleMeasureObject1.Visibility = Visibility.Collapsed;
                    LineMeasureObject1.X1 = t.MeasureObject1ROI.Col1;
                    LineMeasureObject1.Y1 = t.MeasureObject1ROI.Row1;
                    LineMeasureObject1.X2 = t.MeasureObject1ROI.Col2;
                    LineMeasureObject1.Y2 = t.MeasureObject1ROI.Row2;
                }

                // 刷新测量对象2 ROI
                if (t.MeasureObject2ROI.Type == ROIType.Circle && t.MeasureObject2ROI.CircleRadius > 0)
                {
                    LineMeasureObject2.Visibility = Visibility.Collapsed;
                    CircleMeasureObject2.Visibility = Visibility.Visible;
                    double r = t.MeasureObject2ROI.CircleRadius;
                    CircleMeasureObject2.Width = r * 2;
                    CircleMeasureObject2.Height = r * 2;
                    CircleMeasureObject2.Margin = new Thickness(
                        t.MeasureObject2ROI.CircleCenterCol - r,
                        t.MeasureObject2ROI.CircleCenterRow - r,
                        0, 0);
                }
                else
                {
                    LineMeasureObject2.Visibility = Visibility.Visible;
                    CircleMeasureObject2.Visibility = Visibility.Collapsed;
                    LineMeasureObject2.X1 = t.MeasureObject2ROI.Col1;
                    LineMeasureObject2.Y1 = t.MeasureObject2ROI.Row1;
                    LineMeasureObject2.X2 = t.MeasureObject2ROI.Col2;
                    LineMeasureObject2.Y2 = t.MeasureObject2ROI.Row2;
                }

                if (t.TestMode == TestModes.直线检测 && t.LineDetectROI != null)
                {
                    LineLineDetect.Visibility = Visibility.Visible;
                    LineLineDetect.X1 = t.LineDetectROI.Col1;
                    LineLineDetect.Y1 = t.LineDetectROI.Row1;
                    LineLineDetect.X2 = t.LineDetectROI.Col2;
                    LineLineDetect.Y2 = t.LineDetectROI.Row2;
                }
            }
            catch (Exception ex) { }

        }
        #endregion

        //private bool mouseDown = false;
        private System.Windows.Point mouseXY;
        int X, Y = 0;
        private void Show_image_ctr_MouseMove(object sender, MouseEventArgs e)
        {
            if (_started)
            {
                var group = show_image_ctr.FindResource("Imageview") as TransformGroup;
                var transform = group.Children[0] as ScaleTransform;
                System.Windows.Controls.Image img = sender as System.Windows.Controls.Image;
                X = Convert.ToInt32(e.GetPosition(show_image_ctr).X);
                Y = Convert.ToInt32(e.GetPosition(img).Y);

            }


            try
            {
                System.Windows.Controls.Image img = sender as System.Windows.Controls.Image;

                X = Convert.ToInt32(e.GetPosition(show_image_ctr).X);
                Y = Convert.ToInt32(e.GetPosition(img).Y);
                var t = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool;
                t.Tposition.X = X;
                t.Tposition.Y = Y;

                var c = vml.Main.GetPixelData(X, Y);
                t.TColor = c;
            }
            catch (Exception ex)
            {

            }


        }




        private void ContentControl_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Debug.WriteLine("Left");
            rectange_MouseDown(sender, e);

        }
        private void ContentControl_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            Debug.WriteLine("mouseup");
            rectange_MouseUp(sender, e);

        }

        private void ContentControl_MouseMove(object sender, MouseEventArgs e)
        {
            Debug.WriteLine("mousemove");
            rectange_MouseMove(sender, e);

        }
        private void Domousemove(ContentControl img, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            var group = show_image_ctr.FindResource("Imageview") as TransformGroup;
            var transform = group.Children[1] as TranslateTransform;
            var position = e.GetPosition(img);
            transform.X -= mouseXY.X - position.X;
            transform.Y -= mouseXY.Y - position.Y;
            mouseXY = position;
        }
        private void ContentControl_MouseWheel(object sender, MouseWheelEventArgs e)
        {

        }
        private void DowheelZoom(TransformGroup group, System.Windows.Point point, double delta)
        {
            var pointToContent = group.Inverse.Transform(point);
            var transform = group.Children[0] as ScaleTransform;
            if (transform.ScaleX + delta < 0.1) return;
            transform.ScaleX += delta;
            transform.ScaleY += delta;
            var transform1 = group.Children[1] as TranslateTransform;
            transform1.X = -1 * ((pointToContent.X * transform.ScaleX) - point.X);
            transform1.Y = -1 * ((pointToContent.Y * transform.ScaleY) - point.Y);

        }

        public void zoom_all()
        {
            try
            {
                zoom_all(vml.Main.DataModel.FaraVisionDataModel.Processmodel.ShowBitmapSource.Width, vml.Main.DataModel.FaraVisionDataModel.Processmodel.ShowBitmapSource.Height);
                //zoom_all(vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.BitmapSource.Width, vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.BitmapSource.Height);
            }
            catch (Exception ex) {; }
        }
        public void zoom_all(double w2, double h2)
        {
            try
            {
                TransformGroup group = show_image_ctr.FindResource("Imageview") as TransformGroup;
                var transform = group.Children[0] as ScaleTransform;
                double w1 = BackFrame.ActualWidth, h1 = BackFrame.ActualHeight;
                //double w2 = show_image_ctr.ActualWidth, h2 = show_image_ctr.ActualHeight;
                double scaleX = w1 / w2, scaleY = h1 / h2;
                double scale = Math.Min(scaleX, scaleY);
                transform.CenterX = 0;
                transform.CenterY = 0;
                transform.ScaleX = scale;
                transform.ScaleY = scale;


                move_to_center(group, scale, w1, h1);
            }
            catch
            {
                ;
            }
        }

        private void WindowX_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            zoom_all();
            refreshrectangle();
        }

        private void SelectPositionROI_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            selectproi = !selectproi;

            SelectPositionROI.Background = selectproi ? System.Windows.Media.Brushes.Orange : System.Windows.Media.Brushes.Gray;
        }

        private void SelectBarcodeROI_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            selectbroi = !selectbroi;
            SelectBarcodeROI.Background = selectbroi ? System.Windows.Media.Brushes.OrangeRed : System.Windows.Media.Brushes.Gray;

        }

        /// <summary>
        /// 打开模型设置前校验模板匹配搜索 ROI 已落盘，口径与 ModelWindow 设基准点一致。
        /// </summary>
        /// <returns>true 表示 PositionROI 有效，可进入模型特征圈选；false 时提示先框选搜索范围。</returns>
        private bool EnsurePositionRoiForModelSetting()
        {
            if (t?.PositionROI != null && t.PositionROI.IsValidRectangle())
            {
                return true;
            }

            NoticeBox.Show(
                "模板匹配ROI未设置，请先在工具设置界面点击“模板匹配ROI-选择”，框选搜索范围后再打开模型设置。",
                "提示",
                MessageBoxIcon.Warning,
                true,
                6000);
            return false;
        }

        /// <summary>
        /// 校验当前工具的模板匹配角域与分值参数，供模型设置和批量同步入口共用。
        /// 校验失败时保持 ToolModel 原值并提示有效范围，避免界面显示值与预览、在线运行值分离。
        /// </summary>
        /// <param name="actionName">触发校验的操作名称，用于提示操作员本次被阻止的入口。</param>
        /// <returns>true 表示参数可继续用于本次操作；false 表示操作员应先修正工具设置。</returns>
        private bool EnsureShapeMatchParametersValid(string actionName)
        {
            string errorMessage = null;
            if (t != null && t.TryValidateShapeMatchParameters(out errorMessage))
            {
                return true;
            }

            NoticeBox.Show(
                $"{actionName}前请修正模板匹配参数：{errorMessage ?? "当前工具未就绪"}",
                "提示",
                MessageBoxIcon.Warning,
                true,
                6000);
            return false;
        }

        /// <summary>
        /// 模型设置对话框关闭后复位 WPF 画布绘制态与 PositionDetect 圈选态，避免特征圈选标志残留引发 MouseMove 持续重算。
        /// </summary>
        private void RestoreStateAfterModelDialog()
        {
            if (vml?.PositionDetectViewModel?.DATA != null)
            {
                vml.PositionDetectViewModel.DATA.ROImode = false;
            }

            _started = false;
            ResetDrawingStates();
        }

        /// <summary>
        /// 打开当前工具的模板示教窗口。
        /// 编辑权限、PositionROI 和匹配参数通过校验后才进入示教，现有模型文件和基准数据在窗口保存前保持不变。
        /// </summary>
        /// <param name="sender">模型设置按钮。</param>
        /// <param name="e">WPF 点击事件参数。</param>
        private void modelsetting_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            if (!EnsurePositionRoiForModelSetting())
            {
                return;
            }

            if (!EnsureShapeMatchParametersValid("打开模型设置"))
            {
                return;
            }

            try
            {
                string shmfilename = $"{vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Prjdir}\\{vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Name}\\Tool{vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.Index - 1].Index}.shm";
                ModelWindow modelWindow = new ModelWindow(t.Image, shmfilename, t);
                modelWindow.ShowDialog();
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"模型设置打开失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 8000);
            }
            finally
            {
                RestoreStateAfterModelDialog();
            }

        }

        /// <summary>
        /// 将当前模板匹配工具的偏差、分值和比例参数同步到全部工具。
        /// ROI、模型文件、基准点和模板定位参考位姿保持各工具独立；源参数无效时停止同步并保留全部工具原值。
        /// </summary>
        /// <param name="sender">同步阈值到全部工具按钮。</param>
        /// <param name="e">WPF 点击事件参数。</param>
        private void ApplyAll_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            if (!EnsureShapeMatchParametersValid("同步阈值"))
            {
                return;
            }

            if (MessageBoxX.Show("是否确定应用并更新所有配置?", "提示", MessageBoxButton.YesNo, MessageBoxIcon.Question, DefaultButton.NoCancel) == MessageBoxResult.Yes)
            {
                for (int i = 0; i < vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools.Count; i++)
                {
                    try
                    {
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[i].MinScore = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.MinScore;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[i].CandidateMinScore = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.CandidateMinScore;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[i].K = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.K;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[i].Allow_X_Delta = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.Allow_X_Delta;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[i].Allow_Y_Delta = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.Allow_Y_Delta;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools[i].AllowAngleDelta = vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.AllowAngleDelta;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"模板匹配参数同步失败：Tool{i + 1}，{ex.Message}");
                    }
                }
            }
        }

        private void SelectDimensionROI_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            selectdroi = !selectdroi;
            SelectDimensionROI.Background = selectdroi ? System.Windows.Media.Brushes.Orange : System.Windows.Media.Brushes.Gray;
        }

        private void DimensionApply_Click(object sender, RoutedEventArgs e)
        {
            int area = vml.Main.CoculateDimension(vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.Image, vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool, vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow, true);
            NoticeBox.Show($"识别面积大小:{area}", "提示", MessageBoxIcon.Info, true, 10000);
        }

        /// <summary>
        /// 面积测试按钮点击事件（从文件选择图片进行测试）
        /// 
        /// 业务场景：
        /// - 用户在调试面积测量参数时，使用测试图片快速验证阈值、面积过滤等参数是否合理
        /// - 与DimensionApply_Click的区别：该方法临时加载图片测试，不影响工具配置的图片（t.Image）
        /// 
        /// 核心逻辑：
        /// 1. 弹出文件选择对话框，限定.jpg格式
        /// 2. 临时加载图片到HObject（不更新t.Image，避免覆盖配置图片）
        /// 3. 调用CoculateDimension计算面积，并在HALCON窗口绘制结果
        /// 4. 弹框显示面积数值，供用户判断参数是否合理
        /// 5. 释放临时图像资源，避免内存泄漏
        /// 
        /// - 旧版本：连续调用两次GenEmptyObj，造成资源浪费
        /// - 新版本：只调用一次GenEmptyObj，并在完成后显式释放资源
        /// 
        /// 与其他模块关联：
        /// - CoculateDimension：面积计算核心方法，使用阈值分割、连通域筛选等算法
        /// </summary>
        private void DimensionApply_Pic_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                OpenFileDialog ofd = new OpenFileDialog();
                ofd.Filter = "*.jpg|*.jpg";
                if (ofd.ShowDialog() == true)
                {
                    string filename = ofd.FileName;

                    // 加载测试图片
                    HObject image;
                    HOperatorSet.GenEmptyObj(out image);
                    HOperatorSet.ReadImage(out image, filename);
                    
                    // 计算面积
                    int area = vml.Main.CoculateDimension(image, vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool, vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow, true);
                    NoticeBox.Show($"识别面积大小:{area}", "提示", MessageBoxIcon.Info, true, 10000);
                    
                    // 释放图像资源
                    image?.Dispose();
                }
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"面积测试失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 5000);
            }
        }

        #region 尺寸测量相关事件处理

        private void SelectMeasureObject1ROI_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            selectmeasureobject1roi = !selectmeasureobject1roi;
            SelectMeasureObject1ROI.Background = selectmeasureobject1roi ? System.Windows.Media.Brushes.Lime : System.Windows.Media.Brushes.Gray;

            // 根据当前测量类型确定ROI类型（由MeasureType_SelectionChanged统一管理）
            if (selectmeasureobject1roi)
            {
                selectmeasureobject2roi = false;
                SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
                _lineDrawingInProgress = false;  // 重置线段绘制状态
                _circleDrawingInProgress = false;  // 重置圆形绘制状态
                _isFirstCircleClick = true;  // 重置圆形点击状态
            }
        }

        private void SelectMeasureObject2ROI_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            selectmeasureobject2roi = !selectmeasureobject2roi;
            SelectMeasureObject2ROI.Background = selectmeasureobject2roi ? System.Windows.Media.Brushes.Cyan : System.Windows.Media.Brushes.Gray;

            // 根据当前测量类型确定ROI类型（由MeasureType_SelectionChanged统一管理）
            if (selectmeasureobject2roi)
            {
                selectmeasureobject1roi = false;
                SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
                _lineDrawingInProgress = false;  // 重置线段绘制状态
                _circleDrawingInProgress = false;  // 重置圆形绘制状态
                _isFirstCircleClick = true;  // 重置圆形点击状态
            }
        }

        /// <summary>
        /// 测量类型切换事件：根据测量类型自动设置ROI类型
        /// </summary>
        private void MeasureType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            if (t == null) return;

            // 根据测量类型自动设置ROI类型
            ApplyMeasureTypeToROIType();
            t.NormalizeDimensionLineMetrologyParametersForProjectLoad(out _);
            t.NormalizeDimensionCircleMetrologyParametersForProjectLoad(out _);

            // 更新UI显示：根据ROI类型切换参数显示
            UpdateROIParamsUIVisibility();

            // 立即刷新叠加层，确保切换类型时旧的圆形/线段预览被隐藏
            refreshrectangle();
            
            // 清理现有ROI选择状态
            selectmeasureobject1roi = false;
            selectmeasureobject2roi = false;
            SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
            SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
            
            // 重置绘制状态
            _lineDrawingInProgress = false;
            _circleDrawingInProgress = false;
            _isFirstCircleClick = true;  // 重置圆形点击状态
            RemoveCirclePreview();
            
            // 清空线段预览（将线段设置为0长度，实际上隐藏它们）
            LineMeasureObject1.X1 = 0;
            LineMeasureObject1.Y1 = 0;
            LineMeasureObject1.X2 = 0;
            LineMeasureObject1.Y2 = 0;
            LineMeasureObject2.X1 = 0;
            LineMeasureObject2.Y1 = 0;
            LineMeasureObject2.X2 = 0;
            LineMeasureObject2.Y2 = 0;
        }

        /// <summary>
        /// 保证 TabControl 的当前选中页处于可见状态，必要时回退到第一个可见页。
        ///
        /// 背景：WPF 的 TabControl 在选中项被设为 Collapsed 时不会自动迁移选中项，
        /// 表现为内容区空白但页签头仍在，操作者会误认为参数丢失。
        /// 本方法在按测量类型收敛页签可见性之后调用，把选中项纠正到一个可见页。
        /// </summary>
        /// <param name="tabs">待校正的参数页签控件；为空或无可见页时保持原状。</param>
        private static void EnsureSelectedTabVisible(TabControl tabs)
        {
            if (tabs == null)
            {
                return;
            }

            if (tabs.SelectedItem is TabItem selected && selected.Visibility == Visibility.Visible)
            {
                return;
            }

            foreach (object item in tabs.Items)
            {
                if (item is TabItem tab && tab.Visibility == Visibility.Visible)
                {
                    tabs.SelectedItem = tab;
                    return;
                }
            }
        }

        /// <summary>
        /// 根据ROI类型更新参数UI面板的显示/隐藏
        /// 
        /// 业务场景：
        /// - 选择测量类型（直线到直线/直线到圆心/圆心到圆心）后，ROI类型自动切换
        /// - 需要同步切换参数输入面板：线段参数（Row1/Col1/Row2/Col2）或圆形参数（圆心/半径）
        /// 
        /// 核心逻辑：
        /// - 测量对象1：根据MeasureObject1ROI.Type切换显示LineParams或CircleParams
        /// - 测量对象2：根据MeasureObject2ROI.Type切换显示LineParams或CircleParams
        /// 
        /// XAML对应控件：
        /// - MeasureObject1LineParams：Grid，包含Row1/Col1/Row2/Col2的TextBox
        /// - MeasureObject1CircleParams：Grid，包含圆心Row/Col/半径的TextBox
        /// - 同理测量对象2
        /// 
        /// 调用时机：
        /// - WindowX_Loaded：窗口加载时同步UI
        /// - MeasureType_SelectionChanged：测量类型切换后同步UI
        /// - rectange_MouseUp：绘制完ROI后更新UI
        /// </summary>
        private void UpdateROIParamsUIVisibility()
        {
            if (t == null) return;

            bool lineToLine = t.MeasureType == DimensionMeasureType.直线到直线;
            bool lineToCircle = t.MeasureType == DimensionMeasureType.直线到圆心;
            bool circleToCircle = t.MeasureType == DimensionMeasureType.圆心到圆心;
            bool useSeparateLineParameters = lineToLine || lineToCircle;
            bool useCircleParameters = lineToCircle || circleToCircle;
            bool useSharedParameters = !useSeparateLineParameters && !useCircleParameters;

            if (DimensionLineMetrologyTabs != null)
            {
                DimensionLineMetrologyTabs.Visibility = useSeparateLineParameters ? Visibility.Visible : Visibility.Collapsed;
            }
            if (DimensionCircleMetrologyTabs != null)
            {
                DimensionCircleMetrologyTabs.Visibility = useCircleParameters ? Visibility.Visible : Visibility.Collapsed;
            }
            if (SharedDimensionMetrologyPanel != null)
            {
                SharedDimensionMetrologyPanel.Visibility = useSharedParameters ? Visibility.Visible : Visibility.Collapsed;
            }

            // 每类测量只暴露实际参与计算的参数页：
            // 直线到圆心只有一条直线、一个圆；直线2与圆2参数保留在后台供兼容，界面不展示。
            if (DimensionLine1Tab != null)
            {
                DimensionLine1Tab.Header = lineToCircle ? "直线" : "直线1";
            }
            if (DimensionLine2Tab != null)
            {
                DimensionLine2Tab.Visibility = lineToLine ? Visibility.Visible : Visibility.Collapsed;
            }
            if (CopyLine1ToLine2Button != null)
            {
                CopyLine1ToLine2Button.Visibility = lineToLine ? Visibility.Visible : Visibility.Collapsed;
            }
            if (DimensionCircle1Tab != null)
            {
                DimensionCircle1Tab.Header = lineToCircle ? "圆" : "圆1";
            }
            if (DimensionCircle2Tab != null)
            {
                DimensionCircle2Tab.Visibility = circleToCircle ? Visibility.Visible : Visibility.Collapsed;
            }
            if (CopyCircle1ToCircle2Button != null)
            {
                CopyCircle1ToCircle2Button.Visibility = circleToCircle ? Visibility.Visible : Visibility.Collapsed;
            }

            // 隐藏当前选中的页签时，TabControl 不会自动把选中项迁移到可见页签，
            // 结果是内容区整块空白（页签头在、内容不显示）。这里在收敛后主动回退到第一个可见页，
            // 保证从「圆心到圆心」停在圆2 再切到「直线到圆心」等场景下参数区始终有内容。
            EnsureSelectedTabVisible(DimensionLineMetrologyTabs);
            EnsureSelectedTabVisible(DimensionCircleMetrologyTabs);
            
            // 测量对象1的UI切换
            if (t.MeasureObject1ROI.Type == ROIType.Circle)
            {
                MeasureObject1LineParams.Visibility = Visibility.Collapsed;
                MeasureObject1CircleParams.Visibility = Visibility.Visible;
            }
            else
            {
                MeasureObject1LineParams.Visibility = Visibility.Visible;
                MeasureObject1CircleParams.Visibility = Visibility.Collapsed;
            }
            
            // 测量对象2的UI切换
            if (t.MeasureObject2ROI.Type == ROIType.Circle)
            {
                MeasureObject2LineParams.Visibility = Visibility.Collapsed;
                MeasureObject2CircleParams.Visibility = Visibility.Visible;
            }
            else
            {
                MeasureObject2LineParams.Visibility = Visibility.Visible;
                MeasureObject2CircleParams.Visibility = Visibility.Collapsed;
            }
        }

        private void CalibrateDimensionK_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            try
            {
                // 验证图像
                if (t.Image == null)
                {
                    NoticeBox.Show("请先选择图片", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 验证ROI设置（根据ROI类型检查）
                if (!IsROIValid(t.MeasureObject1ROI))
                {
                    NoticeBox.Show("请先选择测量对象1区域", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 所有尺寸测量类型都需要两个测量对象；圆心类缺ROI2时应在入口给出明确提示，
                // 而不是进入测量后得到笼统的“圆心检测失败”。
                if (!IsROIValid(t.MeasureObject2ROI))
                {
                    NoticeBox.Show($"{t.MeasureType}测量需要选择测量对象2区域", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 验证真实尺寸输入
                if (t.CalibrationRealSize <= 0)
                {
                    NoticeBox.Show("请输入有效的真实尺寸（大于0）", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                var hwindow = vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow;
                if (!vml.Main.PrepareDimensionResultDisplay(t.Image, hwindow))
                {
                    NoticeBox.Show("主界面预览窗口未初始化，无法显示校准画面", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 校准按钮使用主界面 FaraVision 结果窗口显示模板图和完整测量层，像素值用于计算尺寸测量比例。
                double pixelSize = vml.Main.MeasureDimension(t.Image, t, hwindow, true, calibrationMode: true);

                if (pixelSize <= 0)
                {
                    NoticeBox.Show("测量失败，请检查：\n1. ROI区域是否正确框选边缘\n2. 边缘类型（极性）是否匹配\n3. 边缘阈值是否合适\n4. Metrology参数是否正确",
                        "测量失败", MessageBoxIcon.Error, true, 8000);
                    return;
                }

                // 计算比例：真实尺寸(mm) / 测量像素尺寸(pixel) * 1000 = um/pixel
                t.DimensionK = (t.CalibrationRealSize / pixelSize) * 1000.0;
                t.CalibrationPixelSize = pixelSize;

                NoticeBox.Show($"校准成功！\n测量像素值: {pixelSize:F2} pixel\n真实尺寸: {t.CalibrationRealSize:F2} mm\n标定像素尺寸: {t.DimensionK:F2} um/pixel",
                    "校准成功", MessageBoxIcon.Success, true, 8000);
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"校准失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 8000);
            }
        }

        private void DimensionMeasureApply_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (t.Image == null)
                {
                    NoticeBox.Show("请先选择图片", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 验证ROI设置（根据ROI类型检查）
                if (!IsROIValid(t.MeasureObject1ROI))
                {
                    NoticeBox.Show("请先选择测量对象1区域", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                if (!IsROIValid(t.MeasureObject2ROI))
                {
                    NoticeBox.Show("请先选择测量对象2区域", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 检查是否已校准：DimensionK应该是通过校准计算得到的，如果还是默认值1000且CalibrationRealSize为0，说明未校准
                if (t.DimensionK <= 0 || (t.DimensionK == 1000 && t.CalibrationRealSize == 0))
                {
                    NoticeBox.Show("请先进行世界坐标校准：\n1. 选择测量对象1区域\n2. 输入真实尺寸（mm）\n3. 点击校准按钮", 
                        "需要校准", MessageBoxIcon.Warning, true, 8000);
                    return;
                }

                var hwindow = vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow;
                if (!vml.Main.PrepareDimensionResultDisplay(t.Image, hwindow))
                {
                    NoticeBox.Show("主界面预览窗口未初始化，无法显示测量画面", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                // 手动模板测试先显示模板图，再由 MeasureDimension 叠加完整测量层；
                // 不调用找边预览入口，避免简版预览覆盖红色测距线和调试图层。
                double measureValue = vml.Main.MeasureDimension(t.Image, t, hwindow, true);

                if (t.LastRawMeasureValue < 0)
                {
                    NoticeBox.Show("测量失败，请检查：\n1. ROI区域是否正确框选\n2. 边缘类型是否匹配\n3. 边缘灵敏度是否合适\n4. 是否已进行世界坐标校准", 
                        "测量失败", MessageBoxIcon.Error, true, 8000);
                }
                else
                {
                    string status = (measureValue >= t.MinMeasureValue && measureValue <= t.MaxMeasureValue) ? "OK" : "NG";
                    NoticeBox.Show(BuildDimensionMeasurementResultMessage(measureValue, status),
                        "测量结果", MessageBoxIcon.Info, true, 10000);
                }
            }
            catch (Exception ex)
            {
                // 显示详细的错误信息
                string errorMsg = ex.Message;
                if (ex.InnerException != null)
                {
                    errorMsg += "\n" + ex.InnerException.Message;
                }
                NoticeBox.Show($"测量失败: {errorMsg}\n\n建议：\n1. 检查ROI区域是否正确\n2. 调整边缘检测参数（展开卡尺参数）\n3. 确认已进行世界坐标校准",
                    "测量失败", MessageBoxIcon.Error, true, 10000);
            }
        }

        /// <summary>
        /// 自动估算边缘阈值（仅在参数配置时使用，不参与运行时自动调整）
        /// </summary>
        /// <summary>
        /// 尺寸测量检测照片：仅用于临时测试，不修改模板图片与参数
        /// </summary>
        private void DimensionMeasureApply_Pic_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (t == null)
                {
                    return;
                }

                OpenFileDialog ofd = new OpenFileDialog();
                ofd.Filter = "*.jpg|*.jpg";
                if (ofd.ShowDialog() != true)
                {
                    return;
                }

                string filename = ofd.FileName;
                HObject image = null;
                try
                {
                    // 加载临时测试图片（不写回t.Image）
                    HOperatorSet.GenEmptyObj(out image);
                    HOperatorSet.ReadImage(out image, filename);

                    // 校验ROI设置
                    if (!IsROIValid(t.MeasureObject1ROI))
                    {
                        NoticeBox.Show("请先选择测量对象1区域", "提示", MessageBoxIcon.Warning, true, 5000);
                        return;
                    }

                    if (!IsROIValid(t.MeasureObject2ROI))
                    {
                        NoticeBox.Show("请先选择测量对象2区域", "提示", MessageBoxIcon.Warning, true, 5000);
                        return;
                    }

                    // 校验是否已完成世界坐标校准
                    if (t.DimensionK <= 0 || (t.DimensionK == 1000 && t.CalibrationRealSize == 0))
                    {
                        NoticeBox.Show("请先进行世界坐标校准：\n1. 选择测量对象1区域\n2. 输入真实尺寸(mm)\n3. 点击校准按钮",
                            "需要校准", MessageBoxIcon.Warning, true, 8000);
                        return;
                    }

                    var hwindow = vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow;
                    if (!vml.Main.PrepareDimensionResultDisplay(image, hwindow))
                    {
                        NoticeBox.Show("主界面预览窗口未初始化，无法显示检测照片测量画面", "提示", MessageBoxIcon.Warning, true, 5000);
                        return;
                    }

                    // 检测照片只作为本次测量背景，不写回模板图；测量完成后保留完整测距图层。
                    double measureValue = vml.Main.MeasureDimension(image, t, hwindow, true);

                    if (t.LastRawMeasureValue < 0)
                    {
                        NoticeBox.Show("测量失败，请检查：\n1. ROI区域是否正确框选\n2. 边缘类型是否匹配\n3. 边缘灵敏度是否合适\n4. 是否已进行世界坐标校准",
                            "测量失败", MessageBoxIcon.Error, true, 8000);
                    }
                    else
                    {
                        string status = (measureValue >= t.MinMeasureValue && measureValue <= t.MaxMeasureValue) ? "OK" : "NG";
                        NoticeBox.Show(BuildDimensionMeasurementResultMessage(measureValue, status),
                            "测量结果", MessageBoxIcon.Info, true, 10000);
                    }
                }
                finally
                {
                    // 释放临时图片资源
                    image?.Dispose();
                }
            }
            catch (Exception ex)
            {
                // 显示详细错误信息
                string errorMsg = ex.Message;
                if (ex.InnerException != null)
                {
                    errorMsg += "\n" + ex.InnerException.Message;
                }
                NoticeBox.Show($"检测照片失败: {errorMsg}", "检测照片失败", MessageBoxIcon.Error, true, 10000);
            }
        }

        /// <summary>
        /// 根据当前模板图估算 Metrology 边缘阈值。
        /// 直线到直线测量按按钮所属页签只更新直线1或直线2；混合尺寸测量和直线检测继续更新共享参数。
        /// 自动估算只写入边缘阈值，ROI、其他卡尺参数、标定比例和尺寸上下限保持当前值。
        /// </summary>
        /// <param name="sender">触发按钮；Tag 为 line1、line2 或 shared，用于确定参数归属。</param>
        /// <param name="e">WPF 点击事件参数。</param>
        private void AutoMetrologyThreshold_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            try
            {
                if (t?.Image == null)
                {
                    NoticeBox.Show("请先选择图片", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                string target = (sender as FrameworkElement)?.Tag as string ?? "shared";
                if (target == "line1" || target == "line2")
                {
                    int lineIndex = target == "line1" ? 1 : 2;
                    ROI targetRoi = lineIndex == 1 ? t.MeasureObject1ROI : t.MeasureObject2ROI;
                    DimensionLineMetrologyParameters targetParameters = t.GetDimensionLineMetrologyParameters(lineIndex);

                    if (targetRoi == null || targetRoi.Type != ROIType.Line || !IsROIValid(targetRoi))
                    {
                        NoticeBox.Show($"请先选择直线{lineIndex}区域", "提示", MessageBoxIcon.Warning, true, 6000);
                        return;
                    }

                    if (!TryEstimateThresholdForLineROI(t.Image, t, targetParameters, targetRoi, out double lineThreshold))
                    {
                        NoticeBox.Show($"直线{lineIndex}未采集到有效边缘幅值，请检查ROI和搜索深度", "提示", MessageBoxIcon.Warning, true, 6000);
                        return;
                    }

                    targetParameters.MetrologyMeasureThreshold = (int)Math.Round(lineThreshold);
                    NoticeBox.Show($"直线{lineIndex}自动阈值完成\n采用阈值: {targetParameters.MetrologyMeasureThreshold}",
                        "自动阈值", MessageBoxIcon.Success, true, 6000);
                    return;
                }

                if (target == "circle1" || target == "circle2")
                {
                    int circleIndex = target == "circle1" ? 1 : 2;
                    // 直线到圆心只有一个圆且位于测量对象2；圆心到圆心按序号对应两个对象。
                    ROI targetRoi = t.MeasureType == DimensionMeasureType.直线到圆心
                        ? t.MeasureObject2ROI
                        : (circleIndex == 1 ? t.MeasureObject1ROI : t.MeasureObject2ROI);
                    DimensionCircleMetrologyParameters targetParameters = t.GetDimensionCircleMetrologyParameters(circleIndex);

                    if (targetRoi == null || !IsROIValid(targetRoi))
                    {
                        NoticeBox.Show($"请先选择圆区域（测量对象{(t.MeasureType == DimensionMeasureType.直线到圆心 ? 2 : circleIndex)}）",
                            "提示", MessageBoxIcon.Warning, true, 6000);
                        return;
                    }

                    if (!TryEstimateThresholdForCircleROI(t.Image, t, targetParameters, targetRoi, out double circleThreshold))
                    {
                        NoticeBox.Show($"圆{circleIndex}未采集到有效边缘幅值，请检查ROI和搜索深度", "提示", MessageBoxIcon.Warning, true, 6000);
                        return;
                    }

                    targetParameters.MetrologyMeasureThreshold = (int)Math.Round(circleThreshold);
                    NoticeBox.Show($"圆{circleIndex}自动阈值完成\n采用阈值: {targetParameters.MetrologyMeasureThreshold}",
                        "自动阈值", MessageBoxIcon.Success, true, 6000);
                    return;
                }

                var thresholdList = new List<double>();
                var detailList = new List<string>();

                if (t.MeasureObject1ROI != null && t.MeasureObject1ROI.Type == ROIType.Line && IsROIValid(t.MeasureObject1ROI))
                {
                    if (TryEstimateThresholdForLineROI(t.Image, t, t, t.MeasureObject1ROI, out double th1))
                    {
                        thresholdList.Add(th1);
                        detailList.Add($"ROI1: {th1:F1}");
                    }
                }

                if (t.MeasureObject2ROI != null && t.MeasureObject2ROI.Type == ROIType.Line && IsROIValid(t.MeasureObject2ROI))
                {
                    if (TryEstimateThresholdForLineROI(t.Image, t, t, t.MeasureObject2ROI, out double th2))
                    {
                        thresholdList.Add(th2);
                        detailList.Add($"ROI2: {th2:F1}");
                    }
                }

                if (t.TestMode == TestModes.直线检测 &&
                    t.LineDetectROI != null &&
                    t.LineDetectROI.Type == ROIType.Line &&
                    IsROIValid(t.LineDetectROI))
                {
                    if (TryEstimateThresholdForLineROI(t.Image, t, t, t.LineDetectROI, out double thLine))
                    {
                        thresholdList.Add(thLine);
                        detailList.Add($"直线检测ROI: {thLine:F1}");
                    }
                }

                if (thresholdList.Count == 0)
                {
                    NoticeBox.Show("未找到有效的线段ROI，无法自动估算阈值", "提示", MessageBoxIcon.Warning, true, 6000);
                    return;
                }

                // 两侧 ROI 分别估算边缘阈值，取较小值作为全局找边阈值，优先避免弱边缘漏检。
                double finalThreshold = thresholdList.Min();
                t.MetrologyMeasureThreshold = (int)Math.Round(finalThreshold);

                string detailText = string.Join("，", detailList);
                NoticeBox.Show($"自动阈值完成\n{detailText}\n采用阈值: {t.MetrologyMeasureThreshold}",
                    "自动阈值", MessageBoxIcon.Success, true, 6000);
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"自动阈值失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 6000);
            }
        }

        /// <summary>
        /// 在直线1与直线2之间复制 Metrology 运行参数。
        /// 复制后两侧仍持有独立对象，操作员可继续单独调整；ROI、尺寸标定、上下限和当前测量结果保持原值。
        /// </summary>
        /// <param name="sender">触发按钮；Tag 指明 line1-to-line2 或 line2-to-line1。</param>
        /// <param name="e">WPF 点击事件参数。</param>
        private void CopyDimensionLineMetrologyParameters_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable() || t == null)
            {
                return;
            }

            string direction = (sender as FrameworkElement)?.Tag as string;
            DimensionLineMetrologyParameters line1 = t.GetDimensionLineMetrologyParameters(1);
            DimensionLineMetrologyParameters line2 = t.GetDimensionLineMetrologyParameters(2);

            if (direction == "line1-to-line2")
            {
                line2.CopyFrom(line1);
                NoticeBox.Show("直线1运行参数已复制到直线2", "参数复制", MessageBoxIcon.Success, true, 4000);
            }
            else if (direction == "line2-to-line1")
            {
                line1.CopyFrom(line2);
                NoticeBox.Show("直线2运行参数已复制到直线1", "参数复制", MessageBoxIcon.Success, true, 4000);
            }
        }

        private void CopyDimensionCircleMetrologyParameters_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable() || t == null)
            {
                return;
            }

            string direction = (sender as FrameworkElement)?.Tag as string;
            var circle1 = t.GetDimensionCircleMetrologyParameters(1);
            var circle2 = t.GetDimensionCircleMetrologyParameters(2);

            if (direction == "circle1-to-circle2")
            {
                circle2.CopyFrom(circle1);
                NoticeBox.Show("圆1运行参数已复制到圆2", "参数复制", MessageBoxIcon.Success, true, 4000);
            }
            else if (direction == "circle2-to-circle1")
            {
                circle1.CopyFrom(circle2);
                NoticeBox.Show("圆2运行参数已复制到圆1", "参数复制", MessageBoxIcon.Success, true, 4000);
            }
        }

        /// <summary>
        /// 生成手动尺寸测试结果提示。
        /// 动态密码编辑会话展示原始值、固定补偿和最终值，供工程人员核对修正口径；
        /// 普通只读会话只展示生产最终值、范围和状态，补偿参数保持隐藏。
        /// </summary>
        /// <param name="measureValue">本次补偿后的最终测量值，单位 mm。</param>
        /// <param name="status">按最终测量值与工程上下限得到的 OK/NG 文本。</param>
        /// <returns>符合当前授权会话显示边界的测量结果提示。</returns>
        private string BuildDimensionMeasurementResultMessage(double measureValue, string status)
        {
            string resultSummary = $"测量结果: {measureValue:F3} mm\n状态: {status}\n范围: {t.MinMeasureValue} - {t.MaxMeasureValue} mm";
            if (_isReadOnly)
            {
                return resultSummary;
            }

            return $"原始测量值: {t.LastRawMeasureValue:F3} mm\n" +
                $"固定补偿值: {t.DimensionFixedCompensationMm:+0.000;-0.000;0.000} mm\n" +
                $"最终测量值: {measureValue:F3} mm\n" +
                $"状态: {status}\n" +
                $"范围: {t.MinMeasureValue} - {t.MaxMeasureValue} mm";
        }

        /// <summary>
        /// 在只读查看会话切换 Metrology 参数页签后，对延迟创建的页签内容重新应用只读状态。
        ///
        /// 为什么必须存在：参数页签内容使用 ContentTemplate，模板只在页签被选中时才展开，
        /// Slider / ComboBox 此刻才生成视觉树。窗口加载时调用的 <see cref="ApplyReadOnlyState"/>
        /// 遍历不到这些尚未生成的控件，因此需要本处理器在切换后补禁用。
        ///
        /// 适用范围：直线参数页与圆参数页共用本处理器，两者的内容结构一致。
        /// 新增参数页签的 TabControl 必须在 XAML 中挂接 SelectionChanged，否则只读会话下会出现可拖动参数。
        /// 页签导航保持可用，仅参数编辑控件受动态密码编辑权限控制。
        /// </summary>
        /// <param name="sender">尺寸测量 Metrology 参数页签控件（直线或圆）。</param>
        /// <param name="e">当前页签选择变化事件参数。</param>
        private void DimensionMetrologyTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isReadOnly)
            {
                return;
            }

            // 模板展开发生在当前布局/输入处理之后，必须延后到 Loaded 优先级再遍历视觉树，
            // 否则取到的仍是切换前的可视内容，新页签的控件依然没有被禁用。
            // 全量遍历工具参数面板即可覆盖新页签内容；面板范围有限，重复遍历代价可以忽略。
            Dispatcher.BeginInvoke(
                new Action(() => ApplyReadOnlyToElement(ToolParameterPanel)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 根据线段 ROI 和对应侧运行参数采样边缘幅值，估算边缘阈值。
        /// 自动阈值使用当前侧的卡尺数量、搜索深度、沿线半宽和高斯平滑，保证估算条件与随后找边条件一致。
        /// </summary>
        /// <param name="image">当前工具模板图，作为灰度幅值采样输入。</param>
        /// <param name="tool">当前工具，提供亚像素插值策略。</param>
        /// <param name="parameters">当前直线实际使用的 Metrology 运行参数。</param>
        /// <param name="roi">当前直线 ROI，坐标和卡尺几何单位为 px。</param>
        /// <param name="threshold">成功时返回建议边缘阈值；失败时为 0。</param>
        /// <returns>true 表示采集到足够边缘幅值并生成建议值；false 表示图像或 ROI 无法形成有效样本。</returns>
        private bool TryEstimateThresholdForLineROI(
            HObject image,
            ToolModel tool,
            IMetrologyLineParameters parameters,
            ROI roi,
            out double threshold)
        {
            threshold = 0;
            if (image == null || roi == null)
            {
                return false;
            }

            double row1 = roi.Row1;
            double col1 = roi.Col1;
            double row2 = roi.Row2;
            double col2 = roi.Col2;

            double deltaRow = row2 - row1;
            double deltaCol = col2 - col1;
            double lineLength = Math.Sqrt(deltaRow * deltaRow + deltaCol * deltaCol);
            if (lineLength < 5)
            {
                return false;
            }

            // 采样点数量做上限控制，避免过慢
            int sampleCount = Math.Max(5, Math.Min(parameters.MetrologyNumMeasures, 15));
            var amplitudes = new List<double>();

            HTuple width, height;
            HOperatorSet.GetImageSize(image, out width, out height);

            // 测量方向应垂直于ROI线方向
            double angle = Math.Atan2(deltaRow, deltaCol) + Math.PI / 2.0;
            double halfLen1 = Math.Max(1, parameters.MetrologyMeasureLength1);
            double halfLen2 = Math.Max(1, parameters.MetrologyMeasureLength2);

            for (int i = 0; i < sampleCount; i++)
            {
                double tRate = sampleCount == 1 ? 0.5 : (double)i / (sampleCount - 1);
                double centerRow = row1 + tRate * deltaRow;
                double centerCol = col1 + tRate * deltaCol;

                HTuple measureHandle = null;
                try
                {
                    HOperatorSet.GenMeasureRectangle2(
                        centerRow,
                        centerCol,
                        angle,
                        halfLen1,
                        halfLen2,
                        width,
                        height,
                        tool.SubPixelAccuracy ? "bicubic" : "nearest_neighbor",
                        out measureHandle
                    );

                    HTuple rowEdge, colEdge, amplitude, distance;
                    HOperatorSet.MeasurePos(
                        image,
                        measureHandle,
                        parameters.MetrologyMeasureSigma,
                        1,          // 尽量低阈值采样更多幅值
                        "all",      // 采样时不过滤极性
                        "all",      // 采样时不过滤边缘
                        out rowEdge,
                        out colEdge,
                        out amplitude,
                        out distance
                    );

                    if (amplitude != null && amplitude.Length > 0)
                    {
                        for (int j = 0; j < amplitude.Length; j++)
                        {
                            amplitudes.Add(Math.Abs(amplitude[j].D));
                        }
                    }
                }
                finally
                {
                    if (measureHandle != null)
                    {
                        try { HOperatorSet.CloseMeasure(measureHandle); } catch { }
                    }
                }
            }

            if (amplitudes.Count == 0)
            {
                return false;
            }

            amplitudes.Sort();
            int idx = (int)Math.Floor((amplitudes.Count - 1) * 0.6);
            double p60 = amplitudes[idx];

            // 使用分位数的保守系数，减少误检风险
            double estimated = p60 * 0.6;
            threshold = Math.Max(5, Math.Min(100, estimated));
            return true;
        }

        /// <summary>
        /// 根据圆 ROI 与圆运行参数估算边缘梯度阈值。
        /// 沿圆周均匀取点，用径向卡尺以低阈值采集幅值，取 60 分位数并乘保守系数；
        /// 与直线侧估算共用同一口径，仅采样方向由沿线垂直改为沿圆径向。
        /// </summary>
        private bool TryEstimateThresholdForCircleROI(
            HObject image,
            ToolModel tool,
            IMetrologyCircleParameters parameters,
            ROI roi,
            out double threshold)
        {
            threshold = 0;
            if (image == null || roi == null || parameters == null)
            {
                return false;
            }

            double centerRow, centerCol, radius;
            if (roi.Type == ROIType.Circle && roi.CircleRadius > 0)
            {
                centerRow = roi.CircleCenterRow;
                centerCol = roi.CircleCenterCol;
                radius = roi.CircleRadius;
            }
            else
            {
                centerRow = (roi.Row1 + roi.Row2) / 2.0;
                centerCol = (roi.Col1 + roi.Col2) / 2.0;
                radius = Math.Min(Math.Abs(roi.Row2 - roi.Row1), Math.Abs(roi.Col2 - roi.Col1)) / 2.0;
            }

            if (radius <= parameters.MetrologyMeasureLength1)
            {
                return false;
            }

            int sampleCount = Math.Max(5, Math.Min(parameters.MetrologyNumMeasures, 15));
            var amplitudes = new List<double>();

            HTuple width, height;
            HOperatorSet.GetImageSize(image, out width, out height);

            double halfLen1 = Math.Max(1, parameters.MetrologyMeasureLength1);
            double halfLen2 = Math.Max(1, parameters.MetrologyMeasureLength2);

            for (int i = 0; i < sampleCount; i++)
            {
                double angle = 2.0 * Math.PI * i / sampleCount;
                double sampleRow = centerRow + radius * Math.Sin(angle);
                double sampleCol = centerCol + radius * Math.Cos(angle);

                HTuple measureHandle = null;
                try
                {
                    HOperatorSet.GenMeasureRectangle2(
                        sampleRow,
                        sampleCol,
                        angle,
                        halfLen1,
                        halfLen2,
                        width,
                        height,
                        tool.SubPixelAccuracy ? "bicubic" : "nearest_neighbor",
                        out measureHandle
                    );

                    HTuple rowEdge, colEdge, amplitude, distance;
                    HOperatorSet.MeasurePos(
                        image,
                        measureHandle,
                        parameters.MetrologyMeasureSigma,
                        1,          // 尽量低阈值采样更多幅值
                        "all",
                        "all",
                        out rowEdge,
                        out colEdge,
                        out amplitude,
                        out distance
                    );

                    if (amplitude != null && amplitude.Length > 0)
                    {
                        for (int j = 0; j < amplitude.Length; j++)
                        {
                            amplitudes.Add(Math.Abs(amplitude[j].D));
                        }
                    }
                }
                finally
                {
                    if (measureHandle != null)
                    {
                        try { HOperatorSet.CloseMeasure(measureHandle); } catch { }
                    }
                }
            }

            if (amplitudes.Count == 0)
            {
                return false;
            }

            amplitudes.Sort();
            int idx = (int)Math.Floor((amplitudes.Count - 1) * 0.6);
            double estimated = amplitudes[idx] * 0.6;
            threshold = Math.Max(5, Math.Min(100, estimated));
            return true;
        }

        /// <summary>
        /// Metrology 参数变更事件处理器（300ms 防抖）。
        ///
        /// 业务场景：
        /// - 操作者在“Metrology参数（高级设置）”中调整卡尺数量、搜索深度等参数。
        ///
        /// 显示口径：
        /// - 参数变更不自动刷新 HALCON 窗口，避免频繁清屏打断 ROI 配置。
        /// - 卡尺与找边结果由“测试此模板 / 检测照片 / 校准”在主界面 AOI 窗口一次性绘制。
        /// </summary>
        private void MetrologyParameter_Changed(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            // 初始化定时器（仅第一次）；保留防抖入口，默认不触发预览重绘。
            if (_metrologyPreviewTimer == null)
            {
                _metrologyPreviewTimer = new System.Windows.Threading.DispatcherTimer();
                _metrologyPreviewTimer.Interval = TimeSpan.FromMilliseconds(300);
                _metrologyPreviewTimer.Tick += (s, args) =>
                {
                    _metrologyPreviewTimer.Stop();
                };
            }

            _metrologyPreviewTimer.Stop();
            _metrologyPreviewTimer.Start();
        }

        #endregion

        private void move_to_center(TransformGroup group, double scale, double w1, double h1)
        {
            double w3 = show_image_ctr.ActualWidth * scale, h3 = show_image_ctr.ActualHeight * scale;
            double distanceX = (w1 - w3) / 2;
            double distanceY = (h1 - h3) / 2;
            var position = show_image_ctr.TranslatePoint(new System.Windows.Point(0, 0), (UIElement)show_image_ctr.Parent);
            var transform1 = group.Children[1] as TranslateTransform;
            transform1.X = distanceX;
            transform1.Y = distanceY;
        }

        #region 图片加载与状态管理

        /// <summary>
        /// 加载图片并转换为BitmapSource（避免重复读取，优化资源管理）
        /// 
        /// 业务场景：
        /// - 用户在参数配置界面选择图片，用于ROI绘制、测量参数调试、校准等操作
        /// - 图片需要同时用于HALCON图像处理（t.Image）和WPF界面显示（BitmapSource）
        /// 
        /// 核心逻辑：
        /// 1. 加载HALCON图像到工具模型（t.Image），供后续测量、校准、边缘检测等算法使用
        /// 2. 生成缩略图用于工具列表预览（CurrentBitmapSource）
        /// 3. 转换原图为WPF格式用于参数配置界面显示（ShowBitmapSource）
        /// 4. 只读取图片文件一次，避免旧版本重复读取造成的资源浪费
        /// 5. 使用try-finally确保GDI句柄和HALCON对象正确释放，防止内存泄漏
        /// 
        /// 与其他模块关联：
        /// - t.Image：被校准（CalibrateDimensionK_Click）、测量（DimensionMeasureApply_Click）、预览（PreviewDimensionMeasurement）等方法使用
        /// - ShowBitmapSource：绑定到界面Image控件，显示原图并叠加ROI绘制层
        /// </summary>
        /// <param name="filename">图片文件完整路径（支持.jpg格式）</param>
        /// <returns>成功返回true，失败时弹出错误提示并返回false</returns>
        private bool LoadAndConvertImage(string filename)
        {
            try
            {
                // 1. 加载HALCON图像到工具模型
                t.Image?.Dispose();
                HOperatorSet.GenEmptyObj(out t.Image);
                HOperatorSet.ReadImage(out t.Image, filename);

                // 2. 转换为缩略图和原图的BitmapSource
                HObject reducedImage = null;
                Bitmap bmpReduced = null;
                Bitmap bmpOriginal = null;
                
                try
                {
                    // 生成缩略图
                    reducedImage = vml.Main.GetReducedImage(
                        vml.Main.DataModel.FaraVisionDataModel.Settingmodel.ImageSize,
                        vml.Main.DataModel.FaraVisionDataModel.Settingmodel.ImageSize,
                        t.Image);
                    
                    // 转换为Bitmap
                    Hobject2Bitmap.HobjectToBitmap24(reducedImage, out bmpReduced);
                    Hobject2Bitmap.HobjectToBitmap24(t.Image, out bmpOriginal);

                    // 3. 更新CurrentBitmapSource（缩略图）
                    IntPtr hBitmap1 = bmpReduced.GetHbitmap();
                    try
                    {
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.CurrentBitmapSource = null;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.tool.CurrentBitmapSource = 
                            Imaging.CreateBitmapSourceFromHBitmap(hBitmap1, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    }
                    finally
                    {
                        DeleteObject(hBitmap1);
                    }

                    // 4. 更新ShowBitmapSource（原图）
                    IntPtr hBitmap2 = bmpOriginal.GetHbitmap();
                    try
                    {
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.ShowBitmapSource = null;
                        vml.Main.DataModel.FaraVisionDataModel.Processmodel.ShowBitmapSource = 
                            Imaging.CreateBitmapSourceFromHBitmap(hBitmap2, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    }
                    finally
                    {
                        DeleteObject(hBitmap2);
                    }

                    return true;
                }
                finally
                {
                    // 清理临时资源
                    reducedImage?.Dispose();
                    bmpReduced?.Dispose();
                    bmpOriginal?.Dispose();
                }
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"图片加载失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 5000);
                return false;
            }
        }

        /// <summary>
        /// 重置所有绘制状态（用于切换图片、测量类型等场景）
        /// 
        /// 业务场景：
        /// - 用户切换图片后，需要清空之前的绘制状态，允许在新图片上重新绘制ROI
        /// - 用户切换测量类型（直线到直线 → 圆心到圆心）时，需要清理不适用的ROI绘制状态
        /// - 用户取消当前ROI绘制操作时，需要恢复初始状态
        /// 
        /// 核心逻辑：
        /// 1. 重置6个ROI选择标志（条码/定位/尺寸/测量对象1/测量对象2），确保只有一个ROI处于激活状态
        /// 2. 重置3个绘制进度标志（线段绘制/圆形绘制/圆心点击），避免绘制流程卡在中间状态
        /// 3. 恢复5个选择按钮背景色为默认灰色，提供视觉反馈
        /// 4. 清理临时预览控件（圆形预览Ellipse），避免残留UI元素
        /// 
        /// 调用时机：
        /// - Button_Click（选择图片）：切换图片后立即调用，确保新图片可以重新绘制ROI
        /// - MeasureType_SelectionChanged（切换测量类型）：清理不兼容的ROI状态
        /// - 未来可扩展：取消ROI绘制按钮、重置配置按钮等
        /// 
        /// 与其他模块关联：
        /// - refreshrectangle()：负责刷新已保存ROI的显示，本方法负责清理绘制状态，两者互补
        /// - RemoveCirclePreview()：清理WPF层的临时圆形预览控件
        /// </summary>
        private void ResetDrawingStates()
        {
            // 重置矩形ROI选择状态
            selectbroi = false;
            selectproi = false;
            selectdroi = false;
            
            // 重置测量对象ROI选择状态
            selectmeasureobject1roi = false;
            selectmeasureobject2roi = false;
            selectlinedetectroi = false;
            
            // 重置绘制进度标志
            _started = false;
            _lineDrawingInProgress = false;
            _circleDrawingInProgress = false;
            _isFirstCircleClick = true;
            
            // 恢复按钮背景色
            SelectBarcodeROI.Background = System.Windows.Media.Brushes.Gray;
            SelectPositionROI.Background = System.Windows.Media.Brushes.Gray;
            SelectDimensionROI.Background = System.Windows.Media.Brushes.Gray;
            SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
            SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
            SelectLineDetectROI.Background = System.Windows.Media.Brushes.Gray;
            
            // 清理临时预览控件
            RemoveCirclePreview();
        }

        #endregion

        /// <summary>
        /// 工具模式切换后同步 ROI 类型与画布叠加层，避免直线检测与尺寸测量控件状态残留。
        /// </summary>
        private void TestMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            if (t == null || e.AddedItems == null || e.AddedItems.Count == 0)
            {
                return;
            }

            if (t.TestMode == TestModes.直线检测)
            {
                t.LineDetectROI.Type = ROIType.Line;
            }

            if (t.TestMode == TestModes.模板定位)
            {
                t.SendStatus = false;
            }

            ApplyMeasureTypeToROIType();
            t.NormalizeDimensionLineMetrologyParametersForProjectLoad(out _);
            t.NormalizeDimensionCircleMetrologyParametersForProjectLoad(out _);
            UpdateROIParamsUIVisibility();
            refreshrectangle();
            ResetDrawingStates();
        }

        #region 直线检测相关事件处理

        /// <summary>
        /// 进入直线检测 ROI 绘制模式；两次点击确定线段起点与终点。
        /// </summary>
        private void SelectLineDetectROI_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            selectlinedetectroi = !selectlinedetectroi;
            SelectLineDetectROI.Background = selectlinedetectroi
                ? System.Windows.Media.Brushes.Gold
                : System.Windows.Media.Brushes.Gray;

            if (selectlinedetectroi)
            {
                selectmeasureobject1roi = false;
                selectmeasureobject2roi = false;
                SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
                SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
                t.LineDetectROI.Type = ROIType.Line;
                _lineDrawingInProgress = false;
                _circleDrawingInProgress = false;
                _isFirstCircleClick = true;
            }
        }

        /// <summary>
        /// 使用当前模板图测试直线存在性判定，结果仅用于参数验证。
        /// </summary>
        private void LineDetectApply_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (t.Image == null)
                {
                    NoticeBox.Show("请先选择图片", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                if (!IsROIValid(t.LineDetectROI))
                {
                    NoticeBox.Show("请先选择直线检测 ROI", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                var hwindow = vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow;
                if (!vml.Main.PrepareDimensionResultDisplay(t.Image, hwindow))
                {
                    NoticeBox.Show("主界面预览窗口未初始化，无法显示检测画面", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                var lineResult = vml.Main.DetectLinePresence(t.Image, t, hwindow, true);
                ShowLineDetectTestResult(lineResult, "请查看主界面 AOI 结果窗口中的绿色 ROI、青色拟合线与调试图层。");
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"直线检测失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 10000);
            }
        }

        /// <summary>
        /// 使用外部照片临时测试直线检测，不写回模板图与工程参数。
        /// </summary>
        private void LineDetectApply_Pic_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (t == null)
                {
                    return;
                }

                OpenFileDialog ofd = new OpenFileDialog();
                ofd.Filter = "*.jpg|*.jpg";
                if (ofd.ShowDialog() != true)
                {
                    return;
                }

                if (!IsROIValid(t.LineDetectROI))
                {
                    NoticeBox.Show("请先选择直线检测 ROI", "提示", MessageBoxIcon.Warning, true, 5000);
                    return;
                }

                string filename = ofd.FileName;
                HObject image = null;
                try
                {
                    HOperatorSet.GenEmptyObj(out image);
                    HOperatorSet.ReadImage(out image, filename);

                    var hwindow = vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow;
                    if (!vml.Main.PrepareDimensionResultDisplay(image, hwindow))
                    {
                        NoticeBox.Show("主界面预览窗口未初始化，无法显示检测画面", "提示", MessageBoxIcon.Warning, true, 5000);
                        return;
                    }

                    var lineResult = vml.Main.DetectLinePresence(image, t, hwindow, true);
                    ShowLineDetectTestResult(lineResult, "请查看主界面 AOI 结果窗口中的绿色 ROI、青色拟合线与调试图层。");
                }
                finally
                {
                    image?.Dispose();
                }
            }
            catch (Exception ex)
            {
                NoticeBox.Show($"检测照片失败: {ex.Message}", "错误", MessageBoxIcon.Error, true, 10000);
            }
        }

        /// <summary>
        /// 将直线检测测试结果转为操作者可读的提示框文案。
        /// </summary>
        private void ShowLineDetectTestResult(MainViewModel.LinePresenceResult lineResult, string displayHint = null)
        {
            if (lineResult == null)
            {
                return;
            }

            if (lineResult.DetectFailed)
            {
                NoticeBox.Show(
                    $"检测失败\n{lineResult.FailReason}\n{displayHint}",
                    "直线检测",
                    MessageBoxIcon.Error,
                    true,
                    8000);
                return;
            }

            string status = lineResult.JudgementOk ? "OK" : "NG";
            string expectText = t.ExpectLinePresent ? "期望有线" : "期望无线";
            string detail = lineResult.JudgementOk
                ? $"角度偏差={lineResult.AngleDeviation:F2}°, 命中率={lineResult.EdgeHitRatio:P0}, 分数={lineResult.FitScore:F2}"
                : lineResult.FailReason;
            NoticeBox.Show(
                $"状态: {status}\n口径: {expectText}\n{detail}\n{displayHint}",
                "直线检测结果",
                lineResult.JudgementOk ? MessageBoxIcon.Info : MessageBoxIcon.Warning,
                true,
                10000);
        }

        #endregion

        #region 圆形ROI绘制辅助方法

        /// <summary>
        /// 校验工具配置界面的 ROI 是否可以进入自动校准和测试测量流程。
        /// 该校验用于在参数界面提前拦截未绘制或过短的线段 ROI，避免用户点击校准后才遇到找边失败；
        /// 坐标门槛只影响配置交互，不改变主测量流程中的 Metrology 参数和工程持久化数据。
        /// </summary>
        /// <param name="roi">当前工具保存的测量 ROI；坐标单位为像素，可为空。</param>
        /// <returns>true 表示界面可以继续执行校准或测试测量；false 表示应提示用户重新选择测量区域。</returns>
        private bool IsROIValid(ROI roi)
        {
            if (roi == null) return false;
            
            switch (roi.Type)
            {
                case ROIType.Circle:
                    // 圆形ROI：检查半径
                    return roi.CircleRadius > 0;
                    
                case ROIType.Line:
                    // 【边界情况】线段 ROI 常见无效来源：
                    // - 用户未实际拖拽绘制（起点终点全为 0），此时直接进入测量会导致“找边/拟合”报错；
                    // - 线段过短（接近一个点），Metrology 的卡尺分布与方向估计会非常不稳定，表现为结果跳动或误报。
                    // 因此这里做最小长度门槛，尽量把无效 ROI 拦在参数界面层。
                    if (roi.Row1 == 0 && roi.Row2 == 0 && roi.Col1 == 0 && roi.Col2 == 0)
                    {
                        return false;
                    }
                    double dRow = roi.Row2 - roi.Row1;
                    double dCol = roi.Col2 - roi.Col1;
                    return Math.Sqrt(dRow * dRow + dCol * dCol) >= 5.0;
                    
                case ROIType.Rectangle:
                default:
                    // 矩形ROI：检查是否有坐标
                    return !(roi.Row1 == 0 && roi.Row2 == 0 && roi.Col1 == 0 && roi.Col2 == 0);
            }
        }

        /// <summary>
        /// 初始化圆形预览控件
        /// </summary>
        private void InitializeCirclePreview()
        {
            if (_previewCircle == null)
            {
                _previewCircle = new System.Windows.Shapes.Ellipse
                {
                    Stroke = System.Windows.Media.Brushes.Cyan,
                    StrokeThickness = 2,
                    Fill = System.Windows.Media.Brushes.Transparent
                };
                show_image_canvas.Children.Add(_previewCircle);
            }
            _previewCircle.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// 更新圆形预览
        /// </summary>
        /// <param name="center">圆心位置</param>
        /// <param name="radius">圆半径</param>
        private void UpdateCirclePreview(System.Windows.Point center, double radius)
        {
            if (_previewCircle != null)
            {
                _previewCircle.Width = radius * 2;
                _previewCircle.Height = radius * 2;
                _previewCircle.Margin = new Thickness(
                    center.X - radius, 
                    center.Y - radius, 
                    0, 0
                );
                _previewCircle.Visibility = Visibility.Visible;
            }
        }

        /// <summary>
        /// 移除圆形预览
        /// </summary>
        private void RemoveCirclePreview()
        {
            if (_previewCircle != null)
            {
                _previewCircle.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 将当前测量类型映射到对应的ROI类型设置（自动同步）
        /// 
        /// 业务场景：
        /// - 用户在"测量类型"下拉框选择"直线到直线""直线到圆心""圆心到圆心"
        /// - 系统自动设置测量对象1和2的ROI类型（Line或Circle）
        /// 
        /// 映射关系：
        /// - 直线到直线：Object1=Line, Object2=Line （测量两条直线之间的距离）
        /// - 直线到圆心：Object1=Line, Object2=Circle （测量直线到圆心的距离）
        /// - 圆心到圆心：Object1=Circle, Object2=Circle （测量两个圆心之间的距离）
        /// 
        /// 调用时机：
        /// - WindowX_Loaded：窗口加载时同步
        /// - MeasureType_SelectionChanged：用户切换测量类型后自动同步
        /// 
        /// 与其他模块关联：
        /// - UpdateROIParamsUIVisibility：同步更新参数面板显隐
        /// - refreshrectangle：同步更新Canvas上的ROI控件显示
        /// </summary>
        private void ApplyMeasureTypeToROIType()
        {
            switch (t.MeasureType)
            {
                case DimensionMeasureType.直线到直线:
                    t.MeasureObject1ROI.Type = ROIType.Line;
                    t.MeasureObject2ROI.Type = ROIType.Line;
                    break;

                case DimensionMeasureType.直线到圆心:
                    t.MeasureObject1ROI.Type = ROIType.Line;
                    t.MeasureObject2ROI.Type = ROIType.Circle;
                    break;

                case DimensionMeasureType.圆心到圆心:
                    t.MeasureObject1ROI.Type = ROIType.Circle;
                    t.MeasureObject2ROI.Type = ROIType.Circle;
                    break;
            }
        }

        #endregion



    }
}
