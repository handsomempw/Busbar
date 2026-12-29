using System;
using PositionDetect.ViewModel;
using Panuon.WPF.UI;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace PositionDetect
{
    /// <summary>
    /// 模板示教图和特征侧栏的交互入口。
    /// 使用 HWindowControlWPF 的非阻塞鼠标事件状态机：左键按下、拖动预览、松开完成，Esc 或取消按钮取消。
    /// 一次只允许一个绘制手势，绘制中禁用删除、撤销、重置、预览与发布；正式配方和 .shm 由外层模型窗口统一发布。
    /// </summary>
    public partial class UserControl1 : UserControl
    {
        PositionDetectViewModel vm = null;

        /// <summary>当前手势起点（HALCON 原图像素坐标）。</summary>
        private double _startRow;
        private double _startCol;
        /// <summary>当前手势是否处于按下拖动状态。</summary>
        private bool _pointerDown;
        /// <summary>当前手势锁定的 HALCON 原生子窗口句柄（Win32 SetCapture）。</summary>
        private IntPtr _halconCaptureHwnd = IntPtr.Zero;
        private Window _hookedWindow;
        private Stopwatch _drawWatch;

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr GetCapture();
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        /// <summary>模型设置窗口的示教 HALCON 窗口控件，供外层会话显式绑定。</summary>
        public HalconDotNet.HWindowControlWPF TeachWindow
        {
            get { return HWindow; }
        }

        public UserControl1()
        {
            InitializeComponent();
            vm = (PositionDetectViewModel)DataContext;
            Loaded += UserControl1_Loaded;
            Unloaded += UserControl1_Unloaded;
        }

        private void UserControl1_Loaded(object sender, RoutedEventArgs e)
        {
            _hookedWindow = Window.GetWindow(this);
            if (_hookedWindow != null)
            {
                _hookedWindow.Deactivated += HookedWindow_Deactivated;
            }
            HWindow.SizeChanged -= HWindow_SizeChangedForAspectFit;
            HWindow.SizeChanged += HWindow_SizeChangedForAspectFit;
            ScheduleAspectFitDisplayRefresh();
        }

        private void UserControl1_Unloaded(object sender, RoutedEventArgs e)
        {
            HWindow.SizeChanged -= HWindow_SizeChangedForAspectFit;
            if (_hookedWindow != null)
            {
                _hookedWindow.Deactivated -= HookedWindow_Deactivated;
                _hookedWindow = null;
            }
            ResetPointerStateOnly();
        }

        /// <summary>
        /// 窗口尺寸变化（如最大化、拖动改变大小）后，在原生窗口 extents 更新完再按原图宽高比刷新底图 part，
        /// 保证图片始终不拉伸压缩，且叠加区域与底图处于同一坐标系。
        /// </summary>
        private void HWindow_SizeChangedForAspectFit(object sender, SizeChangedEventArgs e)
        {
            ScheduleAspectFitDisplayRefresh();
        }

        private void ScheduleAspectFitDisplayRefresh()
        {
            if (!IsLoaded)
            {
                return;
            }
            // ContextIdle 排在窗口 Loaded（Normal 优先级）回调之后执行，避免覆盖已发布模型刚画出的红色轮廓；
            // 当前 part 已与窗口等比时直接跳过，不重绘、不擦除叠加层。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new System.Action(() =>
            {
                if (vm == null || !IsLoaded || vm.DATA.image == null || vm.DATA.IsBusy || vm.DATA.IsDrawing)
                {
                    return;
                }
                if (vm.DATA.HWindow != null && !ReferenceEquals(vm.DATA.HWindow, HWindow))
                {
                    return;
                }
                if (IsCurrentPartAspectFit())
                {
                    return;
                }
                vm.RefreshRegionDisplay(true);
            }));
        }

        private bool IsCurrentPartAspectFit()
        {
            HalconDotNet.HTuple r1 = null, c1 = null, r2 = null, c2 = null;
            try
            {
                if (HWindow?.HalconWindow == null)
                {
                    return true;
                }
                HWindow.HalconWindow.GetWindowExtents(out int extRow, out int extCol, out int viewWidth, out int viewHeight);
                if (viewWidth <= 0 || viewHeight <= 0)
                {
                    return true;
                }
                HalconDotNet.HOperatorSet.GetPart((HalconDotNet.HTuple)HWindow.HalconWindow, out r1, out c1, out r2, out c2);
                double partWidth = c2.D - c1.D + 1.0;
                double partHeight = r2.D - r1.D + 1.0;
                if (partWidth <= 0 || partHeight <= 0)
                {
                    return false;
                }
                double partAspect = partWidth / partHeight;
                double viewAspect = (double)viewWidth / viewHeight;
                return System.Math.Abs(partAspect / viewAspect - 1.0) < 0.01;
            }
            catch
            {
                return true;
            }
            finally
            {
                r1?.Dispose();
                c1?.Dispose();
                r2?.Dispose();
                c2?.Dispose();
            }
        }

        private void HookedWindow_Deactivated(object sender, System.EventArgs e)
        {
            if (_pointerDown || (vm != null && vm.DATA.IsDrawing))
            {
                CancelPointerGesture("窗口失焦取消绘制");
            }
        }

        /// <summary>
        /// 不把鼠标状态交给 WPF MouseDevice（WPF 未收到按下会把同步 Move 误判成已松开），
        /// 直接锁住 HALCON 原生子窗口，保证拖出图外也能收到 HALCON HMouseUp 统一收尾。
        /// </summary>
        private void BeginHalconMouseCapture()
        {
            try
            {
                IntPtr halconHwnd = ResolveHalconNativeWindow();
                if (halconHwnd == IntPtr.Zero)
                {
                    return;
                }
                SetCapture(halconHwnd);
                _halconCaptureHwnd = halconHwnd;
            }
            catch
            {
                _halconCaptureHwnd = IntPtr.Zero;
            }
        }

        private void ReleaseHalconMouseCapture()
        {
            IntPtr captureHwnd = _halconCaptureHwnd;
            _halconCaptureHwnd = IntPtr.Zero;
            if (captureHwnd == IntPtr.Zero)
            {
                return;
            }
            try
            {
                if (GetCapture() == captureHwnd)
                {
                    ReleaseCapture();
                }
            }
            catch
            {
                // 释放捕获失败不影响内部状态复位
            }
        }

        private IntPtr ResolveHalconNativeWindow()
        {
            if (HWindow == null)
            {
                return IntPtr.Zero;
            }
            HwndHost host = FindHwndHost(HWindow);
            if (host == null || host.Handle == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            return FindWindowEx(host.Handle, IntPtr.Zero, null, null);
        }

        private static HwndHost FindHwndHost(DependencyObject root)
        {
            if (root == null)
            {
                return null;
            }
            if (root is HwndHost host)
            {
                return host;
            }
            int childCount = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < childCount; i++)
            {
                HwndHost found = FindHwndHost(VisualTreeHelper.GetChild(root, i));
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        private void ResetPointerStateOnly()
        {
            _pointerDown = false;
            ReleaseHalconMouseCapture();
        }

        private void CancelPointerGesture(string reason)
        {
            _pointerDown = false;
            ReleaseHalconMouseCapture();
            vm?.CancelCurrentDraw(reason);
        }

        /// <summary>切换特征圈选状态。暂停前先取消未完成手势，已提交区域始终保留。</summary>
        private void ToggleFeatureEditing_Click(object sender, RoutedEventArgs e)
        {
            if (vm == null || vm.DATA.IsBusy || vm.DATA.IsDrawing)
            {
                return;
            }

            CancelPointerGesture("暂停圈选");
            vm.DATA.ROImode = !vm.DATA.ROImode;
            if (vm.DATA.ROImode)
            {
                vm.RefreshRegionDisplay();
            }
        }

        private void DrawIncludeRectangle_Click(object sender, RoutedEventArgs e)
        {
            vm?.BeginFeatureDraw(FeatureDrawMode.IncludeRect);
        }

        private void DrawIncludeCircle_Click(object sender, RoutedEventArgs e)
        {
            vm?.BeginFeatureDraw(FeatureDrawMode.IncludeCircle);
        }

        private void DrawExcludeRectangle_Click(object sender, RoutedEventArgs e)
        {
            vm?.BeginFeatureDraw(FeatureDrawMode.ExcludeRect);
        }

        private void CancelDraw_Click(object sender, RoutedEventArgs e)
        {
            CancelPointerGesture("操作员点击取消");
        }

        private void UndoFeature_Click(object sender, RoutedEventArgs e)
        {
            if (vm != null && !vm.DATA.IsDrawing && !vm.DATA.IsBusy)
            {
                vm.Undo();
            }
        }

        /// <summary>
        /// HWindowControlWPF 非阻塞左键按下：记录原图坐标起点并初始化轻量草稿轮廓。
        /// </summary>
        private void HWindow_HMouseDown(object sender, HalconDotNet.HMouseEventArgsWPF e)
        {
            if (vm == null || vm.DATA.ActiveDrawMode == FeatureDrawMode.None || vm.DATA.IsBusy)
            {
                return;
            }

            if (e.Button.ToString().IndexOf("Left", System.StringComparison.OrdinalIgnoreCase) < 0)
            {
                return;
            }

            Focus();
            string error;
            vm.BeginDraftPreview(e.Row, e.Column, out error);
            if (!string.IsNullOrEmpty(error))
            {
                _pointerDown = false;
                NoticeBox.Show(error, "区域无效", MessageBoxIcon.Warning, true, 5000);
                return;
            }

            _startRow = e.Row;
            _startCol = e.Column;
            _pointerDown = true;
            _drawWatch = Stopwatch.StartNew();
            BeginHalconMouseCapture();
        }

        /// <summary>拖动中只更新轻量草稿轮廓，不做 Union、建模或逐点日志。</summary>
        private void HWindow_HMouseMove(object sender, HalconDotNet.HMouseEventArgsWPF e)
        {
            if (!_pointerDown || vm == null || vm.DATA.ActiveDrawMode == FeatureDrawMode.None)
            {
                return;
            }

            vm.UpdateDraftPreview(_startRow, _startCol, e.Row, e.Column);
        }

        /// <summary>左键松开：统一校验并完成或拒绝本次绘制，复位单一状态。</summary>
        private void HWindow_HMouseUp(object sender, HalconDotNet.HMouseEventArgsWPF e)
        {
            if (!_pointerDown)
            {
                return;
            }

            _pointerDown = false;
            ReleaseHalconMouseCapture();
            if (vm == null || vm.DATA.ActiveDrawMode == FeatureDrawMode.None)
            {
                return;
            }
            if (e.Button.ToString().IndexOf("Left", System.StringComparison.OrdinalIgnoreCase) < 0)
            {
                return;
            }

            long elapsedMs = _drawWatch != null ? _drawWatch.ElapsedMilliseconds : 0;
            string error = vm.CommitFeatureDraw(_startRow, _startCol, e.Row, e.Column, elapsedMs);
            if (!string.IsNullOrEmpty(error))
            {
                NoticeBox.Show(error, "区域无效", MessageBoxIcon.Warning, true, 5000);
            }
        }

        /// <summary>Esc 取消当前手势；与取消按钮走同一条安全复位路径。</summary>
        private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelPointerGesture("Esc");
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control
                && vm != null && !vm.DATA.IsDrawing && !vm.DATA.IsBusy)
            {
                vm.Undo();
                e.Handled = true;
            }
        }

        /// <summary>
        /// 清空全部需要二次确认；确认前先取消未完成手势，已发布模型继续生效。
        /// </summary>
        private void ResetTemplateFeatures_Click(object sender, RoutedEventArgs e)
        {
            if (vm == null || vm.DATA.IsBusy)
            {
                return;
            }

            if (!vm.DATA.HasAnyTemplateFeatures)
            {
                return;
            }

            CancelPointerGesture("清空全部前取消手势");

            MessageBoxResult first = MessageBoxX.Show(
                $"即将清空当前窗口中的全部 {vm.DATA.Objects.Count} 个包含区和排除区。已发布模型继续生效，确认继续？",
                "重新示教（第 1 次确认）",
                MessageBoxButton.YesNo,
                MessageBoxIcon.Question,
                DefaultButton.NoCancel);
            if (first != MessageBoxResult.Yes)
            {
                return;
            }

            MessageBoxResult second = MessageBoxX.Show(
                "再次确认：清空后必须重新圈选、预览并点“保存并发布”，在线模板才会更新。确认清空？",
                "重新示教（第 2 次确认）",
                MessageBoxButton.YesNo,
                MessageBoxIcon.Warning,
                DefaultButton.NoCancel);
            if (second == MessageBoxResult.Yes)
            {
                vm.StartNewTemplateTeaching();
            }
        }

        /// <summary>选中变化只刷新高亮，不重置整个视图和底图。</summary>
        private void FeatureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (vm != null && !vm.DATA.IsBusy)
            {
                vm.RefreshRegionDisplay();
            }
        }

        private void FeatureList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete)
            {
                vm?.deletelistitem();
            }
        }

        private void FeatureList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject source = e.OriginalSource as DependencyObject;
            while (source != null && !(source is ListBoxItem))
            {
                source = VisualTreeHelper.GetParent(source);
            }

            if (source is ListBoxItem item)
            {
                item.IsSelected = true;
                item.Focus();
            }
        }

        private void DeleteSelectedFeature_Click(object sender, RoutedEventArgs e)
        {
            vm?.deletelistitem();
        }

        /// <summary>将当前 HALCON 窗口交给新的 PositionDetect 会话，并取消任何残留手势。</summary>
        private void UserControl_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            ResetPointerStateOnly();
            vm = (PositionDetectViewModel)DataContext;
            if (vm != null)
            {
                vm.DATA.HWindow = HWindow;
            }
        }
    }
}
