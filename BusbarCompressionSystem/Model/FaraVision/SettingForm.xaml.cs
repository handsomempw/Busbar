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
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Serialization;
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

        /// <summary>主工程共享的工具对象：在线 AOI 只读取已确认版本，草稿未提交前不污染它。</summary>
        private readonly ToolModel _liveTool;
        /// <summary>本窗口独立的工具草稿；窗口打开期间一直存在，保存后仍保留且与在线不共享引用。</summary>
        private readonly ToolModel _draftTool;
        private bool _suppressClosePrompt;
        private string _temporaryImagePath = string.Empty;
        private string _originalImagePath = string.Empty;
        private bool _draftImageDirty;
        private bool _imageSizeMismatchPendingCheck;
        private bool _permissionSessionEnded;
        private bool _isClosed;
        private System.Windows.Threading.DispatcherTimer _dirtyCheckTimer;
        private Dictionary<string, string> _configBaseline = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>自动化验收注入点：生产环境为 null 时弹真实对话框/气泡。</summary>
        public Func<string, string, MessageBoxButton, MessageBoxIcon, MessageBoxResult> DialogPromptHandler { get; set; }
        public Action<string, string, MessageBoxIcon> NoticeHandler { get; set; }

        /// <summary>当前画布唯一允许的 ROI 绘制目标；一次只允许一个，连点只认第一次。</summary>
        private enum ActiveRoiTarget
        {
            None,
            Barcode,
            Position,
            Dimension,
            MeasureObject1,
            MeasureObject2,
            LineDetect
        }

        private ActiveRoiTarget _activeRoi = ActiveRoiTarget.None;
        private bool selectbroi = false;
        private bool selectproi = false;
        private bool selectdroi = false;
        private bool selectmeasureobject1roi = false;
        private bool selectmeasureobject2roi = false;
        private bool selectlinedetectroi = false;
        private bool _isPointerCaptured;
        private UIElement _captureTarget;

        // 线段ROI绘制状态（两次点击模式）
        private bool _lineDrawingInProgress = false;  // 是否正在绘制线段（已点击第一个点）
        private bool _isFirstLineClick = true;  // 与圆形一致：第一击抬起不得提交或复位绘制态
        private System.Windows.Point _lineStartPoint;  // 线段起点
        private System.Windows.Threading.DispatcherTimer _metrologyPreviewTimer;  // Metrology参数变更防抖定时器
        
        // 圆形ROI绘制状态（点击圆心 + 拖动半径模式）
        private bool _circleDrawingInProgress = false;  // 是否正在绘制圆形（已点击圆心）
        private System.Windows.Point _circleCenter;  // 圆心位置
        private System.Windows.Shapes.Ellipse _previewCircle;  // 预览圆形控件
        private bool _isFirstCircleClick = true;  // 是否是第一次点击（记录圆心），用于区分MouseUp事件

        // 鼠标取色节流：MouseMove 只更新坐标并降频取单像素，禁止逐点打日志
        private DateTime _lastPixelProbeUtc;
        private const int PixelProbeIntervalMs = 50;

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

            var tools = vml?.Main?.DataModel?.FaraVisionDataModel?.Processmodel?.Tools;
            ToolModel contextTool = DataContext as ToolModel;
            if (contextTool != null && tools != null && tools.Any(item => ReferenceEquals(item, contextTool)))
            {
                _liveTool = contextTool;
            }
            else
            {
                var pm = vml?.Main?.DataModel?.FaraVisionDataModel?.Processmodel;
                if (pm?.tool != null && tools != null && tools.Any(item => ReferenceEquals(item, pm.tool)))
                {
                    _liveTool = pm.tool;
                }
                else if (tools != null && pm != null && pm.selectedindex >= 0 && pm.selectedindex < tools.Count)
                {
                    _liveTool = tools[pm.selectedindex];
                }
                else
                {
                    _liveTool = contextTool;
                }
            }

            _draftTool = vml?.Main?.CreateToolSnapshotCopy(_liveTool);
            if (_draftTool == null)
            {
                throw new InvalidOperationException("工具草稿或 HALCON 示教图副本创建失败，设置窗口未打开");
            }

            DataContext = _draftTool;
            t = _draftTool;
            _originalImagePath = System.IO.Path.Combine(
                vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Prjdir,
                vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Name,
                $"Tool{_liveTool.Index}.jpg");

            ApplyDraftDisplayImage(GetDraftOriginalBitmap());
            AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(OnAnyTextBoxTextChanged));
            vml.Main.WriteInteractionLog("DRAFT", "ENTER", "打开工具设置", $"Tool{_liveTool?.Index}, 只读={_isReadOnly}");
        }

        private void OnAnyTextBoxTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isClosed || _permissionSessionEnded || t == null)
            {
                return;
            }
            // OKCMD/NG1CMD/NG2CMD 使用 PropertyChanged 即时写入草稿；这里只刷新保存按钮与状态提示。
            RefreshSaveAndDirtyStatus();
        }

        #region 草稿隔离、单一绘制状态与几何校验

        private void FlushPendingTextBindings()
        {
            try
            {
                FlushTextBoxBindingsInElement(this);
            }
            catch (Exception ex)
            {
                LogDraftInteraction("BINDING_FLUSH", "异常", ex.Message);
            }
        }

        private static void FlushTextBoxBindingsInElement(DependencyObject element)
        {
            if (element == null)
            {
                return;
            }
            // 只回写键盘焦点所在的 TextBox：非焦点 TextBox 在失焦时已完成 LostFocus 提交；
            // 若对所有 TextBox 盲目 UpdateSource，会把 ROI 框选后尚未刷新通知的旧文本反向覆盖草稿 ROI/参数。
            if (element is TextBox textBox && textBox.IsKeyboardFocused)
            {
                try
                {
                    BindingExpression binding = textBox.GetBindingExpression(TextBox.TextProperty);
                    binding?.UpdateSource();
                }
                catch
                {
                    // 单个非法数值输入保留绑定错误，不影响其它输入框提交
                }
            }

            int count = VisualTreeHelper.GetChildrenCount(element);
            for (int i = 0; i < count; i++)
            {
                FlushTextBoxBindingsInElement(VisualTreeHelper.GetChild(element, i));
            }
        }

        private static string SerializeConfigValue(object value)
        {
            if (value == null)
            {
                return "<null>";
            }
            Type type = value.GetType();
            if (type == typeof(string))
            {
                return "S:" + (string)value;
            }
            if (type.IsValueType)
            {
                if (value is IFormattable formattable)
                {
                    return "V:" + formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
                }
                return "V:" + value.ToString();
            }

            var serializer = new XmlSerializer(type);
            using (var ms = new MemoryStream())
            {
                serializer.Serialize(ms, value);
                return "X:" + Convert.ToBase64String(ms.ToArray());
            }
        }

        private static Dictionary<string, string> CaptureConfigBaseline(ToolModel tool)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (tool == null)
            {
                return dict;
            }
            foreach (string name in MainViewModel.GetDraftConfigPropertyNames())
            {
                if (string.Equals(name, "CurrentBitmapFileName", StringComparison.Ordinal))
                {
                    continue;
                }
                var property = typeof(ToolModel).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (property != null)
                {
                    dict[name] = SerializeConfigValue(property.GetValue(tool, null));
                }
            }
            return dict;
        }

        private bool IsDraftDirty()
        {
            if (_draftImageDirty || !string.IsNullOrWhiteSpace(_temporaryImagePath))
            {
                return true;
            }
            if (_draftTool == null || _configBaseline == null || _configBaseline.Count == 0)
            {
                return false;
            }

            foreach (var pair in _configBaseline)
            {
                var property = typeof(ToolModel).GetProperty(pair.Key, BindingFlags.Public | BindingFlags.Instance);
                if (property == null)
                {
                    continue;
                }
                string current = SerializeConfigValue(property.GetValue(_draftTool, null));
                if (!string.Equals(current, pair.Value, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasUnsavedDraftChanges
        {
            get { return IsDraftDirty(); }
        }

        internal bool HasDraftTeachingImageChange
        {
            get { return _draftImageDirty || !string.IsNullOrWhiteSpace(_temporaryImagePath); }
        }

        private void RefreshSaveAndDirtyStatus()
        {
            if (_isClosed || SaveDraftProjectButton == null)
            {
                return;
            }
            bool dirty = IsDraftDirty();
            SaveDraftProjectButton.IsEnabled = EnsureEditable() && dirty;
            UpdateDraftStatusText();
        }

        private void ShowNotice(string message, string title, MessageBoxIcon icon, int milliseconds = 6000)
        {
            if (NoticeHandler != null)
            {
                NoticeHandler(message, title, icon);
                return;
            }
            NoticeBox.Show(message, title, icon, true, milliseconds);
        }

        private MessageBoxResult AskDialog(string message, string title, MessageBoxButton buttons, MessageBoxIcon icon)
        {
            if (DialogPromptHandler != null)
            {
                return DialogPromptHandler(message, title, buttons, icon);
            }
            return buttons == MessageBoxButton.OK
                ? MessageBoxX.Show(message, title, buttons, icon)
                : MessageBoxX.Show(message, title, buttons, icon, DefaultButton.NoCancel);
        }

        private BitmapSource GetDraftOriginalBitmap()
        {
            BitmapSource bs = vml?.Main?.CreateFrozenBitmapSourceFromImage(t?.Image, false);
            return bs ?? t?.BitmapSource ?? t?.CurrentBitmapSource;
        }

        private BitmapSource GetDraftCanvasBitmapSource()
        {
            return (show_image_ctr?.Source as BitmapSource)
                ?? (t?.BitmapSource as BitmapSource)
                ?? (t?.CurrentBitmapSource as BitmapSource);
        }

        /// <summary>把草稿原图与容器统一设为原图像素尺寸，保证 1px ROI 坐标对应 1 图像像素，并立即刷新显示。</summary>
        private void ApplyDraftDisplayImage(BitmapSource bitmap)
        {
            if (bitmap == null)
            {
                return;
            }
            t.BitmapSource = bitmap;
            t.CurrentBitmapSource = bitmap;

            show_image_ctr.Source = bitmap;
            show_image_ctr.Stretch = Stretch.Fill;
            show_image_ctr.Width = bitmap.PixelWidth;
            show_image_ctr.Height = bitmap.PixelHeight;
            show_image_canvas.Width = bitmap.PixelWidth;
            show_image_canvas.Height = bitmap.PixelHeight;
            if (show_image_canvas.Parent is FrameworkElement parentFrame)
            {
                parentFrame.Width = bitmap.PixelWidth;
                parentFrame.Height = bitmap.PixelHeight;
            }
        }

        private void LogDraftInteraction(string action, string stage, string details, long? elapsedMs = null)
        {
            vml?.Main?.WriteInteractionLog("DRAFT", action, stage, details, elapsedMs);
        }

        private void UpdateDraftStatusText()
        {
            if (DraftStatusText == null)
            {
                return;
            }

            if (_activeRoi != ActiveRoiTarget.None)
            {
                DraftStatusText.Text = $"绘制中：{_activeRoi}；左键拖动/两次点击完成，Esc 或“取消本次绘制”取消";
                DraftStatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
            else
            {
                bool dirty = IsDraftDirty();
                DraftStatusText.Text = dirty
                    ? "草稿状态：有未保存修改（在线 AOI 继续使用已确认配方；点保存工程后进入在线）"
                    : "草稿状态：无未保存修改（草稿与已保存内容一致，保存按钮已置灰）";
                DraftStatusText.Foreground = dirty
                    ? System.Windows.Media.Brushes.DarkOrange
                    : System.Windows.Media.Brushes.DimGray;
            }

            if (_imageSizeMismatchPendingCheck && _activeRoi == ActiveRoiTarget.None)
            {
                DraftStatusText.Text += "｜注意：新示教图尺寸已变化，请核对或重画旧 ROI";
                DraftStatusText.Foreground = System.Windows.Media.Brushes.Red;
            }
        }

        /// <summary>
        /// 进入单一 ROI 绘制状态：连点只认第一次，其余目标立即忽略并复位高亮。
        /// </summary>
        private void BeginRoiDrawing(ActiveRoiTarget target)
        {
            if (!EnsureEditable() || _draftTool == null)
            {
                return;
            }

            if (_activeRoi != ActiveRoiTarget.None)
            {
                LogDraftInteraction("DRAW_START", "忽略重复点击", $"当前={_activeRoi}, 请求={target}");
                return;
            }

            CancelCurrentRoiDrawing("切换绘制目标");
            _activeRoi = target;
            switch (target)
            {
                case ActiveRoiTarget.Barcode:
                    selectbroi = true;
                    SelectBarcodeROI.Background = System.Windows.Media.Brushes.OrangeRed;
                    break;
                case ActiveRoiTarget.Position:
                    selectproi = true;
                    SelectPositionROI.Background = System.Windows.Media.Brushes.Orange;
                    break;
                case ActiveRoiTarget.Dimension:
                    selectdroi = true;
                    SelectDimensionROI.Background = System.Windows.Media.Brushes.Orange;
                    break;
                case ActiveRoiTarget.MeasureObject1:
                    selectmeasureobject1roi = true;
                    SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Lime;
                    break;
                case ActiveRoiTarget.MeasureObject2:
                    selectmeasureobject2roi = true;
                    SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Cyan;
                    break;
                case ActiveRoiTarget.LineDetect:
                    selectlinedetectroi = true;
                    SelectLineDetectROI.Background = System.Windows.Media.Brushes.Gold;
                    break;
            }

            UpdateDraftStatusText();
            LogDraftInteraction("DRAW_START", "开始", $"目标={target}");
        }

        /// <summary>统一释放图像控件上的鼠标捕获（先把内部标志置 false，防止 LostMouseCapture 重入取消刚提交的结果）。</summary>
        private void ReleaseRoiMouseCapture()
        {
            _isPointerCaptured = false;
            UIElement target = _captureTarget;
            _captureTarget = null;
            try
            {
                if (target != null && target.IsMouseCaptured)
                {
                    target.ReleaseMouseCapture();
                }
                else if (show_image_ctr != null && show_image_ctr.IsMouseCaptured)
                {
                    show_image_ctr.ReleaseMouseCapture();
                }
            }
            catch
            {
                // 释放捕获失败不影响状态复位
            }
        }

        /// <summary>
        /// 取消当前手势与选择状态，释放鼠标捕获并按当前草稿 ROI 重绘显示，不写回共享工具。
        /// </summary>
        private void CancelCurrentRoiDrawing(string reason)
        {
            var previous = _activeRoi;
            _activeRoi = ActiveRoiTarget.None;
            ReleaseRoiMouseCapture();
            ResetDrawingStates();
            if (t != null)
            {
                refreshrectangle();
            }
            UpdateDraftStatusText();
            RefreshSaveButtonEnabledOnly();
            if (previous != ActiveRoiTarget.None)
            {
                LogDraftInteraction("DRAW_CANCEL", "取消", $"目标={previous}, 原因={reason}");
            }
        }

        private void RefreshSaveButtonEnabledOnly()
        {
            if (SaveDraftProjectButton != null)
            {
                SaveDraftProjectButton.IsEnabled = EnsureEditable() && IsDraftDirty();
            }
        }

        /// <summary>
        /// 保存草稿：先在内存构建独立候选工具（深拷贝草稿），将 XML 与草稿示教图放入同一原子文件事务提交。
        /// 任一文件暂存或替换失败：正式 XML/JPG 不动、在线内存不动、草稿保留可重试；
        /// 全部成功：草稿复印到在线、草稿本身保留不销毁且与在线不共享引用。
        /// </summary>
        internal bool CommitDraftToLiveToolAndSave(out string errorMessage)
        {
            errorMessage = string.Empty;
            if (!EnsureEditable())
            {
                errorMessage = "当前没有编辑权限或权限已结束，草稿未写入在线与工程文件";
                return false;
            }
            if (_draftTool == null || _liveTool == null)
            {
                errorMessage = "草稿或共享工具未就绪";
                return false;
            }

            CancelCurrentRoiDrawing("保存工程前取消手势");
            FlushPendingTextBindings();

            ToolModel candidate = null;
            try
            {
                candidate = vml.Main.CreateToolSnapshotCopy(_liveTool);
                if (candidate == null || !vml.Main.CommitDraftToolToLive(_draftTool, candidate, true))
                {
                    errorMessage = "草稿深拷贝到候选工具失败，在线与正式文件未改动";
                    return false;
                }

                string projectDirectory = System.IO.Path.Combine(
                    vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Prjdir,
                    vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Name);
                string officialJpgPath = System.IO.Path.Combine(projectDirectory, $"Tool{_liveTool.Index}.jpg");
                candidate.CurrentBitmapFileName = _draftImageDirty || !string.IsNullOrWhiteSpace(_temporaryImagePath)
                    ? officialJpgPath
                    : _liveTool.CurrentBitmapFileName;

                List<BusbarCompressionSystem.Utils.AtomicFileSetItem> extraItems = null;
                if (!string.IsNullOrWhiteSpace(_temporaryImagePath) && File.Exists(_temporaryImagePath))
                {
                    extraItems = new List<BusbarCompressionSystem.Utils.AtomicFileSetItem>
                    {
                        new BusbarCompressionSystem.Utils.AtomicFileSetItem
                        {
                            SourceFilePath = _temporaryImagePath,
                            TargetPath = officialJpgPath
                        }
                    };
                }

                if (!vml.Main.SavePrjXmls(extraItems, candidate, out string saveError))
                {
                    errorMessage = $"工程保存失败：{saveError}。正式 XML 与示教图保持上一版，在线工具与草稿均未改动，可排除原因后重试";
                    LogDraftInteraction("PROJECT_SAVE", "失败并保留草稿", errorMessage);
                    return false;
                }

                // 文件与快照全部成功后，才把同一份草稿深拷贝应用到在线工具（引用与草稿完全断开）。
                if (!vml.Main.CommitDraftToolToLive(_draftTool, _liveTool, true))
                {
                    errorMessage = "工程文件已保存，但写入在线内存异常，请立即重开工具设置核对";
                    LogDraftInteraction("PROJECT_SAVE", "在线内存应用异常", errorMessage);
                    return false;
                }
                _liveTool.CurrentBitmapFileName = candidate.CurrentBitmapFileName;
                _draftTool.CurrentBitmapFileName = candidate.CurrentBitmapFileName;

                if (!string.IsNullOrWhiteSpace(_temporaryImagePath))
                {
                    CleanupTemporaryDraftImage();
                }
                _draftImageDirty = false;
                _imageSizeMismatchPendingCheck = false;
                _configBaseline = CaptureConfigBaseline(t);
                refreshrectangle();
                RefreshSaveAndDirtyStatus();

                LogDraftInteraction("PROJECT_SAVE", "完成", $"Tool{_liveTool.Index} 保存工程成功，草稿保留且与在线不共享引用");
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"工程保存发生异常（正式文件保持上一版，草稿保留）：{ex.Message}";
                LogDraftInteraction("PROJECT_SAVE", "异常", errorMessage);
                return false;
            }
            finally
            {
                candidate?.Image?.Dispose();
                candidate?.ShapeMatch?.ReleaseModel();
            }
        }

        private void RestoreLiveToolSnapshot(ToolModel snapshot, ToolModel live)
        {
            if (snapshot == null || live == null)
            {
                return;
            }
            // 只恢复配置白名单与示教图，绝不回写在线运行结果/状态字段。
            vml.Main.CommitDraftToolToLive(snapshot, live, true);
        }

        private void CleanupTemporaryDraftImage()
        {
            string path = _temporaryImagePath;
            _temporaryImagePath = string.Empty;
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                LogDraftInteraction("TEMP_IMAGE_CLEANUP", "失败", $"临时图片={path}, 原因={ex.Message}");
            }
        }

        /// <summary>把草稿恢复为在线当前版本（深拷贝、不共享引用），窗口保持打开。</summary>
        internal bool DiscardDraftChangesInPlace(string reason)
        {
            CancelCurrentRoiDrawing("放弃修改恢复在线版本");
            if (!vml.Main.CommitDraftToolToLive(_liveTool, _draftTool, true))
            {
                ShowNotice("恢复在线版本失败，草稿保持原状，请重试", "放弃修改失败", MessageBoxIcon.Error);
                return false;
            }

            CleanupTemporaryDraftImage();
            _draftImageDirty = false;
            _imageSizeMismatchPendingCheck = false;
            ApplyDraftDisplayImage(GetDraftOriginalBitmap());
            _configBaseline = CaptureConfigBaseline(_draftTool);
            refreshrectangle();
            UpdateROIParamsUIVisibility();
            zoom_all();
            RefreshSaveAndDirtyStatus();
            LogDraftInteraction("DRAFT_DISCARD", "恢复为在线当前版本", $"Tool{_liveTool?.Index}, 原因={reason}");
            return true;
        }

        /// <summary>ModelWindow 发布成功后回调：同步已发布的模板特征/基准/匹配参数与示教图到本草稿及基线，防止再保存工程时覆盖刚发布模板。</summary>
        internal void OnModelPublishedFromModelWindow(ToolModel liveTool, bool teachingImagePublished)
        {
            if (liveTool == null || _draftTool == null)
            {
                return;
            }

            string[] publishedKeys =
            {
                "TemplateFeatures", "TemplateFeatureImageWidth", "TemplateFeatureImageHeight",
                "PositionROI", "MinScore", "CandidateMinScore", "AllowAngleDelta",
                "InitX", "InitY", "ReferenceMatchRow", "ReferenceMatchCol", "ReferenceMatchAngleDeg", "ReferencePoseConfigured"
            };
            foreach (string name in publishedKeys)
            {
                CopySingleConfigProperty(liveTool, _draftTool, name);
            }
            _draftTool.CurrentBitmapFileName = liveTool.CurrentBitmapFileName;

            if (teachingImagePublished)
            {
                CleanupTemporaryDraftImage();
                _draftImageDirty = false;
                _imageSizeMismatchPendingCheck = false;
                if (MainViewModel.IsValidHalconImage(liveTool.Image))
                {
                    HOperatorSet.CopyImage(liveTool.Image, out HObject copied);
                    HObject oldDraftImage = _draftTool.Image;
                    _draftTool.Image = copied;
                    oldDraftImage?.Dispose();
                }
                ApplyDraftDisplayImage(GetDraftOriginalBitmap());
            }

            foreach (string name in publishedKeys)
            {
                var property = typeof(ToolModel).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (property != null)
                {
                    _configBaseline[name] = SerializeConfigValue(property.GetValue(_draftTool, null));
                }
            }

            refreshrectangle();
            UpdateROIParamsUIVisibility();
            RefreshSaveAndDirtyStatus();
            LogDraftInteraction("MODEL_PUBLISH_SYNC", "已同步发布模板到设置草稿",
                $"Tool{_liveTool?.Index}, 示教图同步={teachingImagePublished}, 草稿其它参数仍脏={IsDraftDirty()}");
        }

        private static void CopySingleConfigProperty(ToolModel source, ToolModel target, string propertyName)
        {
            var property = typeof(ToolModel).GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (property == null)
            {
                return;
            }
            object cloned = MainViewModel.DeepCloneConfigValue(property.GetValue(source, null), property.PropertyType);
            property.SetValue(target, cloned, null);
        }

        /// <summary>ModelWindow 放弃/加载已发布版本回调：若外层草稿有未保存换图，同步恢复为在线示教图与 PositionROI。</summary>
        internal void OnModelDraftRevertedToOnline()
        {
            if (!HasDraftTeachingImageChange)
            {
                return;
            }
            CleanupTemporaryDraftImage();
            _draftImageDirty = false;
            _imageSizeMismatchPendingCheck = false;
            CopySingleConfigProperty(_liveTool, _draftTool, "PositionROI");
            if (MainViewModel.IsValidHalconImage(_liveTool.Image))
            {
                HOperatorSet.CopyImage(_liveTool.Image, out HObject copied);
                HObject oldDraftImage = _draftTool.Image;
                _draftTool.Image = copied;
                oldDraftImage?.Dispose();
            }
            ApplyDraftDisplayImage(GetDraftOriginalBitmap());
            _configBaseline["PositionROI"] = SerializeConfigValue(_draftTool.PositionROI);
            refreshrectangle();
            zoom_all();
            RefreshSaveAndDirtyStatus();
            LogDraftInteraction("DRAFT_IMAGE_REVERT", "随模型草稿放弃恢复在线示教图", $"Tool{_liveTool?.Index}");
        }

        /// <summary>
        /// 权限到期、切工程或关软件时调用：先提交未失焦输入框文本再判脏，取消手势并放弃草稿，写日志并统一提示。
        /// </summary>
        public bool TryCloseForPermissionLoss(out string notice)
        {
            return TryCloseForPermissionLoss("权限结束/切工程/关软件", out notice);
        }

        public bool TryCloseForPermissionLoss(string reason, out string notice)
        {
            if (_permissionSessionEnded)
            {
                notice = string.Empty;
                return false;
            }

            FlushPendingTextBindings();
            bool hadActiveGesture = _activeRoi != ActiveRoiTarget.None;
            bool hadDraft = IsDraftDirty() || hadActiveGesture;

            _permissionSessionEnded = true;
            CancelCurrentRoiDrawing("权限结束或会话切换");
            CleanupTemporaryDraftImage();

            LogDraftInteraction("DRAFT_DISCARD", "权限/会话回收放弃草稿",
                $"Tool{_liveTool?.Index}, 原因={reason}, 有未保存草稿={hadDraft}, 含未完成手势={hadActiveGesture}");

            notice = hadDraft
                ? "未保存的草稿已放弃，在线配方与工程文件保持上一版"
                : string.Empty;

            try
            {
                _suppressClosePrompt = true;
                Close();
            }
            finally
            {
                _suppressClosePrompt = false;
            }
            return hadDraft;
        }

        private void WindowX_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            bool discardRequested = _suppressClosePrompt || _permissionSessionEnded;
            CancelCurrentRoiDrawing("关闭工具设置");
            if (discardRequested)
            {
                CleanupTemporaryDraftImage();
                return;
            }

            if (!EnsureEditable() && !_isReadOnly)
            {
                FlushPendingTextBindings();
                bool hadDirty = IsDraftDirty();
                _permissionSessionEnded = true;
                _suppressClosePrompt = true;
                CleanupTemporaryDraftImage();
                LogDraftInteraction("DRAFT_DISCARD", "关窗时发现权限已结束", $"Tool{_liveTool?.Index}, 有未保存草稿={hadDirty}");
                ShowNotice(hadDirty
                    ? "编辑权限已结束，未保存的草稿已放弃，在线配方与工程文件保持上一版"
                    : "编辑权限已结束，窗口已关闭", "权限已回收", MessageBoxIcon.Warning);
                return;
            }

            FlushPendingTextBindings();
            if (!IsDraftDirty())
            {
                return;
            }

            MessageBoxResult result = AskDialog(
                "当前工具存在未保存的工程草稿（含未失焦输入框内容）。\n" +
                "【是】保存工程并退出（把草稿复印到在线并写工程 XML）；\n" +
                "【否】放弃草稿并退出（在线配方与工程文件保持上一版）；\n" +
                "【取消】继续编辑。",
                "未保存草稿",
                MessageBoxButton.YesNoCancel,
                MessageBoxIcon.Question);

            if (result == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                LogDraftInteraction("DRAFT_CLOSE", "继续编辑", "操作员取消关闭");
                return;
            }

            if (result == MessageBoxResult.Yes)
            {
                if (!CommitDraftToLiveToolAndSave(out string error))
                {
                    ShowNotice(error, "保存工程失败", MessageBoxIcon.Error);
                    e.Cancel = true;
                    return;
                }
            }
            else
            {
                LogDraftInteraction("DRAFT_DISCARD", "放弃草稿", $"Tool{_liveTool?.Index} 关窗放弃未保存草稿");
                CleanupTemporaryDraftImage();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            _dirtyCheckTimer?.Stop();
            CleanupTemporaryDraftImage();
            if (_draftTool != null)
            {
                try { _draftTool.Image?.Dispose(); } catch { }
                _draftTool.Image = null;
                try { _draftTool.ShapeMatch?.ReleaseModel(); } catch { }
            }
            base.OnClosed(e);
        }

        private void WindowX_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelCurrentRoiDrawing("Esc");
                e.Handled = true;
            }
        }

        private void WindowX_Deactivated(object sender, EventArgs e)
        {
            if (_activeRoi != ActiveRoiTarget.None)
            {
                CancelCurrentRoiDrawing("窗口失焦");
            }
        }

        private void ContentControl_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_activeRoi != ActiveRoiTarget.None)
            {
                CancelCurrentRoiDrawing("鼠标失捕获");
            }
        }

        private static bool IsFiniteNumber(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>读取草稿当前示教图的实际像素宽高（不用 NaN 的 Canvas.Width，也不用全局旧 ShowBitmapSource）。</summary>
        private void GetCanvasImageSize(out double width, out double height)
        {
            width = 0;
            height = 0;
            BitmapSource bs = GetDraftCanvasBitmapSource();
            if (bs != null && bs.PixelWidth > 0 && bs.PixelHeight > 0)
            {
                width = bs.PixelWidth;
                height = bs.PixelHeight;
                return;
            }

            HTuple hw = null, hh = null;
            try
            {
                if (MainViewModel.IsValidHalconImage(t?.Image))
                {
                    HOperatorSet.GetImageSize(t.Image, out hw, out hh);
                    width = hw.I;
                    height = hh.I;
                    if (width > 0 && height > 0)
                    {
                        return;
                    }
                }
            }
            catch
            {
                // 继续走 ActualWidth 兜底
            }
            finally
            {
                hw?.Dispose();
                hh?.Dispose();
            }

            if (show_image_canvas != null
                && IsFiniteNumber(show_image_canvas.ActualWidth)
                && IsFiniteNumber(show_image_canvas.ActualHeight))
            {
                width = show_image_canvas.ActualWidth;
                height = show_image_canvas.ActualHeight;
            }
        }

        /// <summary>
        /// 矩形 ROI 几何校验（按图像实际像素宽高）：拒绝非有限坐标、四边越界、小于 5px 极小框，保留旧值。
        /// 贴底边/右边拖动到边界像素时按合法最大像素索引 W-1/H-1 收敛，保证在线 reduce_domain 合法。
        /// </summary>
        public static bool TryValidateRectRoiGeometry(
            System.Windows.Point p1, System.Windows.Point p2, double imageWidth, double imageHeight,
            out int row1, out int col1, out int row2, out int col2, out string error)
        {
            row1 = col1 = row2 = col2 = 0;
            error = string.Empty;
            if (!IsFiniteNumber(imageWidth) || !IsFiniteNumber(imageHeight) || imageWidth < 6 || imageHeight < 6
                || !IsFiniteNumber(p1.X) || !IsFiniteNumber(p1.Y) || !IsFiniteNumber(p2.X) || !IsFiniteNumber(p2.Y)
                || p1.X < 0 || p1.Y < 0 || p2.X < 0 || p2.Y < 0
                || p1.X > imageWidth || p1.Y > imageHeight || p2.X > imageWidth || p2.Y > imageHeight)
            {
                error = $"ROI 超出图像范围（图像 {imageWidth:0}x{imageHeight:0} px），已保留原值";
                return false;
            }

            double left = Math.Min(p1.X, p2.X);
            double top = Math.Min(p1.Y, p2.Y);
            double right = Math.Max(p1.X, p2.X);
            double bottom = Math.Max(p1.Y, p2.Y);
            if (right - left < 5 || bottom - top < 5)
            {
                error = "ROI 太小（宽和高均需至少 5 像素），已保留原值";
                return false;
            }

            int maxCol = (int)Math.Floor(imageWidth) - 1;
            int maxRow = (int)Math.Floor(imageHeight) - 1;
            col1 = Math.Max(0, (int)Math.Floor(left));
            row1 = Math.Max(0, (int)Math.Floor(top));
            col2 = Math.Min(maxCol, (int)Math.Ceiling(right));
            row2 = Math.Min(maxRow, (int)Math.Ceiling(bottom));
            if (col2 < col1 + 5 || row2 < row1 + 5 || col1 > maxCol || row1 > maxRow)
            {
                error = "ROI 整数化后过小或超出图像范围，已保留原值";
                return false;
            }

            return true;
        }

        public static bool TryValidateCircleRoiGeometry(
            System.Windows.Point center, System.Windows.Point edge, double imageWidth, double imageHeight,
            out double centerRow, out double centerCol, out double radius, out string error)
        {
            centerRow = centerCol = radius = 0;
            error = string.Empty;
            if (!IsFiniteNumber(imageWidth) || !IsFiniteNumber(imageHeight) || imageWidth < 10 || imageHeight < 10
                || !IsFiniteNumber(center.X) || !IsFiniteNumber(center.Y)
                || !IsFiniteNumber(edge.X) || !IsFiniteNumber(edge.Y)
                || center.X < 0 || center.Y < 0 || edge.X < 0 || edge.Y < 0
                || center.X >= imageWidth || center.Y >= imageHeight || edge.X >= imageWidth || edge.Y >= imageHeight)
            {
                error = $"圆形 ROI 超出图像范围（图像 {imageWidth:0}x{imageHeight:0} px），已保留原值";
                return false;
            }

            double dx = edge.X - center.X;
            double dy = edge.Y - center.Y;
            radius = Math.Sqrt(dx * dx + dy * dy);
            if (radius < 5)
            {
                error = "圆形半径太小（至少 5 像素），已保留原值";
                return false;
            }

            if (center.X - radius < 0 || center.Y - radius < 0
                || center.X + radius > imageWidth - 1 || center.Y + radius > imageHeight - 1)
            {
                error = "圆形 ROI 边缘超出图像范围，已保留原值";
                return false;
            }

            centerCol = center.X;
            centerRow = center.Y;
            return true;
        }

        public static bool TryValidateLineRoiGeometry(
            System.Windows.Point p1, System.Windows.Point p2, double imageWidth, double imageHeight,
            out int row1, out int col1, out int row2, out int col2, out string error)
        {
            row1 = col1 = row2 = col2 = 0;
            error = string.Empty;
            if (!IsFiniteNumber(imageWidth) || !IsFiniteNumber(imageHeight) || imageWidth < 6 || imageHeight < 6
                || !IsFiniteNumber(p1.X) || !IsFiniteNumber(p1.Y) || !IsFiniteNumber(p2.X) || !IsFiniteNumber(p2.Y)
                || p1.X < 0 || p1.Y < 0 || p2.X < 0 || p2.Y < 0
                || p1.X >= imageWidth || p1.Y >= imageHeight || p2.X >= imageWidth || p2.Y >= imageHeight)
            {
                error = $"线段 ROI 超出图像范围（图像 {imageWidth:0}x{imageHeight:0} px），已保留原值";
                return false;
            }

            double length = Math.Sqrt(Math.Pow(p2.X - p1.X, 2) + Math.Pow(p2.Y - p1.Y, 2));
            if (length < 5)
            {
                error = "线段太短（至少 5 像素），已保留原值";
                return false;
            }

            col1 = Math.Min((int)imageWidth - 1, Math.Max(0, (int)Math.Round(p1.X)));
            row1 = Math.Min((int)imageHeight - 1, Math.Max(0, (int)Math.Round(p1.Y)));
            col2 = Math.Min((int)imageWidth - 1, Math.Max(0, (int)Math.Round(p2.X)));
            row2 = Math.Min((int)imageHeight - 1, Math.Max(0, (int)Math.Round(p2.Y)));
            double roundedLength = Math.Sqrt(Math.Pow(col2 - col1, 2) + Math.Pow(row2 - row1, 2));
            if (roundedLength < 5)
            {
                error = "线段取整后太短（至少 5 像素），已保留原值";
                return false;
            }
            return true;
        }

        private bool TryValidateRectRoi(System.Windows.Point p1, System.Windows.Point p2,
            out int row1, out int col1, out int row2, out int col2, out string error)
        {
            GetCanvasImageSize(out double w, out double h);
            return TryValidateRectRoiGeometry(p1, p2, w, h, out row1, out col1, out row2, out col2, out error);
        }

        private bool TryValidateCircleRoi(System.Windows.Point center, System.Windows.Point edge,
            out double centerRow, out double centerCol, out double radius, out string error)
        {
            GetCanvasImageSize(out double w, out double h);
            return TryValidateCircleRoiGeometry(center, edge, w, h, out centerRow, out centerCol, out radius, out error);
        }

        private bool TryValidateLineRoi(System.Windows.Point p1, System.Windows.Point p2,
            out int row1, out int col1, out int row2, out int col2, out string error)
        {
            GetCanvasImageSize(out double w, out double h);
            return TryValidateLineRoiGeometry(p1, p2, w, h, out row1, out col1, out row2, out col2, out error);
        }

        private void RejectRoi(string error)
        {
            CancelCurrentRoiDrawing("几何校验拒绝");
            ShowNotice(error, "ROI 无效", MessageBoxIcon.Warning, 5000);
            LogDraftInteraction("DRAW_REJECT", "几何校验", error);
        }

        private void AcceptRoi(string details)
        {
            _imageSizeMismatchPendingCheck = false;
            CancelCurrentRoiDrawing("绘制完成");
            refreshrectangle();
            UpdateROIParamsUIVisibility();
            RefreshSaveAndDirtyStatus();
            LogDraftInteraction("DRAW_COMPLETE", "提交", details);
        }

        private void CancelCurrentRoiDrawing_Click(object sender, RoutedEventArgs e)
        {
            CancelCurrentRoiDrawing("操作员点击取消");
        }

        private void SaveDraftProjectButton_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                ShowNotice("当前未开启编辑权限或权限已结束，不能保存工程", "权限校验", MessageBoxIcon.Warning);
                return;
            }

            if (!CommitDraftToLiveToolAndSave(out string error))
            {
                ShowNotice(error, "保存工程失败", MessageBoxIcon.Error);
                return;
            }

            ShowNotice("工程已保存：草稿已复印到在线并写入工程 XML（保存后草稿保留、与在线不共用引用；未改模板模型 .shm）",
                "保存工程", MessageBoxIcon.Success, 6000);
        }

        /// <summary>放弃修改：草稿恢复为在线当前版本，草稿本身与窗口继续保留，不关闭窗口。</summary>
        private void DiscardDraftButton_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                ShowNotice("当前没有编辑权限，操作已忽略", "权限校验", MessageBoxIcon.Warning);
                return;
            }
            if (DiscardDraftChangesInPlace("点击放弃修改按钮"))
            {
                ShowNotice("已放弃未保存修改：草稿已恢复为在线当前版本（窗口保持打开，在线与工程文件未改动）",
                    "放弃修改", MessageBoxIcon.Info, 5000);
            }
        }

        #endregion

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

                    // 按当前测量类型同步 ROI 类型（Line/Circle），只写草稿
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

                ApplyDraftDisplayImage(GetDraftOriginalBitmap());
                UpdateROIParamsUIVisibility();
                refreshrectangle();
                ResetDrawingStates();
                zoom_all();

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
                // 初始规范化完成后再记录基线，保证刚打开时“无未保存修改”、保存按钮置灰。
                _configBaseline = CaptureConfigBaseline(t);
                RefreshSaveAndDirtyStatus();

                if (_dirtyCheckTimer == null)
                {
                    _dirtyCheckTimer = new System.Windows.Threading.DispatcherTimer(
                        TimeSpan.FromMilliseconds(500),
                        System.Windows.Threading.DispatcherPriority.Background,
                        (s, args) => RefreshSaveAndDirtyStatus(),
                        Dispatcher);
                }
                _dirtyCheckTimer.Start();

                if (_isReadOnly || !EnsureEditable())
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
            if (SaveDraftProjectButton != null)
            {
                SaveDraftProjectButton.IsEnabled = false;
                CancelRoiDrawingButton.IsEnabled = false;
            }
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
            return !_isReadOnly
                && !_permissionSessionEnded
                && !_isClosed
                && vml != null
                && vml.Main != null
                && vml.Main.DataModel != null
                && vml.Main.DataModel.FaraVisionDataModel != null
                && vml.Main.DataModel.FaraVisionDataModel.Settingmodel != null
                && vml.Main.DataModel.FaraVisionDataModel.Settingmodel.permission;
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
                ShowNotice("当前未开启编辑权限或权限已结束，不能更换示教图", "权限校验", MessageBoxIcon.Warning);
                return;
            }

            try
            {
                OpenFileDialog ofd = new OpenFileDialog
                {
                    Filter = "图片文件|*.jpg;*.jpeg;*.bmp;*.png|JPG文件|*.jpg;*.jpeg|BMP文件|*.bmp|PNG文件|*.png"
                };
                if (ofd.ShowDialog() == true)
                {
                    SelectTeachingImageForDraft(ofd.FileName, true);
                }
            }
            catch (Exception ex)
            {
                ShowNotice(ex.Message, "错误", MessageBoxIcon.Error, 10000);
            }
        }

        /// <summary>
        /// 选择示教图到草稿：先在临时文件落盘并生成位图成功后才替换草稿图像，立刻显示；
        /// 正式 ToolN.jpg 只在“保存工程”或“保存并发布”成功时才替换，放弃不会覆盖正式图。
        /// </summary>
        internal bool SelectTeachingImageForDraft(string filename, bool promptSizeMismatch)
        {
            if (!EnsureEditable())
            {
                ShowNotice("当前没有编辑权限，不能选择示教图", "权限校验", MessageBoxIcon.Warning);
                return false;
            }

            int oldWidth = 0, oldHeight = 0;
            try
            {
                if (MainViewModel.IsValidHalconImage(t.Image))
                {
                    HTuple ow = null, oh = null;
                    HOperatorSet.GetImageSize(t.Image, out ow, out oh);
                    oldWidth = ow.I;
                    oldHeight = oh.I;
                    ow?.Dispose();
                    oh?.Dispose();
                }
            }
            catch { }

            string nextTemporaryPath = null;
            bool adopted = false;
            try
            {
                // 1. 先读入独立新图并生成临时 JPG（失败不碰草稿原图与旧临时路径）
                HObject newImage = null;
                try
                {
                    HOperatorSet.ReadImage(out newImage, filename);
                }
                catch (Exception readEx)
                {
                    ShowNotice($"图片读取失败：{readEx.Message}", "选择示教图失败", MessageBoxIcon.Error);
                    return false;
                }

                try
                {
                    HTuple nw = null, nh = null;
                    HOperatorSet.GetImageSize(newImage, out nw, out nh);
                    int width = nw.I, height = nh.I;
                    nw?.Dispose();
                    nh?.Dispose();
                    if (width <= 0 || height <= 0)
                    {
                        ShowNotice("所选图片尺寸无效（宽或高为 0）", "选择示教图失败", MessageBoxIcon.Warning);
                        return false;
                    }

                    string temporaryDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BusbarCompressionSystem", "DraftImages");
                    Directory.CreateDirectory(temporaryDirectory);
                    nextTemporaryPath = System.IO.Path.Combine(temporaryDirectory, $"Tool{t.Index}-{Guid.NewGuid():N}.jpg");
                    // 统一写成标准 JPG 临时副本，正式 ToolN.jpg 格式保持不变。
                    HOperatorSet.WriteImage(newImage, "jpg", 0, nextTemporaryPath);
                    if (!File.Exists(nextTemporaryPath) || new FileInfo(nextTemporaryPath).Length == 0)
                    {
                        throw new IOException("草稿临时示教图写入失败或文件为空");
                    }

                    // 2. 位图转换成功后才切换草稿对象
                    BitmapSource displayBitmap = vml.Main.CreateFrozenBitmapSourceFromImage(newImage, false);
                    if (displayBitmap == null)
                    {
                        throw new InvalidOperationException("新示教图转换为界面显示位图失败");
                    }

                    CancelCurrentRoiDrawing("选图前取消未完成绘制");
                    HObject previousImage = t.Image;
                    t.Image = newImage;
                    newImage = null;
                    previousImage?.Dispose();

                    CleanupTemporaryDraftImage();
                    _temporaryImagePath = nextTemporaryPath;
                    nextTemporaryPath = null;
                    _draftImageDirty = true;
                    adopted = true;

                    ApplyDraftDisplayImage(displayBitmap);
                    ResetDrawingStates();
                    refreshrectangle();
                    zoom_all();
                    RefreshSaveAndDirtyStatus();

                    // 3. 新图尺寸变化时明确提示核对旧 ROI，绝不默默错位
                    bool sizeChanged = oldWidth > 0 && oldHeight > 0 && (oldWidth != width || oldHeight != height);
                    if (sizeChanged)
                    {
                        _imageSizeMismatchPendingCheck = true;
                        string mismatchMsg =
                            $"新示教图尺寸由 {oldWidth}x{oldHeight} px 变为 {width}x{height} px。旧 ROI 坐标未自动缩放，可能错位，请逐一核对或重画相关 ROI（放弃不会覆盖正式示教图）。";
                        LogDraftInteraction("IMAGE_SELECT_SIZE_MISMATCH", "提示核对", $"Tool{t.Index}, {oldWidth}x{oldHeight} -> {width}x{height}");
                        UpdateDraftStatusText();
                        if (promptSizeMismatch)
                        {
                            ShowNotice(mismatchMsg, "示教图尺寸已变化", MessageBoxIcon.Warning, 9000);
                        }
                    }
                    else
                    {
                        LogDraftInteraction("IMAGE_SELECT", "选图成功仅进草稿", $"Tool{t.Index}, 尺寸={width}x{height}");
                    }
                    return true;
                }
                finally
                {
                    newImage?.Dispose();
                }
            }
            catch (Exception ex)
            {
                ShowNotice($"选图失败（草稿原图与正式示教图均未改变）：{ex.Message}", "选择示教图失败", MessageBoxIcon.Error);
                LogDraftInteraction("IMAGE_SELECT_FAIL", "异常", ex.Message);
                return false;
            }
            finally
            {
                if (!adopted && !string.IsNullOrWhiteSpace(nextTemporaryPath))
                {
                    try
                    {
                        if (File.Exists(nextTemporaryPath))
                        {
                            File.Delete(nextTemporaryPath);
                        }
                    }
                    catch { }
                }
            }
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
            HandleCanvasPointerMove(e.GetPosition(show_image_canvas), e.LeftButton == MouseButtonState.Pressed);
        }

        /// <summary>拖动/两击移动核心状态机：全程夹取到图像像素范围内更新预览，保证预览有限且始终可见。</summary>
        internal void HandleCanvasPointerMove(System.Windows.Point currentPoint, bool leftButtonPressed)
        {
            if (!EnsureEditable() || _activeRoi == ActiveRoiTarget.None)
            {
                return;
            }

            // 拖动手势中鼠标键已松开（典型为窗口外松开未收到 MouseUp）：立即取消复位，保留旧 ROI。
            if (_started && !leftButtonPressed)
            {
                CancelCurrentRoiDrawing("鼠标在窗口外松开，状态已复位");
                LogDraftInteraction("DRAW_POINTER_UP_OUTSIDE", "状态复位", $"目标={_activeRoi}");
                return;
            }

            if (!IsFiniteNumber(currentPoint.X) || !IsFiniteNumber(currentPoint.Y))
            {
                return;
            }

            GetCanvasImageSize(out double canvasWidth, out double canvasHeight);
            if (!IsFiniteNumber(canvasWidth) || !IsFiniteNumber(canvasHeight) || canvasWidth <= 0 || canvasHeight <= 0)
            {
                return;
            }

            double x = Math.Max(0, Math.Min(canvasWidth, currentPoint.X));
            double y = Math.Max(0, Math.Min(canvasHeight, currentPoint.Y));

            // 圆形ROI预览：半径同时限制在图像内可放下的最大半径，预览永不飞出边界且有限
            if (_circleDrawingInProgress && !_isFirstCircleClick)
            {
                double maxFitRadius = Math.Min(Math.Min(_circleCenter.X, canvasWidth - _circleCenter.X),
                    Math.Min(_circleCenter.Y, canvasHeight - _circleCenter.Y));
                maxFitRadius = Math.Max(0, maxFitRadius - 0.5);
                double rawRadius = Math.Sqrt(Math.Pow(x - _circleCenter.X, 2) + Math.Pow(y - _circleCenter.Y, 2));
                double previewRadius = Math.Min(rawRadius, maxFitRadius);
                if (IsFiniteNumber(previewRadius) && previewRadius >= 0)
                {
                    UpdateCirclePreview(_circleCenter, previewRadius);
                }
                return;
            }

            if (_circleDrawingInProgress && _isFirstCircleClick)
            {
                UpdateCirclePreview(_circleCenter, 0);
                return;
            }

            // 线段ROI预览：两击等待第二点时不按住左键也跟手（修正原首击后无预览问题）
            if (_lineDrawingInProgress && !_isFirstLineClick)
            {
                if (_activeRoi == ActiveRoiTarget.MeasureObject1)
                {
                    LineMeasureObject1.X2 = x;
                    LineMeasureObject1.Y2 = y;
                }
                else if (_activeRoi == ActiveRoiTarget.MeasureObject2)
                {
                    LineMeasureObject2.X2 = x;
                    LineMeasureObject2.Y2 = y;
                }
                else if (_activeRoi == ActiveRoiTarget.LineDetect)
                {
                    LineLineDetect.X2 = x;
                    LineLineDetect.Y2 = y;
                }
                return;
            }

            // 矩形ROI拖动实时预览：始终有限且在图像内可见
            if (_started)
            {
                var rect = new Rect(_downPoint, new System.Windows.Point(x, y));
                System.Windows.Shapes.Rectangle target = _activeRoi == ActiveRoiTarget.Barcode
                    ? RectangleBarcode
                    : _activeRoi == ActiveRoiTarget.Position ? RectanglePosition : RectangleDimension;
                if (rect.IsEmpty || !IsFiniteNumber(rect.Width) || !IsFiniteNumber(rect.Height))
                {
                    return;
                }
                target.Margin = new Thickness(rect.Left, rect.Top, 0, 0);
                target.Width = rect.Width;
                target.Height = rect.Height;
            }
        }

        private void rectange_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            HandleCanvasPointerDown(e.GetPosition(show_image_canvas));
        }

        /// <summary>鼠标按下核心状态机：按草稿图像像素尺寸校验起点并尝试鼠标捕获。</summary>
        internal void HandleCanvasPointerDown(System.Windows.Point clickPoint)
        {
            if (!EnsureEditable() || _activeRoi == ActiveRoiTarget.None || t == null)
            {
                return;
            }

            GetCanvasImageSize(out double canvasWidth, out double canvasHeight);
            if (!IsFiniteNumber(canvasWidth) || !IsFiniteNumber(canvasHeight) || canvasWidth <= 0 || canvasHeight <= 0
                || !IsFiniteNumber(clickPoint.X) || !IsFiniteNumber(clickPoint.Y)
                || clickPoint.X < 0 || clickPoint.Y < 0 || clickPoint.X > canvasWidth || clickPoint.Y > canvasHeight)
            {
                RejectRoi($"起点超出图像范围（图像 {canvasWidth:0}x{canvasHeight:0} px），已保留原值");
                return;
            }

            // 捕获鼠标：真实按住左键时 WPF CaptureMouse 返回 true，窗口外松开也能收到 MouseUp；
            // 若捕获失败也不把状态卡死，由 Move(leftButton=false)/Deactivated/LostCapture 兜底复位。
            if (!_isPointerCaptured)
            {
                _captureTarget = show_image_ctr;
                bool captured = false;
                try
                {
                    captured = _captureTarget != null && _captureTarget.CaptureMouse();
                }
                catch
                {
                    captured = false;
                }
                _isPointerCaptured = captured;
                if (!captured)
                {
                    _captureTarget = null;
                }
            }

            if ((_activeRoi == ActiveRoiTarget.MeasureObject1 && t.MeasureObject1ROI.Type == ROIType.Circle) ||
                (_activeRoi == ActiveRoiTarget.MeasureObject2 && t.MeasureObject2ROI.Type == ROIType.Circle))
            {
                if (!_circleDrawingInProgress)
                {
                    _circleCenter = clickPoint;
                    _circleDrawingInProgress = true;
                    _isFirstCircleClick = true;
                    InitializeCirclePreview();
                    UpdateCirclePreview(_circleCenter, 0);
                }
                return;
            }

            if ((_activeRoi == ActiveRoiTarget.MeasureObject1 && t.MeasureObject1ROI.Type == ROIType.Line) ||
                (_activeRoi == ActiveRoiTarget.MeasureObject2 && t.MeasureObject2ROI.Type == ROIType.Line) ||
                _activeRoi == ActiveRoiTarget.LineDetect)
            {
                if (!_lineDrawingInProgress)
                {
                    _lineStartPoint = clickPoint;
                    _lineDrawingInProgress = true;
                    _isFirstLineClick = true;

                    System.Windows.Shapes.Line target = _activeRoi == ActiveRoiTarget.MeasureObject1
                        ? LineMeasureObject1
                        : _activeRoi == ActiveRoiTarget.MeasureObject2 ? LineMeasureObject2 : LineLineDetect;
                    target.X1 = clickPoint.X;
                    target.Y1 = clickPoint.Y;
                    target.X2 = clickPoint.X;
                    target.Y2 = clickPoint.Y;
                }
                return;
            }

            if (_activeRoi == ActiveRoiTarget.Position || _activeRoi == ActiveRoiTarget.Barcode || _activeRoi == ActiveRoiTarget.Dimension)
            {
                _downPoint = clickPoint;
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
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }
            HandleCanvasPointerUp(e.GetPosition(show_image_canvas));
        }

        /// <summary>
        /// 鼠标抬起核心状态机：矩形松开提交/拒绝并释放捕获；
        /// 圆与线第一击抬起只切换“等待第二点”并保留捕获与跟手预览，第二击完成或校验拒绝统一释放捕获复位。
        /// </summary>
        internal void HandleCanvasPointerUp(System.Windows.Point endPoint)
        {
            if (_activeRoi == ActiveRoiTarget.None)
            {
                return;
            }

            string error;
            if (_circleDrawingInProgress)
            {
                if (_isFirstCircleClick)
                {
                    _isFirstCircleClick = false;
                    UpdateDraftStatusText();
                    return;
                }

                if (!TryValidateCircleRoi(_circleCenter, endPoint, out double centerRow, out double centerCol, out double radius, out error))
                {
                    RejectRoi(error);
                    return;
                }

                if (_activeRoi == ActiveRoiTarget.MeasureObject1)
                {
                    t.MeasureObject1ROI.CircleCenterRow = centerRow;
                    t.MeasureObject1ROI.CircleCenterCol = centerCol;
                    t.MeasureObject1ROI.CircleRadius = radius;
                }
                else if (_activeRoi == ActiveRoiTarget.MeasureObject2)
                {
                    t.MeasureObject2ROI.CircleCenterRow = centerRow;
                    t.MeasureObject2ROI.CircleCenterCol = centerCol;
                    t.MeasureObject2ROI.CircleRadius = radius;
                }

                RemoveCirclePreview();
                AcceptRoi($"目标={_activeRoi}, 圆心=({centerRow:F1},{centerCol:F1}), 半径={radius:F1}");
                return;
            }

            if (_lineDrawingInProgress)
            {
                if (_isFirstLineClick)
                {
                    _isFirstLineClick = false;
                    UpdateDraftStatusText();
                    return;
                }

                if (!TryValidateLineRoi(_lineStartPoint, endPoint, out int lRow1, out int lCol1, out int lRow2, out int lCol2, out error))
                {
                    RejectRoi(error);
                    return;
                }

                if (_activeRoi == ActiveRoiTarget.MeasureObject1)
                {
                    t.MeasureObject1ROI.Row1 = lRow1;
                    t.MeasureObject1ROI.Col1 = lCol1;
                    t.MeasureObject1ROI.Row2 = lRow2;
                    t.MeasureObject1ROI.Col2 = lCol2;
                }
                else if (_activeRoi == ActiveRoiTarget.MeasureObject2)
                {
                    t.MeasureObject2ROI.Row1 = lRow1;
                    t.MeasureObject2ROI.Col1 = lCol1;
                    t.MeasureObject2ROI.Row2 = lRow2;
                    t.MeasureObject2ROI.Col2 = lCol2;
                }
                else if (_activeRoi == ActiveRoiTarget.LineDetect)
                {
                    t.LineDetectROI.Type = ROIType.Line;
                    t.LineDetectROI.Row1 = lRow1;
                    t.LineDetectROI.Col1 = lCol1;
                    t.LineDetectROI.Row2 = lRow2;
                    t.LineDetectROI.Col2 = lCol2;
                }

                AcceptRoi($"目标={_activeRoi}, 起点=({lRow1},{lCol1}), 终点=({lRow2},{lCol2})");
                return;
            }

            if (_started)
            {
                if (!TryValidateRectRoi(_downPoint, endPoint, out int row1, out int col1, out int row2, out int col2, out error))
                {
                    RejectRoi(error);
                    return;
                }

                if (_activeRoi == ActiveRoiTarget.Barcode)
                {
                    t.BarCodeROI.Row1 = row1;
                    t.BarCodeROI.Col1 = col1;
                    t.BarCodeROI.Row2 = row2;
                    t.BarCodeROI.Col2 = col2;
                }
                else if (_activeRoi == ActiveRoiTarget.Position)
                {
                    t.PositionROI.Row1 = row1;
                    t.PositionROI.Col1 = col1;
                    t.PositionROI.Row2 = row2;
                    t.PositionROI.Col2 = col2;
                }
                else if (_activeRoi == ActiveRoiTarget.Dimension)
                {
                    t.DimensionROI.Row1 = row1;
                    t.DimensionROI.Col1 = col1;
                    t.DimensionROI.Row2 = row2;
                    t.DimensionROI.Col2 = col2;
                }

                AcceptRoi($"目标={_activeRoi}, 矩形=({row1},{col1})-({row2},{col2})");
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
                if (t == null)
                {
                    return;
                }
                // 刷新二维码ROI（只刷新草稿画布，不触碰共享工具）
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

                if (t.LineDetectROI != null)
                {
                    LineLineDetect.X1 = t.LineDetectROI.Col1;
                    LineLineDetect.Y1 = t.LineDetectROI.Row1;
                    LineLineDetect.X2 = t.LineDetectROI.Col2;
                    LineLineDetect.Y2 = t.LineDetectROI.Row2;
                    if (t.TestMode == TestModes.直线检测)
                    {
                        LineLineDetect.Visibility = Visibility.Visible;
                    }
                }

                // ROI 行/列属性无 PropertyChanged 通知，重绘叠加框时同步把草稿 ROI 数值刷新到对应只读显示文本框，
                // 避免界面数字仍显示旧值，或后续误触发旧文本回写。
                RefreshRoiBoundTextBoxes();
            }
            catch (Exception ex)
            {
                LogDraftInteraction("ROI_REFRESH", "异常", ex.Message);
            }

        }

        /// <summary>把草稿中的 ROI 数值刷新到绑定 ROI 子属性的 TextBox（只改界面显示，不写模型）。</summary>
        private void RefreshRoiBoundTextBoxes()
        {
            try
            {
                RefreshRoiTextBoxesInElement(this);
            }
            catch
            {
                // 控件尚未完全实例化时忽略
            }
        }

        private static void RefreshRoiTextBoxesInElement(DependencyObject element)
        {
            if (element == null)
            {
                return;
            }
            if (element is TextBox textBox)
            {
                var binding = textBox.GetBindingExpression(TextBox.TextProperty);
                string path = binding?.ParentBinding?.Path?.Path;
                if (!string.IsNullOrEmpty(path)
                    && (path.StartsWith("PositionROI.", StringComparison.Ordinal)
                        || path.StartsWith("BarCodeROI.", StringComparison.Ordinal)
                        || path.StartsWith("DimensionROI.", StringComparison.Ordinal)
                        || path.StartsWith("MeasureObject1ROI.", StringComparison.Ordinal)
                        || path.StartsWith("MeasureObject2ROI.", StringComparison.Ordinal)
                        || path.StartsWith("LineDetectROI.", StringComparison.Ordinal)))
                {
                    binding.UpdateTarget();
                }
            }

            int count = VisualTreeHelper.GetChildrenCount(element);
            for (int i = 0; i < count; i++)
            {
                RefreshRoiTextBoxesInElement(VisualTreeHelper.GetChild(element, i));
            }
        }
        #endregion

        //private bool mouseDown = false;
        private System.Windows.Point mouseXY;
        int X, Y = 0;
        private void Show_image_ctr_MouseMove(object sender, MouseEventArgs e)
        {
            try
            {
                if (show_image_ctr == null || t == null)
                {
                    return;
                }

                var pos = e.GetPosition(show_image_ctr);
                if (!IsFiniteNumber(pos.X) || !IsFiniteNumber(pos.Y))
                {
                    return;
                }
                X = (int)pos.X;
                Y = (int)pos.Y;
                t.Tposition.X = X;
                t.Tposition.Y = Y;

                DateTime nowUtc = DateTime.UtcNow;
                if ((nowUtc - _lastPixelProbeUtc).TotalMilliseconds < PixelProbeIntervalMs)
                {
                    return;
                }
                _lastPixelProbeUtc = nowUtc;
                // 取色读草稿画布当前图，不读全局旧 ShowBitmapSource
                var color = vml.Main.GetPixelData(X, Y, GetDraftCanvasBitmapSource());
                if (color != null)
                {
                    t.TColor = color;
                }
            }
            catch (Exception ex)
            {
                LogDraftInteraction("PIXEL_PROBE", "异常", ex.Message);
            }
        }

        internal void BeginPositionRoiDrawingForTest()
        {
            BeginRoiDrawing(ActiveRoiTarget.Position);
        }

        internal bool IsRoiGestureActive
        {
            get { return _activeRoi != ActiveRoiTarget.None; }
        }

        internal bool IsPointerCaptureFlagSet
        {
            get { return _isPointerCaptured; }
        }




        private void ContentControl_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            rectange_MouseDown(sender, e);
        }
        private void ContentControl_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            rectange_MouseUp(sender, e);
        }

        private void ContentControl_MouseMove(object sender, MouseEventArgs e)
        {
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
                GetCanvasImageSize(out double w, out double h);
                if (w > 0 && h > 0)
                {
                    zoom_all(w, h);
                }
            }
            catch
            {
                // 窗口尚未完成布局时跳过缩放
            }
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
            BeginRoiDrawing(ActiveRoiTarget.Position);
        }

        private void SelectBarcodeROI_Click(object sender, RoutedEventArgs e)
        {
            BeginRoiDrawing(ActiveRoiTarget.Barcode);
        }

        /// <summary>
        /// 打开模型设置前校验模板匹配搜索 ROI：
        /// 新建模板工具未画过搜索 ROI（默认 0,0-0,0 无效矩形）时，按草稿示教图原尺寸自动补全图默认搜索范围（仅改草稿）；
        /// 已设过有效 ROI 的已有工具仍走原范围校验，不擅自改动。
        /// </summary>
        /// <returns>true 表示 PositionROI 有效，可进入模型特征圈选；false 时提示先修正 ROI。</returns>
        /// <summary>
        /// 当工具 PositionROI 未设（无效矩形）且示教图尺寸有效时，把给定工具的 PositionROI 补为整图默认搜索矩形。
        /// 仅作用于传入的工具对象（SettingForm 草稿或 ModelWindow 私有快照），不直接触碰在线工具；已有有效 ROI 不改动。
        /// </summary>
        internal static bool TryEnsureDraftDefaultPositionRoi(ToolModel tool, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (tool == null)
            {
                errorMessage = "当前工具草稿为空，无法默认模板匹配ROI";
                return false;
            }
            if (tool.PositionROI != null && tool.PositionROI.IsValidRectangle())
            {
                return true;
            }

            HTuple w = null, h = null;
            try
            {
                if (!MainViewModel.IsValidHalconImage(tool.Image))
                {
                    errorMessage = "草稿示教图为空，请先选择示教图";
                    return false;
                }
                HOperatorSet.GetImageSize(tool.Image, out w, out h);
                int width = w.I, height = h.I;
                if (width < 5 || height < 5)
                {
                    errorMessage = $"草稿示教图尺寸过小（{width}x{height}px），无法默认模板匹配ROI";
                    return false;
                }

                if (tool.PositionROI == null)
                {
                    tool.PositionROI = new ROI();
                }
                tool.PositionROI.Type = ROIType.Rectangle;
                tool.PositionROI.Row1 = 0;
                tool.PositionROI.Col1 = 0;
                tool.PositionROI.Row2 = height - 1;
                tool.PositionROI.Col2 = width - 1;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"默认模板匹配ROI计算失败：{ex.Message}";
                return false;
            }
            finally
            {
                w?.Dispose();
                h?.Dispose();
            }
        }

        private bool EnsurePositionRoiForModelSetting()
        {
            if (t != null && (t.PositionROI == null || !t.PositionROI.IsValidRectangle()))
            {
                if (TryEnsureDraftDefaultPositionRoi(t, out string defaultRoiError))
                {
                    refreshrectangle();
                    LogDraftInteraction("MODEL_OPEN_DEFAULT_ROI", "自动补全图默认搜索范围",
                        $"Tool{t.Index} 未设模板匹配ROI，草稿默认设为 (0,0)-({t.PositionROI.Row2},{t.PositionROI.Col2})");
                }
                else
                {
                    NoticeBox.Show(defaultRoiError, "提示", MessageBoxIcon.Warning, true, 6000);
                    return false;
                }
            }

            if (t?.PositionROI != null && t.PositionROI.IsValidRectangle())
            {
                GetCanvasImageSize(out double w, out double h);
                var roi = t.PositionROI;
                bool inBounds = w <= 0 || h <= 0
                    || (roi.Row1 >= 0 && roi.Col1 >= 0 && roi.Row2 < h && roi.Col2 < w);
                if (inBounds)
                {
                    return true;
                }
                NoticeBox.Show(
                    $"模板匹配 ROI 超出当前草稿示教图（{w:0}x{h:0} px）范围，请重新框选后再打开模型设置。",
                    "提示", MessageBoxIcon.Warning, true, 6000);
                return false;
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
                FlushPendingTextBindings();
                string shmfilename = $"{vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Prjdir}\\{vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Name}\\Tool{t.Index}.shm";
                CancelCurrentRoiDrawing("打开模型设置");
                ModelWindow modelWindow = new ModelWindow(t.Image, shmfilename, t, _liveTool, HasDraftTeachingImageChange)
                {
                    Owner = this
                };
                MainWindow mainWindow = Owner as MainWindow
                    ?? (Owner as Window)?.Owner as MainWindow
                    ?? Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
                if (mainWindow != null)
                {
                    mainWindow.ActiveModelWindow = modelWindow;
                }
                try
                {
                    modelWindow.ShowDialog();
                }
                finally
                {
                    if (mainWindow != null && ReferenceEquals(mainWindow.ActiveModelWindow, modelWindow))
                    {
                        mainWindow.ActiveModelWindow = null;
                    }
                }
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
        /// 应用当前工具参数：本轮限制为仅当前工具，不再批量覆盖所有工具的判定阈值。
        /// 跨工具同步属于高风险批量写参数操作，需另行立项并逐工具确认。
        /// </summary>
        private void ApplyAll_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureEditable())
            {
                return;
            }

            if (!EnsureShapeMatchParametersValid("应用当前工具参数"))
            {
                return;
            }

            LogDraftInteraction("APPLY_CURRENT_TOOL", "限制范围", $"仅当前Tool{t?.Index}，不覆盖其他工具");
            NoticeBox.Show("已限制为当前工具生效，不会覆盖其他工具的阈值与偏差参数；如需保存请点击“保存工程”。",
                "提示", MessageBoxIcon.Info, true, 5000);
        }

        private void SelectDimensionROI_Click(object sender, RoutedEventArgs e)
        {
            BeginRoiDrawing(ActiveRoiTarget.Dimension);
        }

        private void DimensionApply_Click(object sender, RoutedEventArgs e)
        {
            int area = vml.Main.CoculateDimension(t.Image, t, vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow, true);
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
                    int area = vml.Main.CoculateDimension(image, t, vml.Main.DataModel.FaraVisionDataModel.Settingmodel.HWindow, true);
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
            BeginRoiDrawing(ActiveRoiTarget.MeasureObject1);
        }

        private void SelectMeasureObject2ROI_Click(object sender, RoutedEventArgs e)
        {
            BeginRoiDrawing(ActiveRoiTarget.MeasureObject2);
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
        /// <summary>兼容旧私有入口：统一走安全的草稿选图流程（正式 ToolN.jpg 仅保存/发布时替换）。</summary>
        private bool LoadAndConvertImage(string filename)
        {
            return SelectTeachingImageForDraft(filename, true);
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
            _isFirstLineClick = true;
            
            // 恢复按钮背景色
            SelectBarcodeROI.Background = System.Windows.Media.Brushes.Gray;
            SelectPositionROI.Background = System.Windows.Media.Brushes.Gray;
            SelectDimensionROI.Background = System.Windows.Media.Brushes.Gray;
            SelectMeasureObject1ROI.Background = System.Windows.Media.Brushes.Gray;
            SelectMeasureObject2ROI.Background = System.Windows.Media.Brushes.Gray;
            SelectLineDetectROI.Background = System.Windows.Media.Brushes.Gray;
            
            // 清理临时预览控件和单一活动绘制目标
            RemoveCirclePreview();
            _activeRoi = ActiveRoiTarget.None;
            UpdateDraftStatusText();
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
            BeginRoiDrawing(ActiveRoiTarget.LineDetect);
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
