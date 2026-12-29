using BusbarCompressionSystem.Model.FaraVision;
using BusbarCompressionSystem.Model.FaraVision.Tool;
using BusbarCompressionSystem.Utils;
using BusbarCompressionSystem.ViewModel;
using HalconDotNet;
using Panuon.WPF.UI;
using PositionDetect;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace BusbarCompressionSystem.Model.FaraVision
{
    /// <summary>
    /// 模板匹配/模板定位模型设置窗口。
    /// 模型草稿在窗口打开期间独立存在，四状态闭环：已发布 / 待预览 / 待发布 / 发布失败。
    /// 在线 AOI 只消费已发布模型与基准；发布成功下一帧生效，不做 SN 等待。
    /// </summary>
    public partial class ModelWindow : WindowX
    {
        private ViewModelLocator vml;
        private readonly ToolModel _tool;
        private readonly ToolModel _settingDraftTool;
        private readonly ToolModel _liveTool;

        private List<TemplateFeatureDefinition> _publishedTemplateFeatures = new List<TemplateFeatureDefinition>();
        private int _publishedTemplateImageWidth;
        private int _publishedTemplateImageHeight;
        private double _publishedInitX;
        private double _publishedInitY;
        private double _publishedRefRow;
        private double _publishedRefCol;
        private double _publishedRefAngleDeg;

        private int _restoredFeatureCount;
        private string _sessionRestoreMessage = string.Empty;
        private bool _sessionImageChangedFromSettingDraft;
        private bool _sizeMismatchNeedsReteach;

        private double _draftInitX;
        private double _draftInitY;
        private double _draftRefRow;
        private double _draftRefCol;
        private double _draftRefAngleDeg;
        private bool _draftReferenceValid;
        private double _lastReferenceScore;
        private string _referenceStatusLine = string.Empty;
        private string _detailStatus = string.Empty;

        private bool _restoringSession;
        private bool _sessionDisposed;
        private bool _permissionLost;
        private string _permissionLossReason = "权限结束";

        /// <summary>自动化验收可注入脚本化弹窗结果；生产环境为 null，走真实 Panuon 对话框。</summary>
        internal Func<string, string, MessageBoxButton, MessageBoxIcon, MessageBoxResult> DialogPromptHandler { get; set; }
        /// <summary>自动化验收可拦截非模态气泡通知；生产环境为 null，走真实 NoticeBox。</summary>
        internal Action<string, string, MessageBoxIcon> NoticeHandler { get; set; }

        private Button _recalibrateButton;
        private Button _revertDraftButton;

        /// <summary>当前四状态闭环状态。</summary>
        internal TemplatePublishState CurrentPublishState
        {
            get { return vml.PositionDetectViewModel.DATA.PublishState; }
        }

        /// <summary>是否存在尚未发布的模型草稿（用于权限回收判断与统一提示）。</summary>
        internal bool HasUnsavedModelDraft
        {
            get
            {
                var data = vml?.PositionDetectViewModel?.DATA;
                return data != null && !_permissionLost
                    && (data.PublishState != TemplatePublishState.已发布 || data.IsDrawing);
            }
        }

        /// <summary>
        /// 权限到期、切工程或关软件时放弃本窗口未发布草稿，不弹确认框、不写正式文件。
        /// 返回值表示是否放弃了未确认内容，供主窗口汇总成一次统一提示。
        /// </summary>
        public bool DiscardForPermissionLoss()
        {
            return DiscardForPermissionLoss("权限结束/切工程/关软件");
        }

        public bool DiscardForPermissionLoss(string reason)
        {
            if (_permissionLost)
            {
                return false;
            }

            var data = vml?.PositionDetectViewModel?.DATA;
            bool hadDraft = HasUnsavedModelDraft;
            _permissionLost = true;
            _permissionLossReason = reason;

            if (data != null)
            {
                vml.PositionDetectViewModel.CancelCurrentDraw("模型设置权限结束");
                vml.Main.WriteInteractionLog(
                    "DRAFT",
                    "DISCARD_MODEL_WINDOW",
                    hadDraft ? "已放弃" : "关闭窗口",
                    $"Tool{_tool?.Index}, 原因={reason}, 放弃前有未发布草稿={hadDraft}, 原状态={data.PublishState}");
            }

            try
            {
                Close();
            }
            catch (Exception ex)
            {
                vml?.Main?.WriteInteractionLog("DRAFT", "DISCARD_MODEL_WINDOW", "关闭异常", ex.Message, null, ex);
            }
            return hadDraft;
        }

        /// <summary>
        /// 打开当前工具的模板示教会话：复印草稿/示教图副本，以在线已发布版本作为“已发布”基线。
        /// </summary>
        public ModelWindow(HObject image, string modelFilename, ToolModel tool)
            : this(image, modelFilename, tool, null, false)
        {
        }

        public ModelWindow(HObject image, string modelFilename, ToolModel tool, ToolModel liveTool, bool draftImageChanged)
        {
            _settingDraftTool = tool ?? throw new ArgumentNullException(nameof(tool));
            InitializeComponent();
            vml = (ViewModelLocator)this.FindResource("Locator");

            var tools = vml.Main.DataModel.FaraVisionDataModel.Processmodel.Tools;
            if (liveTool != null && tools.Any(item => ReferenceEquals(item, liveTool)))
            {
                _liveTool = liveTool;
            }
            else
            {
                _liveTool = tools.FirstOrDefault(item => item.Index == _settingDraftTool.Index)
                    ?? (tools.Count > 0 && _settingDraftTool.Index >= 1 && _settingDraftTool.Index <= tools.Count
                        ? tools[_settingDraftTool.Index - 1]
                        : null);
            }
            if (_liveTool == null)
            {
                throw new InvalidOperationException("当前工具不在工程工具列表中，无法打开模型示教窗口");
            }

            _tool = vml.Main.CreateToolSnapshotCopy(_settingDraftTool);
            if (_tool == null)
            {
                throw new InvalidOperationException("模板模型草稿副本创建失败，已取消开窗");
            }
            _sessionImageChangedFromSettingDraft = draftImageChanged;

            var data = vml.PositionDetectViewModel.DATA;
            data.IsBusy = false;
            data.modelID = null;
            data.CanPublishReferenceOnly = false;
            data.PublishState = TemplatePublishState.已发布;
            HObject sourceImage = MainViewModel.IsValidHalconImage(image)
                ? image
                : (_liveTool.Image != null && MainViewModel.IsValidHalconImage(_liveTool.Image) ? _liveTool.Image : null);
            if (sourceImage == null)
            {
                throw new InvalidOperationException("当前工具草稿没有可用示教图像，请先选择示教图");
            }
            data.image?.Dispose();
            HOperatorSet.CopyImage(sourceImage, out data.image);
            userctr.DataContext = vml.PositionDetectViewModel;
            data.HWindow = userctr.TeachWindow;

            data.modelfilename = string.IsNullOrWhiteSpace(modelFilename)
                ? vml.Main.GetShapeModelPath(_liveTool)
                : modelFilename;

            CaptureOnlineBaseline();
            TrySyncPreviewMatchSettings(out string settingsError);
            RestoreTemplateFeatureSession();

            data.Objects.CollectionChanged += OnSessionObjectsChanged;
            data.PropertyChanged += OnDataPropertyChanged;

            EnsureSecondaryStatusButtons();
            UpdateSecondaryButtonStates();

            if (_sizeMismatchNeedsReteach || _sessionImageChangedFromSettingDraft)
            {
                SetPublishState(TemplatePublishState.待预览,
                    !string.IsNullOrWhiteSpace(_sessionRestoreMessage)
                        ? _sessionRestoreMessage
                        : "示教图已在工具设置草稿中更换（尚未替换正式示教图），旧基准对当前草稿失效；请核对 ROI 后预览生成模型。放弃可回到已发布");
            }
            else
            {
                RestoreDraftReferenceFromLive();
                _draftReferenceValid = true;
                _referenceStatusLine = BuildOnlineReferenceStatusLine("在线基准");
                SetPublishState(TemplatePublishState.已发布,
                    File.Exists(data.modelfilename)
                        ? $"已加载在线已发布版本（恢复 {_restoredFeatureCount} 个特征）；在线继续使用当前已发布模型"
                        : "当前工具尚未发布模型；请圈选特征后预览并首次发布");
            }

            if (!string.IsNullOrWhiteSpace(settingsError))
            {
                _detailStatus += "；提示：" + settingsError;
            }

            // 新建模板工具（尚无已发布 .shm 与已发布特征）：开窗即可直接点包含矩形/包含圆形/排除矩形圈选，
            // 不必再先点一次“开始圈选特征”。已有模型/特征的工具维持原默认暂停圈选，保证既有路径不变。
            if (!File.Exists(data.modelfilename) && _publishedTemplateFeatures.Count == 0)
            {
                data.ROImode = true;
            }
            UpdateModelStatusText();
        }

        private void OnDataPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_sessionDisposed)
            {
                return;
            }
            if (e.PropertyName == "IsBusy" || e.PropertyName == "IsDrawing"
                || e.PropertyName == "ActiveDrawMode" || e.PropertyName == "PublishState")
            {
                UpdateSecondaryButtonStates();
            }
        }

        private void EnsureSecondaryStatusButtons()
        {
            _recalibrateButton = FindName("RecalibrateBaseButton") as Button;
            _revertDraftButton = FindName("RevertModelDraftButton") as Button;

            var wrapPanel = (ModelStatusText.Parent as DockPanel)?.Children.OfType<WrapPanel>().FirstOrDefault();
            if (_recalibrateButton == null && wrapPanel != null)
            {
                _recalibrateButton = CreateSecondaryButton("重新校准基准",
                    "高级操作：用当前示教标准图重新匹配并重新定零点（下游跟随框会随新零点整体偏移）。点击先弹确认，确认后进入待发布，点保存并发布后才生效。",
                    recalibrateBase_Click);
                wrapPanel.Children.Add(_recalibrateButton);
            }
            if (_revertDraftButton == null && wrapPanel != null)
            {
                _revertDraftButton = CreateSecondaryButton("放弃未发布修改",
                    "放弃本窗口未发布修改并把在线已发布版本复印回草稿，回到已发布；在线模型与工程文件不变。",
                    revertModelDraft_Click);
                wrapPanel.Children.Add(_revertDraftButton);
            }
        }

        private static Button CreateSecondaryButton(string content, string toolTip, RoutedEventHandler handler)
        {
            var button = new Button
            {
                Content = content,
                ToolTip = toolTip,
                FontSize = 12,
                Height = 26,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(6, 4, 4, 4),
                Background = System.Windows.Media.Brushes.WhiteSmoke,
                Foreground = System.Windows.Media.Brushes.DimGray,
                VerticalAlignment = VerticalAlignment.Center
            };
            button.Click += handler;
            return button;
        }

        private void UpdateSecondaryButtonStates()
        {
            var data = vml?.PositionDetectViewModel?.DATA;
            if (data == null)
            {
                return;
            }
            bool canInteract = data.CanInteract && !_permissionLost && !_sessionDisposed;
            if (_recalibrateButton != null)
            {
                _recalibrateButton.IsEnabled = canInteract;
            }
            if (_revertDraftButton != null)
            {
                _revertDraftButton.IsEnabled = canInteract && data.PublishState != TemplatePublishState.已发布;
            }
        }

        private void CaptureOnlineBaseline()
        {
            _publishedTemplateFeatures = CloneTemplateFeatures(_liveTool.TemplateFeatures);
            _publishedTemplateImageWidth = _liveTool.TemplateFeatureImageWidth;
            _publishedTemplateImageHeight = _liveTool.TemplateFeatureImageHeight;
            _publishedInitX = _liveTool.InitX;
            _publishedInitY = _liveTool.InitY;
            _publishedRefRow = _liveTool.ReferenceMatchRow;
            _publishedRefCol = _liveTool.ReferenceMatchCol;
            _publishedRefAngleDeg = _liveTool.ReferenceMatchAngleDeg;
        }

        private static List<TemplateFeatureDefinition> CloneTemplateFeatures(IEnumerable<TemplateFeatureDefinition> features)
        {
            return (features ?? Enumerable.Empty<TemplateFeatureDefinition>())
                .Where(feature => feature != null)
                .Select(feature => feature.Clone())
                .ToList();
        }

        private void RestoreDraftReferenceFromLive()
        {
            _draftInitX = _liveTool.InitX;
            _draftInitY = _liveTool.InitY;
            _draftRefRow = _liveTool.ReferenceMatchRow;
            _draftRefCol = _liveTool.ReferenceMatchCol;
            _draftRefAngleDeg = _liveTool.ReferenceMatchAngleDeg;
            _lastReferenceScore = 0;
        }

        private string BuildOnlineReferenceStatusLine(string prefix)
        {
            if (_tool.TestMode == TestModes.模板定位)
            {
                return $"基准状态：{prefix}，Row={_draftRefRow:F1}, Col={_draftRefCol:F1}, Angle={_draftRefAngleDeg:F2}°";
            }
            return $"基准状态：{prefix}，X={_draftInitX:F2}, Y={_draftInitY:F2}";
        }

        private void RestoreTemplateFeatureSession()
        {
            _sessionRestoreMessage = string.Empty;
            _sizeMismatchNeedsReteach = false;
            _restoringSession = true;
            try
            {
                if (!TryGetSessionImageSize(out int imageWidth, out int imageHeight, out string imageError))
                {
                    _restoredFeatureCount = vml.PositionDetectViewModel.RestoreTemplateFeatures(
                        Enumerable.Empty<TemplateFeatureDefinition>(), out _);
                    _sessionRestoreMessage = $"示教图尺寸读取失败：{imageError}";
                    _sizeMismatchNeedsReteach = true;
                    return;
                }

                bool hasSavedFeatures = _publishedTemplateFeatures.Count > 0;
                bool hasSavedImageSize = _publishedTemplateImageWidth > 0 && _publishedTemplateImageHeight > 0;
                if (hasSavedFeatures
                    && hasSavedImageSize
                    && (_publishedTemplateImageWidth != imageWidth || _publishedTemplateImageHeight != imageHeight))
                {
                    _restoredFeatureCount = vml.PositionDetectViewModel.RestoreTemplateFeatures(
                        Enumerable.Empty<TemplateFeatureDefinition>(), out _);
                    _sessionRestoreMessage =
                        $"示教图尺寸已变化（已发布 {_publishedTemplateImageWidth}x{_publishedTemplateImageHeight}px，当前 {imageWidth}x{imageHeight}px）：旧特征坐标不直接套用，请核对并重画模板特征";
                    _sizeMismatchNeedsReteach = true;
                    return;
                }

                _restoredFeatureCount = vml.PositionDetectViewModel.RestoreTemplateFeatures(
                    CloneTemplateFeatures(_publishedTemplateFeatures),
                    out _sessionRestoreMessage);
            }
            finally
            {
                _restoringSession = false;
            }
            vml.PositionDetectViewModel.RefreshRegionDisplay(true);
        }

        private bool TryGetSessionImageSize(out int width, out int height, out string errorMessage)
        {
            width = 0;
            height = 0;
            errorMessage = string.Empty;
            HTuple imageWidth = null;
            HTuple imageHeight = null;
            try
            {
                HObject image = vml?.PositionDetectViewModel?.DATA?.image;
                if (image == null)
                {
                    errorMessage = "示教图为空";
                    return false;
                }

                HOperatorSet.GetImageSize(image, out imageWidth, out imageHeight);
                width = imageWidth.I;
                height = imageHeight.I;
                return width > 0 && height > 0;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                imageWidth?.Dispose();
                imageHeight?.Dispose();
            }
        }

        private void WindowX_Loaded(object sender, RoutedEventArgs e)
        {
            var data = vml.PositionDetectViewModel.DATA;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_sessionDisposed || _permissionLost || data.IsBusy)
                {
                    return;
                }
                if (data.PublishState == TemplatePublishState.已发布 && !string.IsNullOrWhiteSpace(data.modelfilename))
                {
                    var watch = Stopwatch.StartNew();
                    bool found = vml.PositionDetectViewModel.DisplayPublishedModelContours(data.modelfilename, out string contourSummary);
                    vml.Main.WriteInteractionLog("PREVIEW", "PUBLISHED_CONTOURS", found ? "完成" : "未显示",
                        $"Tool{_tool.Index}, {contourSummary}", watch.ElapsedMilliseconds);
                    if (found)
                    {
                        _detailStatus += "；" + contourSummary;
                        UpdateModelStatusText();
                    }
                }
            }));
        }

        private void WindowX_Closing(object sender, CancelEventArgs e)
        {
            var data = vml?.PositionDetectViewModel?.DATA;
            if (data == null || _permissionLost)
            {
                return;
            }

            if (data.IsBusy)
            {
                ShowToast("正在预览生成模型或发布，请等待完成后再关闭窗口", "提示", MessageBoxIcon.Warning);
                e.Cancel = true;
                return;
            }

            if (data.IsDrawing)
            {
                vml.PositionDetectViewModel.CancelCurrentDraw("关窗取消未完成手势");
            }

            if (data.PublishState == TemplatePublishState.已发布)
            {
                return;
            }

            MessageBoxResult result;
            if (data.PublishState == TemplatePublishState.待预览)
            {
                result = AskUser(
                    $"当前模板草稿处于【待预览】：修改尚未预览生成模型，不能直接发布；在线继续使用旧模型。\n" +
                    "【是】立即预览生成模型（留在本窗口查看结果）；\n" +
                    "【否】放弃修改并关闭（草稿恢复为在线已发布版本）；\n" +
                    "【取消】继续编辑。",
                    "未发布修改（待预览）", MessageBoxButton.YesNoCancel, MessageBoxIcon.Question);

                if (result == MessageBoxResult.Cancel)
                {
                    e.Cancel = true;
                    LogWindowInteraction("CLOSE_CANCEL", "待预览关窗取消");
                }
                else if (result == MessageBoxResult.No)
                {
                    RevertDraftToPublished("关窗选择放弃草稿", false);
                }
                else
                {
                    e.Cancel = true;
                    StartPreviewModel();
                }
                return;
            }

            result = AskUser(
                $"当前模板草稿有未发布修改（状态：{data.PublishState}），尚未生效；在线继续使用旧模型。\n" +
                "【是】保存并发布后关闭（成功后下一帧生效）；\n" +
                "【否】放弃修改并关闭（在线保持上一版）；\n" +
                "【取消】继续编辑。",
                "未发布修改", MessageBoxButton.YesNoCancel, MessageBoxIcon.Question);

            if (result == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                LogWindowInteraction("CLOSE_CANCEL", "未发布关窗取消");
            }
            else if (result == MessageBoxResult.Yes)
            {
                if (!TryExecutePublish("关窗前保存并发布"))
                {
                    e.Cancel = true;
                }
            }
            else
            {
                RevertDraftToPublished("关窗选择放弃草稿", false);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            CleanupSessionResources();
            base.OnClosed(e);
        }

        private void CleanupSessionResources()
        {
            if (_sessionDisposed)
            {
                return;
            }
            _sessionDisposed = true;

            try
            {
                vml.PositionDetectViewModel.DATA.Objects.CollectionChanged -= OnSessionObjectsChanged;
                vml.PositionDetectViewModel.DATA.PropertyChanged -= OnDataPropertyChanged;

                var data = vml.PositionDetectViewModel.DATA;
                vml.PositionDetectViewModel.CancelCurrentDraw("关闭模板示教窗口");
                vml.PositionDetectViewModel.DisposeTemplateFeatureSession();
                data.modelID = null;
                data.CanPublishReferenceOnly = false;
                data.PublishState = TemplatePublishState.已发布;
                data.IsTemplateRecipeDirty = false;

                if (_tool != null)
                {
                    _tool.Image?.Dispose();
                    _tool.Image = null;
                    _tool.ShapeMatch?.ReleaseModel();
                }

                var mainWindow = Owner as MainWindow
                    ?? (Owner as Window)?.Owner as MainWindow
                    ?? Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
                if (mainWindow != null && ReferenceEquals(mainWindow.ActiveModelWindow, this))
                {
                    mainWindow.ActiveModelWindow = null;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"模板会话清理异常：{ex.Message}");
            }
        }

        /// <summary>同步草稿 PositionROI、角域与分值到模型预览会话；不再要求草稿与在线参数先一致或先保存工程。</summary>
        private bool TrySyncPreviewMatchSettings(out string errorMessage)
        {
            if (_tool == null || vml?.PositionDetectViewModel?.DATA == null)
            {
                errorMessage = "当前工具未就绪";
                return false;
            }

            if (!_tool.TryValidateShapeMatchParameters(out errorMessage))
            {
                errorMessage = $"模板匹配参数无效：{errorMessage}";
                return false;
            }

            if (_tool.PositionROI == null || !_tool.PositionROI.IsValidRectangle())
            {
                SettingForm.TryEnsureDraftDefaultPositionRoi(_tool, out _);
            }

            if (_tool.PositionROI == null || !_tool.PositionROI.IsValidRectangle())
            {
                errorMessage = "模板匹配ROI未设置，请返回工具设置点击“模板匹配ROI-选择”框选搜索范围";
                return false;
            }

            if (TryGetSessionImageSize(out int imgW, out int imgH, out _))
            {
                var roi = _tool.PositionROI;
                if (roi.Row1 < 0 || roi.Col1 < 0 || roi.Row2 >= imgH || roi.Col2 >= imgW
                    || Math.Abs(roi.Row2 - roi.Row1) < 5 || Math.Abs(roi.Col2 - roi.Col1) < 5)
                {
                    errorMessage = $"模板匹配 ROI（{roi.Row1},{roi.Col1}）-（{roi.Row2},{roi.Col2}）超出当前草稿示教图（{imgW}x{imgH}px），请返回工具设置重新框选模板匹配 ROI";
                    return false;
                }
            }

            var data = vml.PositionDetectViewModel.DATA;
            data.PreviewAllowAngleDelta = _tool.AllowAngleDelta;
            data.PreviewCandidateMinScore = _tool.CandidateMinScore;
            data.PreviewMinScore = _tool.MinScore;
            data.PreviewRoiRow1 = _tool.PositionROI.Row1;
            data.PreviewRoiCol1 = _tool.PositionROI.Col1;
            data.PreviewRoiRow2 = _tool.PositionROI.Row2;
            data.PreviewRoiCol2 = _tool.PositionROI.Col2;
            errorMessage = null;
            return true;
        }

        private void SetPublishState(TemplatePublishState state, string detail)
        {
            var data = vml.PositionDetectViewModel.DATA;
            data.PublishState = state;
            data.IsTemplateRecipeDirty = state != TemplatePublishState.已发布;
            _detailStatus = detail;
            UpdateModelStatusText();
            UpdateSecondaryButtonStates();
        }

        private void UpdateModelStatus(string status)
        {
            _detailStatus = status;
            UpdateModelStatusText();
        }

        private void UpdateModelStatusText()
        {
            if (ModelStatusText == null)
            {
                return;
            }
            var data = vml.PositionDetectViewModel.DATA;
            string text = $"模型状态：[{data.PublishState}] {_detailStatus}";
            if (!string.IsNullOrWhiteSpace(_referenceStatusLine))
            {
                text += "\n" + _referenceStatusLine;
            }
            ModelStatusText.Text = text;
            ModelStatusText.ToolTip = text;
        }

        private void ShowModelPublishResult(string message, MessageBoxIcon icon)
        {
            UpdateModelStatus(message);
            ShowToast(message, "模型发布", icon);
        }

        private void ShowToast(string message, string title, MessageBoxIcon icon)
        {
            if (NoticeHandler != null)
            {
                NoticeHandler(message, title, icon);
                return;
            }
            NoticeBox.Show(message, title, icon, true, 8000);
        }

        private MessageBoxResult AskUser(string text, string title, MessageBoxButton buttons, MessageBoxIcon icon)
        {
            if (DialogPromptHandler != null)
            {
                return DialogPromptHandler(text, title, buttons, icon);
            }
            return buttons == MessageBoxButton.OK
                ? MessageBoxX.Show(text, title, buttons, icon)
                : MessageBoxX.Show(text, title, buttons, icon, DefaultButton.NoCancel);
        }

        private void LogWindowInteraction(string action, string details)
        {
            vml.Main.WriteInteractionLog("MODEL_DRAFT", action, details, $"Tool{_tool?.Index}, 状态={CurrentPublishState}");
        }

        private void OnSessionObjectsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (_restoringSession || _sessionDisposed || _permissionLost)
            {
                return;
            }
            var data = vml.PositionDetectViewModel.DATA;
            data.modelID = null;
            data.CanPublishReferenceOnly = false;
            _draftReferenceValid = false;
            _referenceStatusLine = "基准状态：特征已修改，旧基准对当前草稿已失效（预览成功后自动重设）";
            SetPublishState(TemplatePublishState.待预览,
                "特征已修改，发布暂不可用；在线继续使用旧模型。请点【预览生成模型】");
            LogWindowInteraction("FEATURE_CHANGE", "特征增删改，进入待预览，旧基准失效");
        }

        private void previewGenerateModel_Click(object sender, RoutedEventArgs e)
        {
            StartPreviewModel();
        }

        private void StartPreviewModel()
        {
            var data = vml.PositionDetectViewModel.DATA;
            if (data.IsDrawing || data.IsBusy || _permissionLost || _sessionDisposed)
            {
                vml.Main.WriteInteractionLog("PREVIEW", "PREVIEW_START", "忽略重复点击", $"Tool{_tool.Index}");
                return;
            }

            if (!TrySyncPreviewMatchSettings(out string settingsError))
            {
                _draftReferenceValid = false;
                SetPublishState(TemplatePublishState.待预览, settingsError);
                ShowToast(settingsError, "提示", MessageBoxIcon.Warning);
                return;
            }

            data.PublishState = TemplatePublishState.待预览;
            _draftReferenceValid = false;
            UpdateModelStatus("正在后台生成模型并搜索，请稍候…");
            var watch = Stopwatch.StartNew();
            vml.PositionDetectViewModel.showdetect(success =>
            {
                if (_sessionDisposed || _permissionLost)
                {
                    return;
                }

                string summary = data.LastPreviewSummary;
                if (success)
                {
                    ApplyAutoReferenceFromPreview(data);
                    SetPublishState(TemplatePublishState.待发布,
                        string.IsNullOrWhiteSpace(summary) ? "预览成功，待发布" : summary + "；待发布（在线仍用旧模型，发布后才生效）");
                }
                else
                {
                    _draftReferenceValid = false;
                    data.CanPublishReferenceOnly = false;
                    _referenceStatusLine = "基准状态：预览未通过，基准未设定；在线旧模型与旧基准继续生效";
                    SetPublishState(TemplatePublishState.待预览,
                        (string.IsNullOrWhiteSpace(summary) ? "预览生成未通过" : summary) + "；在线继续使用旧模型");
                }

                vml.Main.WriteInteractionLog("PREVIEW", "PREVIEW_END", success ? "完成并自动基准" : "未通过",
                    $"Tool{_tool.Index}, 状态={CurrentPublishState}, {data.LastPreviewSummary}", watch.ElapsedMilliseconds);
            });
        }

        private void ApplyAutoReferenceFromPreview(PositionDetect.DATA data)
        {
            _lastReferenceScore = data.PreviewRefScore;
            if (_tool.TestMode == TestModes.模板定位)
            {
                _draftRefRow = data.PreviewRefRow;
                _draftRefCol = data.PreviewRefCol;
                _draftRefAngleDeg = data.PreviewRefAngleDeg;
                _draftReferenceValid = true;
                _referenceStatusLine =
                    $"基准状态：基准已自动设定（示教图参考位姿 Row={_draftRefRow:F1}, Col={_draftRefCol:F1}, Angle={_draftRefAngleDeg:F2}°，分值={_lastReferenceScore:F3}，待发布）";
            }
            else
            {
                // 模板匹配基准 InitX/InitY 对应匹配列/行坐标（与在线 DeltaX=col-InitX、DeltaY=row-InitY 口径一致）。
                _draftInitX = data.PreviewRefCol;
                _draftInitY = data.PreviewRefRow;
                _draftReferenceValid = true;
                _referenceStatusLine =
                    $"基准状态：基准已自动设定（X={_draftInitX:F2}, Y={_draftInitY:F2}，分值={_lastReferenceScore:F3}，待发布）";
            }
        }

        private void exportModel_Click(object sender, RoutedEventArgs e)
        {
            TryExecutePublish("保存并发布按钮");
        }

        /// <summary>
        /// 执行模板发布：不依赖先保存工程，不要求设置草稿与在线 ROI 一致；
        /// 模型（.shm）、模板特征与基准及匹配参数（XML、在线内存）以及变更的示教图成套提交，失败整套回退。
        /// </summary>
        internal bool TryExecutePublish(string trigger)
        {
            var data = vml.PositionDetectViewModel.DATA;
            if (_permissionLost || !vml.Main.DataModel.FaraVisionDataModel.Settingmodel.permission)
            {
                ShowModelPublishResult("编辑权限已结束，不能发布（未保存草稿按放弃处理）", MessageBoxIcon.Warning);
                return false;
            }

            if (data.IsDrawing || data.IsBusy)
            {
                ShowToast("当前正在绘制或计算中，请完成后再点发布", "提示", MessageBoxIcon.Warning);
                LogWindowInteraction("PUBLISH_IGNORED", "绘制或忙碌中忽略重复发布点击");
                return false;
            }

            if (data.PublishState == TemplatePublishState.已发布)
            {
                ShowToast("当前已是已发布状态，草稿与在线已发布版本一致，无需重复发布", "模型发布", MessageBoxIcon.Info);
                return false;
            }

            if (!data.CanSaveModel || !_draftReferenceValid)
            {
                string reason = data.PublishState == TemplatePublishState.待预览
                    ? "当前处于【待预览】：请先点【预览生成模型】，预览成功并自动设定基准后才能发布"
                    : "当前草稿缺少可发布的预览模型或有效基准，请先预览生成模型";
                ShowModelPublishResult(reason, MessageBoxIcon.Warning);
                return false;
            }

            if (!TrySyncPreviewMatchSettings(out string settingsError))
            {
                SetPublishState(TemplatePublishState.发布失败, "发布参数校验未通过，草稿已保留可修正后重试");
                _referenceStatusLine = BuildDraftReferenceStatusLine("草稿保留");
                UpdateModelStatusText();
                ShowModelPublishResult($"发布失败：{settingsError}；旧模型继续在线生效，草稿保留可重试", MessageBoxIcon.Error);
                return false;
            }

            if (data.modelID != null)
            {
                HObject domain = null;
                try
                {
                    if (!PositionDetect.ViewModel.PositionDetectViewModel.TryBuildDomainFromDefinitions(
                        vml.PositionDetectViewModel.ExportTemplateFeatureDefinitions(),
                        out domain, out string domainError))
                    {
                        SetPublishState(TemplatePublishState.发布失败, "模板有效域校验未通过，草稿保留可修改后重试");
                        _referenceStatusLine = BuildDraftReferenceStatusLine("草稿保留");
                        UpdateModelStatusText();
                        ShowModelPublishResult($"发布失败：{domainError}；旧模型继续在线生效，草稿保留可重试", MessageBoxIcon.Error);
                        return false;
                    }
                }
                finally
                {
                    domain?.Dispose();
                }
            }

            data.IsBusy = true;
            UpdateModelStatus("正在准备并校验模板模型与基准（XML/SHM/示教图成套提交），请稍候…");
            var watch = Stopwatch.StartNew();
            bool published = false;
            string finalMessage = string.Empty;
            MessageBoxIcon icon = MessageBoxIcon.Error;
            try
            {
                bool hasNewPreviewModel = data.modelID != null;
                published = TryPublishTransaction(out string publishError, out bool rollbackClean, out bool imagePublished);
                if (published)
                {
                    double publishedScore = _lastReferenceScore;
                    string scorePart = publishedScore > 0 ? $", 分值={publishedScore:F3}" : string.Empty;
                    CaptureOnlineBaseline();
                    RestoreDraftReferenceFromLive();
                    data.CanPublishReferenceOnly = false;
                    data.PublishState = TemplatePublishState.已发布;
                    data.ROImode = false;
                    _referenceStatusLine = _tool.TestMode == TestModes.模板定位
                        ? $"基准状态：已随模型发布生效（Row={_draftRefRow:F1}, Col={_draftRefCol:F1}, Angle={_draftRefAngleDeg:F2}°{scorePart}）"
                        : $"基准状态：已随模型发布生效（X={_draftInitX:F2}, Y={_draftInitY:F2}{scorePart}）";

                    try
                    {
                        (Owner as SettingForm)?.OnModelPublishedFromModelWindow(_liveTool, imagePublished);
                    }
                    catch (Exception syncEx)
                    {
                        vml.Main.WriteInteractionLog("PUBLISH", "SYNC_SETTING_DRAFT", "异常", syncEx.Message, null, syncEx);
                    }

                    string imagePart = imagePublished ? "，示教图已同步替换" : string.Empty;
                    finalMessage =
                        $"已发布，下一帧生效（Tool{_liveTool.Index} 模型与基准已成套生效{imagePart}；在线下一帧 AOI 使用新模型，窗口保持打开）。";
                    icon = MessageBoxIcon.Success;
                    vml.Main.writeLog($"[模板发布] Tool{_liveTool.Index} 已发布，下一帧生效（触发={trigger}）", false);
                }
                else
                {
                    data.CanPublishReferenceOnly = !hasNewPreviewModel;
                    _referenceStatusLine = BuildDraftReferenceStatusLine("发布失败，草稿保留");
                    SetPublishState(TemplatePublishState.发布失败, "发布失败，旧模型继续在线生效，草稿保留可重试");
                    finalMessage = rollbackClean
                        ? $"发布失败：{publishError}\n旧模型继续在线生效，未切换版本；草稿保留可重试（可直接再点【保存并发布】或修改后重试）。"
                        : $"发布失败：{publishError}\n部分文件回退未完全成功，已锁定新模型自动加载并阻止失败版上线！请暂停触发并联系工艺核对模型文件。";
                    icon = MessageBoxIcon.Error;
                }
            }
            catch (Exception ex)
            {
                SetPublishState(TemplatePublishState.发布失败, "发布过程异常，草稿已保留");
                _referenceStatusLine = BuildDraftReferenceStatusLine("发布异常，草稿保留");
                UpdateModelStatusText();
                finalMessage = $"模板发布异常：{ex.Message}；旧模型继续在线生效，草稿保留可重试";
                vml.Main.WriteInteractionLog("PUBLISH", "PUBLISH_END", "异常", $"Tool{_tool.Index}, 触发={trigger}", watch.ElapsedMilliseconds, ex);
            }
            finally
            {
                data.IsBusy = false;
                ShowModelPublishResult(finalMessage, icon);
                vml.Main.WriteInteractionLog("PUBLISH", "PUBLISH_END", published ? "已发布，下一帧生效" : "失败",
                    $"Tool{_tool.Index}, 触发={trigger}, {finalMessage}", watch.ElapsedMilliseconds);
            }

            return published;
        }

        private string BuildDraftReferenceStatusLine(string tag)
        {
            if (_tool.TestMode == TestModes.模板定位)
            {
                return $"基准状态：{_draftRefRow:F1}/{_draftRefCol:F1}/{_draftRefAngleDeg:F2}°（{tag}）";
            }
            return $"基准状态：X={_draftInitX:F2}, Y={_draftInitY:F2}（{tag}）";
        }

        private bool TryPublishTransaction(out string errorMessage, out bool rollbackClean, out bool imagePublished)
        {
            errorMessage = string.Empty;
            rollbackClean = true;
            imagePublished = false;

            var data = vml.PositionDetectViewModel.DATA;
            if (!TryGetSessionImageSize(out int imageWidth, out int imageHeight, out errorMessage))
            {
                return false;
            }

            List<TemplateFeatureDefinition> features = vml.PositionDetectViewModel.ExportTemplateFeatureDefinitions();
            bool hasNewModel = data.modelID != null;
            if (hasNewModel && features.Count == 0)
            {
                errorMessage = "当前会话没有可发布的模板特征";
                return false;
            }

            string officialModelPath = vml.Main.GetShapeModelPath(_liveTool);
            string projectDir = Path.Combine(
                vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Prjdir,
                vml.Main.DataModel.FaraVisionDataModel.Settingmodel.Name);
            string officialXmlPath = Path.Combine(projectDir, $"Tool{_liveTool.Index}.xml");
            string officialJpgPath = Path.Combine(projectDir, $"Tool{_liveTool.Index}.jpg");

            // 先在内存构建并校验候选 XML 字节（正式 XML 此时尚未触碰）。
            if (!vml.Main.TryBuildModelPublishXmlBytes(
                _liveTool,
                candidate => ApplyTemplateBundleToCandidate(candidate, features, imageWidth, imageHeight),
                out byte[] xmlBytes,
                out string xmlBuildError))
            {
                errorMessage = $"候选配方生成失败：{xmlBuildError}";
                return false;
            }

            var items = new List<AtomicFileSetItem>
            {
                new AtomicFileSetItem
                {
                    TargetPath = officialXmlPath,
                    SourceBytes = xmlBytes
                }
            };

            string tempShm = null;
            string tempJpg = null;
            string verifyError = string.Empty;
            try
            {
                if (hasNewModel)
                {
                    string tempDir = Path.Combine(Path.GetTempPath(), "BusbarCompressionSystem", "PublishCandidates");
                    Directory.CreateDirectory(tempDir);
                    tempShm = Path.Combine(tempDir, $"Tool{_liveTool.Index}-{Guid.NewGuid():N}.shm");
                    if (!vml.PositionDetectViewModel.WriteSessionModelFile(tempShm, out string modelWriteError))
                    {
                        errorMessage = $"模型文件暂存/校验失败：{modelWriteError}";
                        return false;
                    }
                    items.Add(new AtomicFileSetItem
                    {
                        SourceFilePath = tempShm,
                        TargetPath = officialModelPath
                    });

                    tempJpg = Path.Combine(tempDir, $"Tool{_liveTool.Index}-{Guid.NewGuid():N}.jpg");
                    HOperatorSet.WriteImage(data.image, "jpg", 0, tempJpg);
                    if (!File.Exists(tempJpg) || !FileBytesEqualToPath(tempJpg, officialJpgPath))
                    {
                        items.Add(new AtomicFileSetItem
                        {
                            SourceFilePath = tempJpg,
                            TargetPath = officialJpgPath
                        });
                        imagePublished = true;
                    }
                }

                if (_liveTool.ShapeMatch == null)
                {
                    _liveTool.ShapeMatch = new ShapeMatch();
                }

                bool committed = AtomicFileSet.TryCommit(
                    items,
                    () =>
                    {
                        if (hasNewModel && !_liveTool.ShapeMatch.PrepareModelFromDisk(officialModelPath, out string prepError))
                        {
                            verifyError = $"候选内存模型校验失败：{prepError}";
                            return false;
                        }
                        if (!vml.Main.BackupCurrentAoiProjectFilesAfterSave())
                        {
                            verifyError = "工程快照备份未确认";
                            return false;
                        }
                        return true;
                    },
                    message => vml.Main.writeLog(message, true),
                    out string commitError,
                    out bool allOriginalRestored);

                if (!committed)
                {
                    rollbackClean = allOriginalRestored;
                    imagePublished = false;
                    _liveTool.ShapeMatch.DiscardPendingModel();
                    if (!allOriginalRestored)
                    {
                        // 回退未完全确认：禁止按磁盘 mtime 自动加载可能残留的新版/失败版 .shm。
                        _liveTool.ShapeMatch.BlockAutoReloadFromDisk();
                        vml.Main.WriteInteractionLog("PUBLISH", "SHM_ROLLBACK", "失败并锁定自动加载", commitError);
                    }
                    else
                    {
                        // 磁盘已恢复旧 SHM，对齐时间戳避免执行前加载重复热读；在线内存句柄始终未动。
                        _liveTool.ShapeMatch.SyncLoadedWriteTimeToDisk();
                    }
                    errorMessage = string.IsNullOrWhiteSpace(verifyError)
                        ? commitError
                        : $"{verifyError}（{commitError}）";
                    return false;
                }

                // 文件与候选句柄均已确认：此时 UI 线程原子地更新在线工具的模板套装字段。
                CommitPublishedTemplateBundleToLive(features, imageWidth, imageHeight, imagePublished, officialJpgPath);
                data.modelfilename = officialModelPath;
                return true;
            }
            finally
            {
                TryDeleteQuietly(tempShm);
                TryDeleteQuietly(tempJpg);
            }
        }

        private void ApplyTemplateBundleToCandidate(
            ToolModel candidate, List<TemplateFeatureDefinition> features, int imageWidth, int imageHeight)
        {
            candidate.TemplateFeatures = CloneTemplateFeatures(features);
            candidate.TemplateFeatureImageWidth = imageWidth;
            candidate.TemplateFeatureImageHeight = imageHeight;
            candidate.PositionROI = CloneRoi(_tool.PositionROI);
            candidate.AllowAngleDelta = _tool.AllowAngleDelta;
            candidate.MinScore = _tool.MinScore;
            candidate.CandidateMinScore = _tool.CandidateMinScore;
            ApplyDraftReferenceTo(candidate);
        }

        private void ApplyDraftReferenceTo(ToolModel target)
        {
            if (target == null)
            {
                return;
            }
            if (_tool.TestMode == TestModes.模板定位)
            {
                target.ReferenceMatchRow = _draftRefRow;
                target.ReferenceMatchCol = _draftRefCol;
                target.ReferenceMatchAngleDeg = _draftRefAngleDeg;
                target.ReferencePoseConfigured = true;
            }
            else
            {
                target.InitX = _draftInitX;
                target.InitY = _draftInitY;
            }
        }

        private void CommitPublishedTemplateBundleToLive(
            List<TemplateFeatureDefinition> features, int imageWidth, int imageHeight, bool replaceImage, string officialJpgPath)
        {
            _liveTool.TemplateFeatures = CloneTemplateFeatures(features);
            _liveTool.TemplateFeatureImageWidth = imageWidth;
            _liveTool.TemplateFeatureImageHeight = imageHeight;
            _liveTool.PositionROI = CloneRoi(_tool.PositionROI);
            _liveTool.AllowAngleDelta = _tool.AllowAngleDelta;
            _liveTool.MinScore = _tool.MinScore;
            _liveTool.CandidateMinScore = _tool.CandidateMinScore;
            ApplyDraftReferenceTo(_liveTool);

            if (replaceImage && MainViewModel.IsValidHalconImage(vml.PositionDetectViewModel.DATA.image))
            {
                HOperatorSet.CopyImage(vml.PositionDetectViewModel.DATA.image, out HObject newLiveImage);
                HObject oldImage = _liveTool.Image;
                _liveTool.Image = newLiveImage;
                oldImage?.Dispose();

                BitmapSource thumbnail = vml.Main.CreateFrozenBitmapSourceFromImage(newLiveImage, true);
                if (thumbnail != null)
                {
                    _liveTool.BitmapSource = thumbnail;
                    _liveTool.CurrentBitmapSource = thumbnail;
                }
                _liveTool.CurrentBitmapFileName = officialJpgPath;
            }

            // 同步 _tool 内持久化模板字段，保持本窗口私有快照与在线一致（引用仍各自独立）。
            _tool.TemplateFeatures = CloneTemplateFeatures(features);
            _tool.TemplateFeatureImageWidth = imageWidth;
            _tool.TemplateFeatureImageHeight = imageHeight;
        }

        private static ROI CloneRoi(ROI roi)
        {
            if (roi == null)
            {
                return null;
            }
            return new ROI
            {
                Type = roi.Type,
                Row1 = roi.Row1,
                Row2 = roi.Row2,
                Col1 = roi.Col1,
                Col2 = roi.Col2,
                CircleCenterRow = roi.CircleCenterRow,
                CircleCenterCol = roi.CircleCenterCol,
                CircleRadius = roi.CircleRadius
            };
        }

        private static bool FileBytesEqualToPath(string firstPath, string secondPath)
        {
            if (!File.Exists(secondPath))
            {
                return false;
            }
            try
            {
                var a = new FileInfo(firstPath);
                var b = new FileInfo(secondPath);
                if (a.Length != b.Length)
                {
                    return false;
                }
                byte[] ba = File.ReadAllBytes(firstPath);
                byte[] bb = File.ReadAllBytes(secondPath);
                for (int i = 0; i < ba.Length; i++)
                {
                    if (ba[i] != bb[i])
                    {
                        return false;
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 临时文件清理失败不影响结果
            }
        }

        private bool EnsurePositionRoiReady()
        {
            var roi = _tool.PositionROI;
            bool roiOk = roi != null && roi.IsValidRectangle();
            if (roiOk && TryGetSessionImageSize(out int w, out int h, out _))
            {
                roiOk = roi.Row1 >= 0 && roi.Col1 >= 0 && roi.Row2 < h && roi.Col2 < w
                    && Math.Abs(roi.Row2 - roi.Row1) >= 5 && Math.Abs(roi.Col2 - roi.Col1) >= 5;
            }

            if (!roiOk)
            {
                string message = "模板匹配ROI未设置或超出当前示教图范围，请先返回工具设置框选模板匹配 ROI。";
                UpdateModelStatus(message);
                ShowToast(message, "提示", MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 高级次级按钮“重新校准基准”：先弹确认讲清后果，确认后用当前示教标准图重新定零点。
        /// 只写本窗口草稿基准并进入待发布，不写在线、不写 XML、不改 SettingForm 草稿，发布后才生效。
        /// </summary>
        private void recalibrateBase_Click(object sender, RoutedEventArgs e)
        {
            var data = vml.PositionDetectViewModel.DATA;
            if (data.IsDrawing || data.IsBusy || _permissionLost || _sessionDisposed)
            {
                return;
            }
            if (!vml.Main.DataModel.FaraVisionDataModel.Settingmodel.permission)
            {
                ShowToast("编辑权限已结束，不能校准基准", "权限已回收", MessageBoxIcon.Warning);
                return;
            }

            MessageBoxResult confirm = AskUser(
                "【高级操作】重新校准基准将用当前示教标准图重新匹配并重新定义零点基准。\n\n" +
                "后果说明：\n" +
                "1. 新基准确认后只进入“待发布”草稿，不会立即改动在线产线；\n" +
                "2. 点“保存并发布”后下一帧生效：新零点替代旧零点，匹配偏差与下游 ROI 跟随框会随新零点整体偏移。\n\n" +
                "确认继续校准基准吗？",
                "确认重新校准基准", MessageBoxButton.YesNo, MessageBoxIcon.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                LogWindowInteraction("BASE_CALIBRATE_CANCEL", "操作员取消重新校准基准");
                UpdateModelStatus("已取消重新校准基准，当前草稿基准与状态不变");
                return;
            }

            if (!TryRecalibrateBasePointDraft(out string message))
            {
                ShowModelPublishResult(message, MessageBoxIcon.Warning);
                return;
            }

            ShowToast(message, "重新校准基准", MessageBoxIcon.Success);
        }

        internal bool TryRecalibrateBasePointDraft(out string resultMessage)
        {
            resultMessage = string.Empty;
            var data = vml.PositionDetectViewModel.DATA;
            if (data.PublishState == TemplatePublishState.待预览)
            {
                resultMessage = "当前特征/示教图处于【待预览】，旧模型与新特征不匹配；请先点【预览生成模型】（预览成功会自动设定基准）。";
                return false;
            }
            if (!EnsurePositionRoiReady())
            {
                resultMessage = "请先在工具设置中框选有效的模板匹配 ROI";
                return false;
            }
            if (!_tool.TryValidateShapeMatchParameters(out string parameterError))
            {
                resultMessage = $"模板匹配参数无效：{parameterError}";
                return false;
            }

            ShapeMatch candidateSm = null;
            string tempShm = null;
            try
            {
                candidateSm = new ShapeMatch();
                string modelSourcePath;
                if (data.modelID != null)
                {
                    // 会话已有预览模型：用同一模型校准基准，保证模型与基准配套。
                    string tempDir = Path.Combine(Path.GetTempPath(), "BusbarCompressionSystem", "BaseCalibrate");
                    Directory.CreateDirectory(tempDir);
                    tempShm = Path.Combine(tempDir, $"base-{Guid.NewGuid():N}.shm");
                    if (!vml.PositionDetectViewModel.WriteSessionModelFile(tempShm, out string writeErr))
                    {
                        resultMessage = $"会话模型临时导出失败：{writeErr}";
                        return false;
                    }
                    modelSourcePath = tempShm;
                }
                else
                {
                    modelSourcePath = vml.Main.GetShapeModelPath(_liveTool);
                    if (!File.Exists(modelSourcePath))
                    {
                        resultMessage = "当前工具没有已发布模型文件，且本会话未预览新模型；请先预览生成模型";
                        return false;
                    }
                }

                if (!candidateSm.init(modelSourcePath))
                {
                    resultMessage = "校准基准用模型句柄加载失败";
                    return false;
                }

                ShapeMatch.GetFindShapeModelAngles(_tool.AllowAngleDelta, out double angleStartDeg, out double angleExtentDeg);
                var roi = _tool.PositionROI;
                var match = candidateSm.Match(
                    data.image, 1,
                    roi.Row1, roi.Col1, roi.Row2, roi.Col2,
                    angleStartDeg, angleExtentDeg,
                    false, _tool.CandidateMinScore);

                if (!match.IsSuccess || match.points == null || match.points.Count == 0)
                {
                    resultMessage = $"基准校准匹配失败：{match.ErrorInfo ?? "未找到候选"}";
                    return false;
                }

                var first = match.points[0];
                if (first.score < _tool.MinScore)
                {
                    resultMessage = $"基准校准分值低于合格下限（{first.score:F3} < {_tool.MinScore:F3}），未修改草稿基准";
                    return false;
                }

                _lastReferenceScore = first.score;
                if (_tool.TestMode == TestModes.模板定位)
                {
                    _draftRefRow = first.row;
                    _draftRefCol = first.column;
                    _draftRefAngleDeg = first.angle * 180.0 / Math.PI;
                    _draftReferenceValid = true;
                    _tool.ReferenceMatchRow = _draftRefRow;
                    _tool.ReferenceMatchCol = _draftRefCol;
                    _tool.ReferenceMatchAngleDeg = _draftRefAngleDeg;
                    _tool.ReferencePoseConfigured = true;
                    _referenceStatusLine =
                        $"基准状态：已重新校准待发布（Row={_draftRefRow:F1}, Col={_draftRefCol:F1}, Angle={_draftRefAngleDeg:F2}°，分值={first.score:F3}）";
                }
                else
                {
                    _draftInitX = first.column;
                    _draftInitY = first.row;
                    _draftReferenceValid = true;
                    _tool.InitX = _draftInitX;
                    _tool.InitY = _draftInitY;
                    _referenceStatusLine =
                        $"基准状态：已重新校准待发布（X={_draftInitX:F2}, Y={_draftInitY:F2}，分值={first.score:F3}）";
                }

                // 未预览新模型时属于“只校准基准”高级路径，允许不生成新 SHM 仅发布参考位姿。
                data.CanPublishReferenceOnly = data.modelID == null;
                SetPublishState(TemplatePublishState.待发布,
                    $"基准已重新校准（用当前示教标准图，分值={first.score:F3}，耗时={match.ElapsedMs}ms）；点【保存并发布】后下一帧生效，在线仍用旧基准");
                LogWindowInteraction("BASE_CALIBRATE", $"确认校准基准成功，进入待发布，分值={first.score:F3}");
                resultMessage = $"重新校准基准成功（分值={first.score:F3}）：已进入【待发布】，在线继续使用旧基准，点击【保存并发布】后下一帧生效。";
                return true;
            }
            catch (Exception ex)
            {
                resultMessage = $"基准校准异常：{ex.Message}";
                return false;
            }
            finally
            {
                candidateSm?.ReleaseModel();
                TryDeleteQuietly(tempShm);
            }
        }

        private void revertModelDraft_Click(object sender, RoutedEventArgs e)
        {
            var data = vml.PositionDetectViewModel.DATA;
            if (data.PublishState == TemplatePublishState.已发布 && !data.IsDrawing)
            {
                ShowToast("当前已是已发布状态，草稿与在线版本一致", "提示", MessageBoxIcon.Info);
                return;
            }

            MessageBoxResult confirm = AskUser(
                "确定放弃本窗口未发布的特征与基准修改吗？\n放弃后草稿恢复为在线当前已发布版本（回到“已发布”），在线模型与工程文件不变。",
                "放弃未发布修改", MessageBoxButton.YesNo, MessageBoxIcon.Question);
            if (confirm == MessageBoxResult.Yes)
            {
                RevertDraftToPublished("操作员点击放弃未发布修改");
            }
        }

        /// <summary>
        /// 把在线已发布版本复印回本窗口草稿，回到“已发布”状态；在线模型、XML、SHM 均不被本操作改动。
        /// </summary>
        internal bool RevertDraftToPublished(string reason)
        {
            return RevertDraftToPublished(reason, true);
        }

        private bool RevertDraftToPublished(string reason, bool showContours)
        {
            var data = vml.PositionDetectViewModel.DATA;
            _restoringSession = true;
            try
            {
                // 会话示教图恢复为在线当前正式示教图，保证特征坐标基准一致。
                if (MainViewModel.IsValidHalconImage(_liveTool.Image))
                {
                    HObject restored = null;
                    HOperatorSet.CopyImage(_liveTool.Image, out restored);
                    data.image?.Dispose();
                    data.image = restored;
                }

                data.modelID = null;
                data.CanPublishReferenceOnly = false;
                int restoredCount = vml.PositionDetectViewModel.RestoreTemplateFeatures(
                    CloneTemplateFeatures(_publishedTemplateFeatures), out string warning);
                _restoredFeatureCount = restoredCount;
                _sizeMismatchNeedsReteach = false;
                _sessionRestoreMessage = warning;
            }
            finally
            {
                _restoringSession = false;
            }

            // 同步通知外层工具设置草稿：若其内换过未保存示教图，一并恢复为在线示教图与 ROI，避免下次重开又回到待预览。
            try
            {
                (Owner as SettingForm)?.OnModelDraftRevertedToOnline();
            }
            catch (Exception ex)
            {
                vml.Main.WriteInteractionLog("MODEL_DRAFT", "REVERT_SETTING_SYNC", "异常", ex.Message, null, ex);
            }

            RestoreDraftReferenceFromLive();
            _draftReferenceValid = true;
            _referenceStatusLine = BuildOnlineReferenceStatusLine("在线基准（放弃后恢复）");
            SetPublishState(TemplatePublishState.已发布,
                string.IsNullOrWhiteSpace(_sessionRestoreMessage)
                    ? "已放弃未发布修改，草稿已恢复为在线当前已发布版本（已发布）"
                    : $"已恢复为在线已发布版本；{_sessionRestoreMessage}");

            if (showContours && File.Exists(data.modelfilename))
            {
                vml.PositionDetectViewModel.DisplayPublishedModelContours(data.modelfilename, out _);
            }
            else if (showContours)
            {
                vml.PositionDetectViewModel.RefreshRegionDisplay(true);
            }

            LogWindowInteraction("DRAFT_REVERT", $"放弃未发布草稿回到已发布；原因={reason}");
            return true;
        }

        /// <summary>
        /// “加载已发布模型”：把在线当前已发布版本（特征、基准、示教图）复印回草稿并回到已发布，同时显示已发布模型轮廓。
        /// </summary>
        private void loadshmfromfile_Click(object sender, RoutedEventArgs e)
        {
            var data = vml.PositionDetectViewModel.DATA;
            if (data.IsDrawing || data.IsBusy || _permissionLost)
            {
                return;
            }

            if (data.PublishState != TemplatePublishState.已发布)
            {
                MessageBoxResult confirm = AskUser(
                    "当前窗口有未发布修改。加载已发布模型会用在线已发布版本（特征、基准、示教图）覆盖本窗口草稿并回到【已发布】。\n确认加载吗？",
                    "加载已发布模型", MessageBoxButton.YesNo, MessageBoxIcon.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            string shmPath = vml.Main.GetShapeModelPath(_liveTool);
            RevertDraftToPublished("点击加载已发布模型", false);
            string contourSummary = string.Empty;
            bool found = false;
            if (File.Exists(shmPath))
            {
                found = vml.PositionDetectViewModel.DisplayPublishedModelContours(shmPath, out contourSummary);
            }
            if (!found)
            {
                contourSummary = File.Exists(shmPath)
                    ? "已加载在线已发布配方（轮廓预览未匹配到候选）"
                    : "当前工具尚无 .shm 文件，已复印在线特征与基准草稿";
            }
            else
            {
                contourSummary = "已加载已发布模型（在线版本已复印回草稿）；" + contourSummary;
            }
            UpdateModelStatus(contourSummary);
            vml.Main.WriteInteractionLog("PREVIEW", "LOAD_PUBLISHED", found ? "完成" : "无轮廓",
                $"Tool{_tool.Index}, {contourSummary}");
        }

        // 旧版 XAML 生成的 .g.cs 兼容入口（新 XAML 已移除这两个主按钮，统一走“重新校准基准”流程）。
        private void getinitpositionbymodelimage_Click(object sender, RoutedEventArgs e)
        {
            recalibrateBase_Click(sender, e);
        }

        private void getinitpositonfromimagefile_Click(object sender, RoutedEventArgs e)
        {
            recalibrateBase_Click(sender, e);
        }
    }
}
