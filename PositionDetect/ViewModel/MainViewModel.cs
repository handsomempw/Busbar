using GalaSoft.MvvmLight;
using HalconDotNet;
using Panuon.WPF.UI;
using System.Windows.Media;
using System.Windows;
using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace PositionDetect.ViewModel
{
    /// <summary>
    /// 模板特征圈选、预览生成与模型导出 ViewModel。
    /// 负责模型设置窗口内的包含区/排除矩形示教；在线 FindShapeModel 仍由主工程 ShapeMatch 加载已保存的 .shm。
    /// 绘制交互基于 HWindowControlWPF 非阻塞鼠标事件状态机，不使用 HALCON 模态 DrawRectangle1/DrawCircle。
    /// </summary>
    public class PositionDetectViewModel : ViewModelBase
    {
        public DATA DATA { get; set; } = new DATA();

        /// <summary>会话版本号：关闭、切配方或异步预览返回时用于丢弃过期结果。</summary>
        private int _sessionVersion;

        /// <summary>当前正在拖动的轻量草稿轮廓，由本会话独占并在完成/取消/关闭时释放。</summary>
        private HObject _draftPreview;

        /// <summary>会话内撤销栈：头部为最新快照、尾部淘汰最老快照，只保存纯几何定义。</summary>
        private readonly LinkedList<List<TemplateFeatureDefinition>> _undoStack = new LinkedList<List<TemplateFeatureDefinition>>();
        private const int UndoLimit = 20;

        /// <summary>底图是否已经显示；避免每次选中/增删都整图重绘和重置视图。</summary>
        private bool _baseImageDisplayed;

        private void LogSession(string category, string action, string stage, string details,
            long? elapsedMs = null, Exception ex = null)
        {
            SessionDiagnostics.Log(category, action, stage, details, elapsedMs, ex);
        }

        /// <summary>
        /// <summary>
        /// 计算保持原图宽高比的 letterbox 显示区域（part）：
        /// 视口与图片比例不一致时扩展 part 较短的维度并居中，使横向与纵向像素缩放比相等（不拉伸、不压缩），超出原图部分留作背景边距。
        /// </summary>
        public static void ComputeAspectFitPart(
            int imageWidth, int imageHeight, int viewWidth, int viewHeight,
            out double partTop, out double partLeft, out double partBottom, out double partRight)
        {
            if (imageWidth <= 0 || imageHeight <= 0 || viewWidth <= 0 || viewHeight <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(viewWidth), "图像或视口尺寸必须大于 0 才能计算等比显示区域");
            }

            double viewAspect = (double)viewWidth / viewHeight;
            double imageAspect = (double)imageWidth / imageHeight;
            double partWidth, partHeight;
            if (imageAspect >= viewAspect)
            {
                partWidth = imageWidth;
                partHeight = imageWidth / viewAspect;
            }
            else
            {
                partHeight = imageHeight;
                partWidth = imageHeight * viewAspect;
            }

            partLeft = (imageWidth - partWidth) / 2.0;
            partTop = (imageHeight - partHeight) / 2.0;
            partRight = partLeft + partWidth - 1;
            partBottom = partTop + partHeight - 1;
        }

        /// <summary>
        /// 按当前 HALCON 窗口实际像素尺寸设置等比 letterbox part。
        /// HWindowControlWPF 鼠标事件底层经 HALCON ConvertCoordinatesWindowToImage 换算，天然与该 part 对齐。
        /// </summary>
        public static bool SetAspectFitPart(HWindow window, HObject image)
        {
            if (window == null || image == null)
            {
                return false;
            }

            HTuple hvWidth = null, hvHeight = null;
            try
            {
                HOperatorSet.GetImageSize(image, out hvWidth, out hvHeight);
                int imageWidth = hvWidth.I, imageHeight = hvHeight.I;
                window.GetWindowExtents(out int extRow, out int extCol, out int viewWidth, out int viewHeight);
                if (viewWidth <= 0 || viewHeight <= 0 || imageWidth <= 0 || imageHeight <= 0)
                {
                    return false;
                }

                ComputeAspectFitPart(imageWidth, imageHeight, viewWidth, viewHeight,
                    out double partTop, out double partLeft, out double partBottom, out double partRight);
                window.SetPart(partTop, partLeft, partBottom, partRight);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                hvWidth?.Dispose();
                hvHeight?.Dispose();
            }
        }

        /// <summary>
        /// 显示当前示教图并按原图宽高比设置等比 part，作为区域编辑、列表选中和已发布模型轮廓的共同底图。
        /// 仅在打开会话、恢复配方或显式刷新时整图重绘；普通绘制和选中只叠加轮廓。
        /// </summary>
        public void showtest()
        {
            try
            {
                if (DATA.image == null || DATA.HWindow?.HalconWindow == null)
                {
                    return;
                }

                DATA.HWindow.HalconWindow.ClearWindow();
                if (!SetAspectFitPart(DATA.HWindow.HalconWindow, DATA.image))
                {
                    HTuple hv_width = null, hv_height = null;
                    try
                    {
                        HOperatorSet.GetImageSize(DATA.image, out hv_width, out hv_height);
                        DATA.HWindow.HalconWindow.SetPart(0, 0, hv_height.I - 1, hv_width.I - 1);
                    }
                    finally
                    {
                        hv_width?.Dispose();
                        hv_height?.Dispose();
                    }
                }
                DATA.HWindow.HalconWindow.DispObj(DATA.image);
                _baseImageDisplayed = true;
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "SHOW_BASE_IMAGE", "异常", "示教底图显示失败", null, ex);
            }
        }

        /// <summary>
        /// 刷新会话叠加层：仅在底图未显示或被强制要求时整图重绘；
        /// 其余情况只按项描出已提交区域轮廓与当前草稿，不做全量 Union2。
        /// </summary>
        /// <summary>
        /// 在特征增删、撤销、选择和草稿预览后刷新示教窗口。
        /// 仅显式重载底图时重设图像坐标范围，避免拖动过程中画布比例跳变。
        /// </summary>
        /// <param name="forceImage">true 时清屏、按原图 px 重新显示底图；false 时仅刷新当前叠加区域。</param>
        public void RefreshRegionDisplay(bool forceImage = false)
        {
            if (DATA.HWindow?.HalconWindow == null)
            {
                return;
            }

            if (forceImage || !_baseImageDisplayed)
            {
                showtest();
            }

            showregion();
        }

        /// <summary>
        /// 从 Tool XML 中的几何配方重建本次模型设置会话。
        /// 每个定义生成独立 HALCON Region；无效项跳过并返回诊断，已发布 .shm 和 ToolModel 原始集合保持当前状态。
        /// </summary>
        /// <param name="definitions">当前 Tool 保存的模板特征定义；允许为空，旧工程按空配方进入。</param>
        /// <param name="warningMessage">存在无效定义时返回跳过数量和首个原因，供模型状态栏提示。</param>
        /// <returns>完成恢复的包含区与排除区总数。</returns>
        public int RestoreTemplateFeatures(IEnumerable<TemplateFeatureDefinition> definitions, out string warningMessage)
        {
            warningMessage = string.Empty;
            int skippedCount = 0;
            string firstError = null;

            DATA.SuppressTemplateRecipeChangeTracking = true;
            CancelCurrentDraw("恢复配方");
            ClearUndoStack();
            _sessionVersion++;
            _baseImageDisplayed = false;
            try
            {
                ClearTemplateFeatureRegions();
                foreach (TemplateFeatureDefinition definition in definitions ?? Enumerable.Empty<TemplateFeatureDefinition>())
                {
                    if (TryCreateTemplateFeatureItem(definition, out TemplateFeatureItem item, out string errorMessage))
                    {
                        DATA.Objects.Add(item);
                    }
                    else
                    {
                        skippedCount++;
                        if (string.IsNullOrWhiteSpace(firstError))
                        {
                            firstError = errorMessage;
                        }
                    }
                }

                if (skippedCount > 0)
                {
                    warningMessage = $"有 {skippedCount} 个示教区域未恢复：{firstError}";
                }

                return DATA.Objects.Count;
            }
            finally
            {
                DATA.SuppressTemplateRecipeChangeTracking = false;
                DATA.IsTemplateRecipeDirty = false;
                DATA.ROImode = false;
            }
        }

        /// <summary>
        /// 导出当前会话中的模板特征几何配方，供模型发布前写入对应 Tool XML。
        /// 返回深拷贝，后续窗口增删区域不会直接修改工具已发布配方。
        /// </summary>
        /// <returns>按界面列表顺序排列的独立几何定义集合。</returns>
        public List<TemplateFeatureDefinition> ExportTemplateFeatureDefinitions()
        {
            return DATA.Objects
                .Where(item => item?.Definition != null && item.Region != null)
                .Select(item => item.Definition.Clone())
                .ToList();
        }

        /// <summary>
        /// 清空当前会话的包含区与排除区，进入重新示教状态。
        /// 正式 .shm 和 ToolModel 已发布配方继续生效，直到操作员完成预览并再次发布模型。
        /// </summary>
        public void StartNewTemplateTeaching()
        {
            CancelCurrentDraw("重新示教");
            PushUndo(ExportTemplateFeatureDefinitions());
            ClearTemplateFeatureRegions();
            DATA.IsTemplateRecipeDirty = true;
            DATA.ROImode = true;
            _sessionVersion++;
                RefreshRegionDisplay();
            LogSession("DRAW", "RESET_ALL", "完成", "清空全部特征并进入重新示教");
        }

        /// <summary>
        /// 结束模型设置会话并释放临时区域、图像和模型句柄。
        /// Tool XML 中的几何配方、工程 .shm 和在线 ShapeMatch 句柄由主工程继续持有。
        /// </summary>
        public void DisposeTemplateFeatureSession()
        {
            CancelCurrentDraw("关闭会话");
            DATA.IsBusy = true;
            _sessionVersion++;
            ClearUndoStack();
            int remainingRegions = DATA.Objects.Count;
            DATA.SuppressTemplateRecipeChangeTracking = true;
            try
            {
                DATA.ROImode = false;
                DATA.modelID = null;
                ClearTemplateFeatureRegions();
                DATA.image?.Dispose();
                DATA.image = null;
                DATA.HWindow = null;
                _baseImageDisplayed = false;
                LogSession("SESSION", "DISPOSE", "完成", $"释放特征数={remainingRegions}, 会话版本={_sessionVersion}");
            }
            finally
            {
                DATA.SuppressTemplateRecipeChangeTracking = false;
                DATA.IsTemplateRecipeDirty = false;
                DATA.IsBusy = false;
            }
        }

        /// <summary>
        /// 释放当前列表中的 HALCON Region 并清空选择状态。
        /// 调用方通过 SuppressTemplateRecipeChangeTracking 区分会话恢复/释放与操作员重新示教。
        /// </summary>
        private void ClearTemplateFeatureRegions()
        {
            foreach (TemplateFeatureItem item in DATA.Objects.ToList())
            {
                try
                {
                    item?.Region?.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"模板示教区域释放失败：{ex.Message}");
                }
            }

            DATA.Objects.Clear();
            DATA.selectedindex = -1;
        }

        /// <summary>
        /// 将一个持久化几何定义转换为可显示、可参与建模的 HALCON Region。
        /// 矩形和圆形坐标均按原图 px 校验，异常定义留在 Tool XML 中供诊断，本次会话跳过该项。
        /// </summary>
        /// <param name="definition">来自当前 Tool XML 的特征定义。</param>
        /// <param name="item">转换成功后的会话区域项，Region 生命周期归模型窗口所有。</param>
        /// <param name="errorMessage">几何参数无效或 HALCON 创建失败时的可读原因。</param>
        /// <returns>true 表示区域可用于显示和建模；false 表示本次会话跳过该定义。</returns>
        private static bool TryCreateTemplateFeatureItem(
            TemplateFeatureDefinition definition,
            out TemplateFeatureItem item,
            out string errorMessage)
        {
            item = null;
            errorMessage = string.Empty;
            if (definition == null)
            {
                errorMessage = "特征定义为空";
                return false;
            }

            HObject region = null;
            try
            {
                TemplateFeatureDefinition clonedDefinition = definition.Clone();
                if (clonedDefinition.ShapeType == TemplateFeatureShapeType.Rectangle)
                {
                    if (!AreFinite(clonedDefinition.Row1, clonedDefinition.Col1, clonedDefinition.Row2, clonedDefinition.Col2)
                        || clonedDefinition.Row1 == clonedDefinition.Row2
                        || clonedDefinition.Col1 == clonedDefinition.Col2)
                    {
                        errorMessage = "矩形坐标无效";
                        return false;
                    }

                    HOperatorSet.GenRectangle1(
                        out region,
                        clonedDefinition.Row1,
                        clonedDefinition.Col1,
                        clonedDefinition.Row2,
                        clonedDefinition.Col2);
                }
                else if (clonedDefinition.ShapeType == TemplateFeatureShapeType.Circle)
                {
                    if (!AreFinite(clonedDefinition.CenterRow, clonedDefinition.CenterCol, clonedDefinition.Radius)
                        || clonedDefinition.Radius <= 0)
                    {
                        errorMessage = "圆形坐标或半径无效";
                        return false;
                    }

                    HOperatorSet.GenCircle(
                        out region,
                        clonedDefinition.CenterRow,
                        clonedDefinition.CenterCol,
                        clonedDefinition.Radius);
                }
                else
                {
                    errorMessage = $"区域类型 {clonedDefinition.ShapeType} 暂无恢复入口";
                    return false;
                }

                item = new TemplateFeatureItem
                {
                    Definition = clonedDefinition,
                    Region = region
                };
                region = null;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                region?.Dispose();
            }
        }

        /// <summary>
        /// 校验模板几何坐标是否为 HALCON 可接受的有限数值。
        /// </summary>
        /// <param name="values">待校验的原图坐标或半径，单位 px。</param>
        /// <returns>全部数值均为有限数时返回 true。</returns>
        private static bool AreFinite(params double[] values)
        {
            return values != null && values.All(value => !double.IsNaN(value) && !double.IsInfinity(value));
        }

        /// <summary>
        /// 按项描出包含区（绿）、排除区（品红）、选中项（红）与当前草稿轮廓。
        /// 不再对全部区域执行 Union2 与半透明填充，避免区域数量增加时线性变慢和遮挡底图。
        /// </summary>
        public void showregion()
        {
            try
            {
                if (DATA.HWindow?.HalconWindow == null)
                {
                    return;
                }

                HWindow window = DATA.HWindow.HalconWindow;
                HTuple currentPartRow1 = null;
                HTuple currentPartCol1 = null;
                HTuple currentPartRow2 = null;
                HTuple currentPartCol2 = null;
                bool initialPart;
                try
                {
                    HOperatorSet.GetPart(window, out currentPartRow1, out currentPartCol1,
                        out currentPartRow2, out currentPartCol2);
                    initialPart = currentPartRow1.D == 0 && currentPartCol1.D == 0
                        && currentPartRow2.D <= 1 && currentPartCol2.D <= 1;
                }
                finally
                {
                    currentPartRow1?.Dispose();
                    currentPartCol1?.Dispose();
                    currentPartRow2?.Dispose();
                    currentPartCol2?.Dispose();
                }
                window.ClearWindow();
                if (DATA.image != null)
                {
                    HTuple width = null;
                    HTuple height = null;
                    try
                    {
                        HOperatorSet.GetImageSize(DATA.image, out width, out height);
                        if (initialPart && !SetAspectFitPart(window, DATA.image))
                        {
                            window.SetPart(0, 0, height.I - 1, width.I - 1);
                        }
                        window.DispObj(DATA.image);
                    }
                    finally
                    {
                        width?.Dispose();
                        height?.Dispose();
                    }
                }
                window.SetDraw("margin");
                window.SetLineWidth(2);

                for (int index = 0; index < DATA.Objects.Count; index++)
                {
                    var item = DATA.Objects[index];
                    if (item?.Region == null)
                    {
                        continue;
                    }

                    window.SetColor(index == DATA.selectedindex ? "red" : (item.IsExclude ? "magenta" : "green"));
                    window.DispObj(item.Region);
                }

                if (_draftPreview != null)
                {
                    window.SetColor("orange");
                    window.SetLineWidth(2);
                    window.DispObj(_draftPreview);
                }
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "SHOW_REGION", "异常", $"特征数={DATA.Objects.Count}", null, ex);
            }
        }

        /// <summary>
        /// 在示教图上显示已保存模板模型的实际匹配轮廓，并叠加当前可编辑区域。
        /// 该入口使用模型设置预览参数搜索一次，只提供进入窗口后的可视确认；在线模型句柄、基准点和生产判定保持由主工程管理。
        /// </summary>
        /// <param name="modelFilename">当前 Tool 的正式 .shm 完整路径。</param>
        /// <param name="summary">轮廓显示结果、分值或失败原因，供模型状态栏展示。</param>
        /// <returns>true 表示已发布模型在示教图中找到候选并绘制红色轮廓。</returns>
        public bool DisplayPublishedModelContours(string modelFilename, out string summary)
        {
            summary = string.Empty;
            RefreshRegionDisplay(true);

            if (string.IsNullOrWhiteSpace(modelFilename) || !File.Exists(modelFilename))
            {
                summary = "当前工具尚未发布模型文件";
                return false;
            }

            HTuple modelId = null;
            HTuple rows = null;
            HTuple columns = null;
            HTuple angles = null;
            HTuple scores = null;
            HTuple homMat2D = null;
            HObject modelContours = null;
            HObject transformedContours = null;
            try
            {
                HOperatorSet.ReadShapeModel(modelFilename, out modelId);
                ShapeMatch.GetFindShapeModelAngles(
                    DATA.PreviewAllowAngleDelta,
                    out double angleStartDeg,
                    out double angleExtentDeg);

                if (!ShapeMatch.TryFindShapeModelInRoi(
                    DATA.image,
                    modelId,
                    1,
                    DATA.PreviewRoiRow1,
                    DATA.PreviewRoiCol1,
                    DATA.PreviewRoiRow2,
                    DATA.PreviewRoiCol2,
                    angleStartDeg,
                    angleExtentDeg,
                    DATA.PreviewCandidateMinScore,
                    out rows,
                    out columns,
                    out angles,
                    out scores,
                    out string searchError))
                {
                    summary = $"已发布模型轮廓显示失败：{searchError}";
                    return false;
                }

                if (rows == null || rows.Length == 0)
                {
                    summary = "已发布模型在当前示教图和 PositionROI 内未找到候选";
                    return false;
                }

                HOperatorSet.GetShapeModelContours(out modelContours, modelId, 1);
                HOperatorSet.VectorAngleToRigid(0, 0, 0, rows[0], columns[0], angles[0], out homMat2D);
                HOperatorSet.AffineTransContourXld(modelContours, out transformedContours, homMat2D);
                DATA.HWindow.HalconWindow.SetDraw("margin");
                DATA.HWindow.HalconWindow.SetLineWidth(2);
                DATA.HWindow.HalconWindow.SetColor("red");
                DATA.HWindow.HalconWindow.DispObj(transformedContours);

                double score = scores[0].D;
                summary = score >= DATA.PreviewMinScore
                    ? $"已显示发布模型轮廓，分值={score:F3}"
                    : $"已显示发布模型轮廓，分值={score:F3}，低于合格下限 {DATA.PreviewMinScore:F3}";
                return true;
            }
            catch (Exception ex)
            {
                summary = $"已发布模型轮廓显示异常：{ex.Message}";
                return false;
            }
            finally
            {
                rows?.Dispose();
                columns?.Dispose();
                angles?.Dispose();
                scores?.Dispose();
                homMat2D?.Dispose();
                modelContours?.Dispose();
                transformedContours?.Dispose();
                ClearLocalShapeModel(ref modelId);
            }
        }

        /// <summary>兼容旧调用名：进入非阻塞包含矩形绘制状态。</summary>
        public void drawrectangle() { BeginFeatureDraw(FeatureDrawMode.IncludeRect); }

        /// <summary>兼容旧调用名：进入非阻塞包含圆形绘制状态。</summary>
        public void drawcircle() { BeginFeatureDraw(FeatureDrawMode.IncludeCircle); }

        /// <summary>兼容旧调用名：进入非阻塞排除矩形绘制状态。</summary>
        public void drawExcludeRectangle() { BeginFeatureDraw(FeatureDrawMode.ExcludeRect); }

        /// <summary>
        /// 进入单一绘制状态：连点只认第一次，按钮高亮由 ActiveDrawMode 统一驱动。
        /// 不再调用 HALCON 模态 DrawRectangle1/DrawCircle，UI 线程不会被原生消息循环阻塞。
        /// </summary>
        public void BeginFeatureDraw(FeatureDrawMode mode)
        {
            if (!DATA.CanStartDraw || DATA.image == null)
            {
                LogSession("DRAW", "DRAW_START", "忽略", $"模式={mode}, ROImode={DATA.ROImode}, IsDrawing={DATA.IsDrawing}, IsBusy={DATA.IsBusy}");
                return;
            }

            CancelCurrentDraw("切换绘制目标");
            DATA.ActiveDrawMode = mode;
            DATA.RectangleMmode = mode == FeatureDrawMode.IncludeRect ? Brushes.Orange : Brushes.White;
            DATA.CircleMode = mode == FeatureDrawMode.IncludeCircle ? Brushes.OrangeRed : Brushes.White;
            DATA.ExcludeRectangleMode = mode == FeatureDrawMode.ExcludeRect ? Brushes.MediumVioletRed : Brushes.White;
            LogSession("DRAW", "DRAW_START", "开始", $"模式={mode}, 已有特征={DATA.Objects.Count}");
        }

        /// <summary>
        /// 取消当前手势：释放草稿轮廓、复位按钮高亮并恢复已提交区域显示，不触碰正式配方。
        /// </summary>
        public void CancelCurrentDraw(string reason)
        {
            var mode = DATA.ActiveDrawMode;
            DisposeDraftPreview();
            DATA.ActiveDrawMode = FeatureDrawMode.None;
            DATA.RectangleMmode = Brushes.White;
            DATA.CircleMode = Brushes.White;
            DATA.ExcludeRectangleMode = Brushes.White;
            if (mode != FeatureDrawMode.None)
            {
                RefreshRegionDisplay();
                LogSession("DRAW", "DRAW_CANCEL", "取消", $"模式={mode}, 原因={reason}");
            }
        }

        private void DisposeDraftPreview()
        {
            try
            {
                _draftPreview?.Dispose();
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "DRAFT_DISPOSE", "异常", "释放草稿轮廓失败", null, ex);
            }
            finally
            {
                _draftPreview = null;
            }
        }

        private DateTime _lastDraftMoveUtc;

        /// <summary>
        /// 左键按下：记录起点并初始化轻量草稿轮廓。
        /// </summary>
        public void BeginDraftPreview(double row, double col, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (DATA.ActiveDrawMode == FeatureDrawMode.None || DATA.IsBusy)
            {
                return;
            }

            if (!TryGetImageSize(out int imageWidth, out int imageHeight)
                || !AreFinite(row, col)
                || row < 0 || col < 0 || row > imageHeight || col > imageWidth)
            {
                errorMessage = "起点超出图像范围，已保留原区域";
                return;
            }

            DisposeDraftPreview();
            try
            {
                HOperatorSet.GenEmptyObj(out _draftPreview);
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "DRAFT_CREATE", "异常", "创建草稿轮廓失败", null, ex);
            }
        }

        /// <summary>
        /// 拖动中只更新一个轻量候选轮廓，不做 Union、建模或逐点日志；显示刷新做 50ms 节流。
        /// </summary>
        public void UpdateDraftPreview(double startRow, double startCol, double row, double col)
        {
            if (DATA.ActiveDrawMode == FeatureDrawMode.None || DATA.IsBusy || !TryGetImageSize(out int imageWidth, out int imageHeight))
            {
                return;
            }

            if (!AreFinite(startRow, startCol, row, col))
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if ((nowUtc - _lastDraftMoveUtc).TotalMilliseconds < 50)
            {
                return;
            }
            _lastDraftMoveUtc = nowUtc;

            double safeRow = Math.Max(0, Math.Min(imageHeight, row));
            double safeCol = Math.Max(0, Math.Min(imageWidth, col));
            DisposeDraftPreview();
            try
            {
                HOperatorSet.GenEmptyObj(out _draftPreview);
                if (DATA.ActiveDrawMode == FeatureDrawMode.IncludeCircle)
                {
                    double radius = Math.Sqrt(Math.Pow(safeRow - startRow, 2) + Math.Pow(safeCol - startCol, 2));
                    if (radius >= 1)
                    {
                        HObject circle;
                        HOperatorSet.GenCircle(out circle, startRow, startCol, radius);
                        _draftPreview = circle;
                    }
                }
                else
                {
                    HObject rect;
                    HOperatorSet.GenRectangle1(out rect,
                        Math.Min(startRow, safeRow), Math.Min(startCol, safeCol),
                        Math.Max(startRow, safeRow), Math.Max(startCol, safeCol));
                    _draftPreview = rect;
                }

                RefreshRegionDisplay();
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "DRAFT_UPDATE", "异常", "更新草稿轮廓失败", null, ex);
            }
        }

        /// <summary>
        /// 左键松开：校验几何有效性并生成 Region 加入会话列表；非法几何拒绝并保留旧值。
        /// 返回空字符串表示提交成功，否则返回给操作员的可读原因。
        /// </summary>
        public string CommitFeatureDraw(double startRow, double startCol, double endRow, double endCol, long elapsedMs = 0)
        {
            var mode = DATA.ActiveDrawMode;
            if (mode == FeatureDrawMode.None)
            {
                return string.Empty;
            }

            HObject region = null;
            TemplateFeatureDefinition definition = null;
            try
            {
                if (DATA.IsBusy || !TryGetImageSize(out int imageWidth, out int imageHeight)
                    || !AreFinite(startRow, startCol, endRow, endCol)
                    || startRow < 0 || startCol < 0 || endRow < 0 || endCol < 0
                    || startRow > imageHeight || startCol > imageWidth || endRow > imageHeight || endCol > imageWidth)
                {
                    CancelCurrentDraw("越界或非有限坐标");
                    LogSession("DRAW", "DRAW_REJECT", "越界", $"模式={mode}, 起点=({startRow},{startCol}), 终点=({endRow},{endCol})", elapsedMs);
                    return "区域超出图像范围或坐标无效，已保留原区域";
                }

                if (mode == FeatureDrawMode.IncludeCircle)
                {
                    double radius = Math.Sqrt(Math.Pow(endRow - startRow, 2) + Math.Pow(endCol - startCol, 2));
                    if (radius < 5 || startRow - radius < 0 || startCol - radius < 0
                        || startRow + radius > imageHeight || startCol + radius > imageWidth)
                    {
                        CancelCurrentDraw("圆过小或越界");
                        LogSession("DRAW", "DRAW_REJECT", "过小或越界", $"模式={mode}, 半径={radius:F1}", elapsedMs);
                        return "圆形太小（半径至少 5 像素）或超出图像范围，已保留原区域";
                    }

                    definition = new TemplateFeatureDefinition
                    {
                        ShapeType = TemplateFeatureShapeType.Circle,
                        IsExclude = false,
                        CenterRow = startRow,
                        CenterCol = startCol,
                        Radius = radius
                    };
                    HOperatorSet.GenCircle(out region, startRow, startCol, radius);
                }
                else
                {
                    double row1 = Math.Min(startRow, endRow);
                    double row2 = Math.Max(startRow, endRow);
                    double col1 = Math.Min(startCol, endCol);
                    double col2 = Math.Max(startCol, endCol);
                    if (row2 - row1 < 5 || col2 - col1 < 5)
                    {
                        CancelCurrentDraw("矩形过小");
                        LogSession("DRAW", "DRAW_REJECT", "过小", $"模式={mode}, 宽={col2 - col1:F1}, 高={row2 - row1:F1}", elapsedMs);
                        return "区域太小（宽和高至少 5 像素），已保留原区域";
                    }

                    definition = new TemplateFeatureDefinition
                    {
                        ShapeType = TemplateFeatureShapeType.Rectangle,
                        IsExclude = mode == FeatureDrawMode.ExcludeRect,
                        Row1 = row1,
                        Col1 = col1,
                        Row2 = row2,
                        Col2 = col2
                    };
                    HOperatorSet.GenRectangle1(out region, row1, col1, row2, col2);
                }

                PushUndo(ExportTemplateFeatureDefinitions());
                DATA.Objects.Add(new TemplateFeatureItem
                {
                    Definition = definition,
                    Region = region
                });
                region = null;
                CancelCurrentDraw("绘制完成");
                RefreshRegionDisplay();
                LogSession("DRAW", "DRAW_COMPLETE", "完成", $"模式={mode}, 特征数={DATA.Objects.Count}", elapsedMs);
                return string.Empty;
            }
            catch (Exception ex)
            {
                CancelCurrentDraw("异常");
                LogSession("DRAW", "DRAW_COMPLETE", "异常", $"模式={mode}", elapsedMs, ex);
                return $"特征创建失败：{ex.Message}";
            }
            finally
            {
                region?.Dispose();
            }
        }

        private bool TryGetImageSize(out int width, out int height)
        {
            width = 0;
            height = 0;
            HTuple w = null, h = null;
            try
            {
                if (DATA.image == null)
                {
                    return false;
                }

                HOperatorSet.GetImageSize(DATA.image, out w, out h);
                width = w.I;
                height = h.I;
                return width > 0 && height > 0;
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "IMAGE_SIZE", "异常", "读取示教图尺寸失败", null, ex);
                return false;
            }
            finally
            {
                w?.Dispose();
                h?.Dispose();
            }
        }

        private void PushUndo(List<TemplateFeatureDefinition> definitions)
        {
            if (definitions == null)
            {
                return;
            }

            _undoStack.AddFirst(definitions.Select(definition => definition.Clone()).ToList());
            while (_undoStack.Count > UndoLimit)
            {
                _undoStack.RemoveLast();
            }
            DATA.CanUndo = _undoStack.Count > 0;
        }

        private void ClearUndoStack()
        {
            _undoStack.Clear();
            DATA.CanUndo = false;
        }

        /// <summary>
        /// 会话内撤销：恢复上一次被删除/替换的纯几何定义，已发布模型与文件不变。
        /// </summary>
        public bool Undo()
        {
            if (DATA.IsDrawing || DATA.IsBusy || _undoStack.Count == 0 || DATA.image == null)
            {
                return false;
            }

            List<TemplateFeatureDefinition> definitions = _undoStack.First.Value;
            _undoStack.RemoveFirst();
            var restoredItems = new List<TemplateFeatureItem>();
            foreach (TemplateFeatureDefinition definition in definitions)
            {
                if (!TryCreateTemplateFeatureItem(definition, out TemplateFeatureItem item, out string error))
                {
                    foreach (TemplateFeatureItem restoredItem in restoredItems)
                    {
                        restoredItem.Region?.Dispose();
                    }
                    _undoStack.AddFirst(definitions);
                    DATA.CanUndo = _undoStack.Count > 0;
                    LogSession("DRAW", "UNDO", "失败", error);
                    return false;
                }
                restoredItems.Add(item);
            }

            DATA.SuppressTemplateRecipeChangeTracking = true;
            try
            {
                ClearTemplateFeatureRegions();
                foreach (TemplateFeatureItem item in restoredItems)
                {
                    DATA.Objects.Add(item);
                }
            }
            finally
            {
                DATA.SuppressTemplateRecipeChangeTracking = false;
            }
            DATA.modelID = null;
            DATA.CanPublishReferenceOnly = false;
            DATA.IsTemplateRecipeDirty = true;
            DATA.CanUndo = _undoStack.Count > 0;
            RefreshRegionDisplay(true);
            LogSession("DRAW", "UNDO", "完成", $"恢复特征数={definitions.Count}");
            return true;
        }

        /// <summary>
        /// <summary>
        /// 预览建模：先做忙碌门禁与参数校验，再把纯 HALCON 域计算、CreateShapeModel 与 FindShapeModel 放到后台线程。
        /// 后台只访问独立图像拷贝和几何定义，绝不触碰 HWindow；结果回到 UI 线程按会话版本校验后显示，
        /// 关闭窗口、切换配方或期间发生增删时过期结果直接丢弃并释放临时句柄。
        /// </summary>
        public void showdetect(Action<bool> onCompleted = null)
        {
            if (DATA.IsDrawing || DATA.IsBusy)
            {
                LogSession("PREVIEW", "PREVIEW_START", "忽略重复点击", $"IsDrawing={DATA.IsDrawing}, IsBusy={DATA.IsBusy}");
                onCompleted?.Invoke(false);
                return;
            }

            if (!DATA.HasTemplateFeatures)
            {
                DATA.LastPreviewSummary = "请先画至少一个包含区特征";
                MessageBoxX.Show("请先画矩形或圆形包含特征（左键拖动、松开完成，Esc 取消）。需要屏蔽干扰时可再画排除矩形。", "提示", MessageBoxButton.OK, MessageBoxIcon.Warning);
                onCompleted?.Invoke(false);
                return;
            }

            if (double.IsNaN(DATA.PreviewMinScore) || double.IsInfinity(DATA.PreviewMinScore) ||
                DATA.PreviewMinScore < 0.1 || DATA.PreviewMinScore > 1.0 ||
                double.IsNaN(DATA.PreviewCandidateMinScore) || double.IsInfinity(DATA.PreviewCandidateMinScore) ||
                DATA.PreviewCandidateMinScore < 0.1 || DATA.PreviewCandidateMinScore > DATA.PreviewMinScore)
            {
                DATA.LastPreviewSummary = "预览分值参数无效，请返回工具设置检查候选分和合格分";
                MessageBoxX.Show(DATA.LastPreviewSummary, "提示", MessageBoxButton.OK, MessageBoxIcon.Warning);
                onCompleted?.Invoke(false);
                return;
            }

            int sessionVersion = _sessionVersion;
            DATA.IsBusy = true;
            DATA.modelID = null;
            DATA.LastPreviewSummary = "正在生成模型并搜索，请稍候…";
            var stopwatch = Stopwatch.StartNew();
            LogSession("PREVIEW", "PREVIEW_START", "开始", $"特征数={DATA.Objects.Count}, 会话版本={sessionVersion}");

            HObject imageCopy = null;
            List<TemplateFeatureDefinition> definitions = ExportTemplateFeatureDefinitions();
            double minScore = DATA.PreviewMinScore;
            double candidateScore = DATA.PreviewCandidateMinScore;
            double allowAngleDelta = DATA.PreviewAllowAngleDelta;
            int roiRow1 = DATA.PreviewRoiRow1, roiCol1 = DATA.PreviewRoiCol1;
            int roiRow2 = DATA.PreviewRoiRow2, roiCol2 = DATA.PreviewRoiCol2;
            try
            {
                if (DATA.image == null)
                {
                    throw new InvalidOperationException("示教图为空");
                }
                HOperatorSet.CopyImage(DATA.image, out imageCopy);
            }
            catch (Exception ex)
            {
                DATA.IsBusy = false;
                DATA.LastPreviewSummary = $"预览准备失败：{ex.Message}";
                LogSession("PREVIEW", "PREVIEW_END", "异常", "复制示教图失败", stopwatch.ElapsedMilliseconds, ex);
                onCompleted?.Invoke(false);
                return;
            }

            TaskScheduler uiScheduler;
            try
            {
                uiScheduler = TaskScheduler.FromCurrentSynchronizationContext();
            }
            catch
            {
                imageCopy?.Dispose();
                DATA.IsBusy = false;
                DATA.LastPreviewSummary = "预览只能在界面线程发起";
                onCompleted?.Invoke(false);
                return;
            }

            Task.Run(() => ComputePreview(imageCopy, definitions, minScore, candidateScore,
                    allowAngleDelta, roiRow1, roiCol1, roiRow2, roiCol2))
                .ContinueWith(task =>
                {
                    PreviewComputation result = null;
                    bool success = false;
                    try
                    {
                        if (task.IsFaulted)
                        {
                            throw task.Exception?.InnerException ?? new InvalidOperationException("预览后台计算异常");
                        }
                        result = task.Result;
                        if (sessionVersion != _sessionVersion || DATA.image == null || DATA.HWindow?.HalconWindow == null)
                        {
                            LogSession("PREVIEW", "PREVIEW_DISCARD", "过期结果丢弃", $"会话版本={sessionVersion}, 当前版本={_sessionVersion}");
                            return;
                        }

                        if (!string.IsNullOrEmpty(result.ErrorMessage))
                        {
                            DATA.LastPreviewSummary = result.ErrorMessage;
                            MessageBoxX.Show(result.ErrorMessage, "提示", MessageBoxButton.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        long computeMs = stopwatch.ElapsedMilliseconds;
                        HWindow window = DATA.HWindow.HalconWindow;
                        // 先重画底图与已提交特征框（内部会 ClearWindow），最后叠加青色域描边和红色模型边缘，避免轮廓被擦除。
                        RefreshRegionDisplay(true);
                        if (result.TransformedContours != null)
                        {
                            window.SetDraw("margin");
                            window.SetLineWidth(2);
                            if (result.Domain != null)
                            {
                                window.SetColor("cyan");
                                window.DispObj(result.Domain);
                            }
                            window.SetColor("red");
                            window.DispObj(result.TransformedContours);
                            window.SetColor("green");
                        }

                        DATA.PreviewRefRow = result.RefRow;
                        DATA.PreviewRefCol = result.RefCol;
                        DATA.PreviewRefAngleDeg = result.RefAngleDeg;
                        DATA.PreviewRefScore = result.Score;
                        DATA.LastPreviewSummary = result.Summary;
                        if (result.Success)
                        {
                            // 成功时才把临时模型句柄交给会话，失败路径由 ComputePreview 自行释放。
                            DATA.modelID = result.ModelId;
                            result.ModelId = null;
                            success = true;
                        }
                        else
                        {
                            DATA.modelID = null;
                        }
                        LogSession("PREVIEW", "PREVIEW_END", success ? "完成" : "未通过",
                            $"分值={result.Score:F3}, 候选={result.MatchCount}, 特征数={DATA.Objects.Count}", computeMs);
                    }
                    catch (Exception ex)
                    {
                        DATA.LastPreviewSummary = $"预览生成失败：{ex.Message}";
                        LogSession("PREVIEW", "PREVIEW_END", "异常", "预览结果显示失败", stopwatch.ElapsedMilliseconds, ex);
                    }
                    finally
                    {
                        result?.Dispose();
                        // 旧会话的过期回调不得清除新会话的忙碌状态或触发旧窗口回调。
                        if (sessionVersion == _sessionVersion && DATA.image != null)
                        {
                            DATA.IsBusy = false;
                            onCompleted?.Invoke(success);
                        }
                    }
                }, uiScheduler);
        }

        /// <summary>后台预览计算产物，所有临时 HObject/HTuple 由 UI 线程在接收后统一释放。</summary>
        private sealed class PreviewComputation : IDisposable
        {
            public bool Success;
            public double Score;
            public int MatchCount;
            public string Summary;
            public string ErrorMessage;
            public HTuple ModelId;
            public HObject Domain;
            public HObject TransformedContours;
            public double RefRow;
            public double RefCol;
            public double RefAngleDeg;

            public void Dispose()
            {
                ModelId?.Dispose();
                Domain?.Dispose();
                TransformedContours?.Dispose();
            }
        }

        /// <summary>
        /// 纯 HALCON 后台计算：只用快照图像与几何定义，不访问 HWindow、DATA 或任何界面控件。
        /// 失败路径在本方法内释放临时模型与区域，避免跨线程泄漏原生句柄。
        /// </summary>
        private static PreviewComputation ComputePreview(
            HObject imageCopy,
            List<TemplateFeatureDefinition> definitions,
            double minScore,
            double candidateScore,
            double allowAngleDelta,
            int roiRow1, int roiCol1, int roiRow2, int roiCol2)
        {
            var result = new PreviewComputation();
            HTuple hv_width = null, hv_height = null;
            HObject domain = null, reduceImage = null, contours = null, transformed = null;
            HTuple rows = null, columns = null, angles = null, scores = null, homMat2D = null;
            HTuple modelId = null;
            try
            {
                HOperatorSet.GetImageSize(imageCopy, out hv_width, out hv_height);
                if (!TryBuildDomainFromDefinitions(definitions, out domain, out string domainError))
                {
                    result.ErrorMessage = domainError;
                    return result;
                }

                ShapeMatch.GetFindShapeModelAngles(allowAngleDelta, out double angleStartDeg, out double angleExtentDeg);
                HOperatorSet.ReduceDomain(imageCopy, domain, out reduceImage);
                using (HDevDisposeHelper dh = new HDevDisposeHelper())
                {
                    HOperatorSet.CreateShapeModel(
                        reduceImage,
                        "auto",
                        (new HTuple(-180)).TupleRad(),
                        (new HTuple(360)).TupleRad(),
                        "auto",
                        "auto",
                        "use_polarity",
                        "auto",
                        "auto",
                        out modelId);
                }

                if (!ShapeMatch.TryFindShapeModelInRoi(
                    imageCopy, modelId, 1, roiRow1, roiCol1, roiRow2, roiCol2,
                    angleStartDeg, angleExtentDeg, candidateScore,
                    out rows, out columns, out angles, out scores, out string searchError))
                {
                    result.ErrorMessage = $"预览搜索失败：{searchError}";
                    return result;
                }

                int matchCount = rows != null && rows.Length > 0 ? rows.Length : 0;
                result.MatchCount = matchCount;
                if (matchCount == 0)
                {
                    result.Summary = $"示教图未找到候选（角域{angleStartDeg:F1}°起宽度{angleExtentDeg:F1}°，候选下限{candidateScore:F2}）；模型未开放保存";
                    return result;
                }

                double score = scores[0].D;
                double angleDeg = angles[0].D * 180.0 / Math.PI;
                result.Score = score;
                result.RefRow = rows[0].D;
                result.RefCol = columns[0].D;
                result.RefAngleDeg = angleDeg;
                HOperatorSet.GetShapeModelContours(out contours, modelId, 1);
                HOperatorSet.VectorAngleToRigid(0, 0, 0, rows, columns, angles, out homMat2D);
                HOperatorSet.AffineTransContourXld(contours, out transformed, homMat2D);
                result.Domain = domain;
                domain = null;
                result.TransformedContours = transformed;
                transformed = null;

                if (score < minScore)
                {
                    result.Summary = $"预览分值低于合格下限({score:F3} < {minScore:F3})，角度={angleDeg:F2}°；模型未开放保存";
                    return result;
                }

                result.Success = true;
                result.ModelId = modelId;
                modelId = null;
                result.Summary = $"预览成功：分值={score:F3}，角度={angleDeg:F2}°（红=模型边缘）";
                return result;
            }
            catch (Exception ex)
            {
                result.ErrorMessage = $"预览生成失败：{ex.Message}";
                return result;
            }
            finally
            {
                rows?.Dispose();
                columns?.Dispose();
                angles?.Dispose();
                scores?.Dispose();
                homMat2D?.Dispose();
                hv_width?.Dispose();
                hv_height?.Dispose();
                domain?.Dispose();
                reduceImage?.Dispose();
                contours?.Dispose();
                transformed?.Dispose();
                ClearLocalShapeModel(ref modelId);
                imageCopy?.Dispose();
            }
        }


        /// 释放尚未挂到 DATA.modelID 的临时形状模型，避免预览失败路径泄漏句柄。
        /// </summary>
        /// <param name="shapeModelId">待释放的临时模型句柄；释放后置空。</param>
        private static void ClearLocalShapeModel(ref HTuple shapeModelId)
        {
            if (shapeModelId == null)
            {
                return;
            }

            try
            {
                if (shapeModelId.Length > 0)
                {
                    HOperatorSet.ClearShapeModel(shapeModelId);
                }
            }
            catch
            {
                // 清理失败只影响尚未发布的临时句柄，预览失败状态和正式 .shm 文件保持不变。
            }
            finally
            {
                shapeModelId.Dispose();
                shapeModelId = null;
            }
        }

        /// <summary>
        /// 合并包含区并减去排除矩形，得到 CreateShapeModel 使用的模板域。
        /// </summary>
        /// <param name="domain">输出模板域；调用方负责 Dispose。</param>
        /// <param name="errorMessage">域为空或缺少包含区时的可读原因。</param>
        /// <returns>域有效返回 true。</returns>
        private bool TryBuildTemplateDomain(out HObject domain, out string errorMessage)
        {
            return TryBuildDomainFromDefinitions(ExportTemplateFeatureDefinitions(), out domain, out errorMessage);
        }

        /// <summary>
        /// 根据纯几何定义生成包含区减排除区的模板域并校验有效面积。
        /// 后台预览与发布校验共用，不触碰 HWindow 与会话 Region 集合。
        /// 排除区把有效域扣空、缺少包含区或面积为 0 时返回明确原因，阻止发布。
        /// </summary>
        public static bool TryBuildDomainFromDefinitions(
            IEnumerable<TemplateFeatureDefinition> definitions,
            out HObject domain,
            out string errorMessage)
        {
            domain = null;
            errorMessage = string.Empty;

            HObject includeRoi = null;
            HObject excludeRoi = null;
            try
            {
                HOperatorSet.GenEmptyObj(out includeRoi);
                HOperatorSet.GenEmptyObj(out excludeRoi);

                bool hasInclude = false;
                bool hasExclude = false;
                foreach (var definition in definitions ?? Enumerable.Empty<TemplateFeatureDefinition>())
                {
                    if (definition == null)
                    {
                        continue;
                    }

                    HObject region = null;
                    if (definition.ShapeType == TemplateFeatureShapeType.Rectangle)
                    {
                        if (!AreFinite(definition.Row1, definition.Col1, definition.Row2, definition.Col2)
                            || Math.Abs(definition.Row2 - definition.Row1) < 5
                            || Math.Abs(definition.Col2 - definition.Col1) < 5)
                        {
                            continue;
                        }
                        HOperatorSet.GenRectangle1(out region, definition.Row1, definition.Col1, definition.Row2, definition.Col2);
                    }
                    else if (definition.ShapeType == TemplateFeatureShapeType.Circle)
                    {
                        if (!AreFinite(definition.CenterRow, definition.CenterCol, definition.Radius)
                            || definition.Radius < 5)
                        {
                            continue;
                        }
                        HOperatorSet.GenCircle(out region, definition.CenterRow, definition.CenterCol, definition.Radius);
                    }
                    else
                    {
                        continue;
                    }

                    try
                    {
                        if (definition.IsExclude)
                        {
                            UnionRegion(ref excludeRoi, region);
                            hasExclude = true;
                        }
                        else
                        {
                            UnionRegion(ref includeRoi, region);
                            hasInclude = true;
                        }
                    }
                    finally
                    {
                        region?.Dispose();
                    }
                }

                if (!hasInclude)
                {
                    errorMessage = "请先画至少一个包含区（矩形或圆形）";
                    return false;
                }

                if (hasExclude)
                {
                    HOperatorSet.Difference(includeRoi, excludeRoi, out domain);
                }
                else
                {
                    HOperatorSet.CopyObj(includeRoi, out domain, 1, -1);
                }

                HTuple area = null;
                HTuple row = null;
                HTuple col = null;
                try
                {
                    HOperatorSet.AreaCenter(domain, out area, out row, out col);
                    if (area == null || area.Length == 0 || area.D <= 0)
                    {
                        errorMessage = "包含区被排除矩形挖空后面积为 0，请缩小排除区或扩大包含区";
                        domain?.Dispose();
                        domain = null;
                        return false;
                    }
                }
                finally
                {
                    area?.Dispose();
                    row?.Dispose();
                    col?.Dispose();
                }

                return true;
            }
            catch (Exception ex)
            {
                domain?.Dispose();
                domain = null;
                errorMessage = $"模板域计算失败：{ex.Message}";
                return false;
            }
            finally
            {
                includeRoi?.Dispose();
                excludeRoi?.Dispose();
            }
        }

        /// <summary>
        /// 将一个示教区域并入聚合区域，并释放被替换的 HALCON 中间对象。
        /// 该入口只管理聚合结果，列表中的原始包含区和排除区仍由示教会话持有，便于选中、删除和重新预览。
        /// </summary>
        /// <param name="aggregate">当前聚合区域；调用后替换为新的并集对象。</param>
        /// <param name="region">待并入的原始示教区域；该方法不接管其生命周期。</param>
        private static void UnionRegion(ref HObject aggregate, HObject region)
        {
            HObject merged = null;
            try
            {
                HOperatorSet.Union2(aggregate, region, out merged);
                aggregate?.Dispose();
                aggregate = merged;
                merged = null;
            }
            finally
            {
                merged?.Dispose();
            }
        }

        /// <summary>
        /// 在预览结果上描出包含区与排除区边界，不填充，避免挡住红色模型边缘。
        /// </summary>
        /// <param name="domain">最终建模域，黄色描边。</param>
        private void DrawDomainOutlines(HObject domain)
        {
            try
            {
                DATA.HWindow.HalconWindow.SetDraw("margin");
                DATA.HWindow.HalconWindow.SetLineWidth(2);

                foreach (var item in DATA.Objects)
                {
                    if (item?.Region == null)
                    {
                        continue;
                    }

                    DATA.HWindow.HalconWindow.SetColor(item.IsExclude ? "magenta" : "cyan");
                    DATA.HWindow.HalconWindow.DispObj(item.Region);
                }

                if (domain != null)
                {
                    DATA.HWindow.HalconWindow.SetColor("yellow");
                    DATA.HWindow.HalconWindow.DispObj(domain);
                }
            }
            catch (Exception ex)
            {
                LogSession("DRAW", "DOMAIN_OUTLINE", "异常", "绘制模板域边界失败", null, ex);
            }
        }

        /// <summary>
        /// 经操作员确认后删除当前选中的示教区域并释放对应 HALCON Region。
        /// 特征集合变化会使临时模型失效并标记会话待发布，正式 .shm 和 Tool XML 保持当前版本。
        /// </summary>
        public void deletelistitem()
        {
            if (DATA.IsDrawing || DATA.IsBusy)
            {
                return;
            }

            if (DATA.selectedindex < 0 || DATA.selectedindex >= DATA.Objects.Count)
            {
                MessageBoxX.Show("请先选择需要删除的模板特征", "提示", MessageBoxButton.OK, MessageBoxIcon.Warning);
                return;
            }

            var selected = DATA.Objects[DATA.selectedindex];
            string tip = selected != null && selected.IsExclude
                ? "是否确定删除选中的排除矩形？删除后可在本会话内撤销。"
                : "是否确定删除选中的包含特征？删除后可在本会话内撤销。";

            if (MessageBoxX.Show(tip, "提示", MessageBoxButton.YesNo, MessageBoxIcon.Question, DefaultButton.NoCancel) == MessageBoxResult.Yes)
            {
                try
                {
                    PushUndo(ExportTemplateFeatureDefinitions());
                    // 先从集合移除，再释放 HALCON Region，避免删除确认或选中变化重入时访问已释放对象。
                    DATA.Objects.RemoveAt(DATA.selectedindex);
                    DATA.selectedindex = -1;
                    selected?.Region?.Dispose();
                    RefreshRegionDisplay();
                    LogSession("DRAW", "DELETE", "完成", $"删除后特征数={DATA.Objects.Count}");
                }
                catch (Exception ex)
                {
                    LogSession("DRAW", "DELETE", "异常", "删除模板特征失败", null, ex);
                    MessageBoxX.Show($"删除失败：{ex.Message}", "提示", MessageBoxButton.OK, MessageBoxIcon.Warning);
                }
            }
        }

        /// <summary>
        /// 将已预览的 HALCON 形状模型发布到工程目录。
        /// 模型先写入同目录临时文件并读回校验，再替换正式 .shm；工程切换、软件异常退出或存储介质写入异常发生在保存过程时，原有正式模型保持可用。
        /// </summary>
        /// <param name="errorMessage">特征、预览模型、目标路径或文件校验异常时返回可供发布事务展示的原因。</param>
        /// <returns>正式 .shm 完成发布返回 true。</returns>
        public bool OutputModel(out string errorMessage)
        {
            errorMessage = string.Empty;
            if (!DATA.HasTemplateFeatures)
            {
                errorMessage = "请先完成模板特征圈选，再预览生成模型";
                return false;
            }

            if (DATA.modelID == null || DATA.modelID.Length == 0)
            {
                errorMessage = "当前没有预览成功的临时模型";
                return false;
            }

            string filename = DATA.modelfilename;
            if (string.IsNullOrWhiteSpace(filename))
            {
                errorMessage = "当前工具的模型文件路径为空";
                return false;
            }

            if (!TryWriteShapeModelAtomically(DATA.modelID, filename, out errorMessage))
            {
                return false;
            }

            DATA.modelfilename = filename;
            return true;
        }

        /// <summary>
        /// 将当前会话模型写入独立临时 SHM，供设基准候选模型读回。
        /// 目标文件不进入工程目录，也不改变已发布模型。
        /// </summary>
        /// <param name="filename">本次设基准临时 SHM 完整路径。</param>
        /// <param name="errorMessage">写入或读回失败时返回的原因。</param>
        /// <returns>临时 SHM 已写入并可读时返回 true。</returns>
        public bool OutputModel(string filename, out string errorMessage)
        {
            if (!DATA.HasTemplateFeatures)
            {
                errorMessage = "请先完成模板特征圈选";
                return false;
            }
            if (DATA.modelID == null || DATA.modelID.Length == 0)
            {
                errorMessage = "当前没有预览成功的临时模型";
                return false;
            }
            return TryWriteShapeModelAtomically(DATA.modelID, filename, out errorMessage);
        }

        /// <summary>
        /// 将当前会话预览模型直接写入指定候选暂存文件并读回校验，不触碰正式 .shm。
        /// 正式替换由主工程原子文件事务统一执行，保证 XML/SHM/图片失败时整套回退。
        /// </summary>
        public bool WriteSessionModelFile(string filePath, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (DATA.modelID == null || DATA.modelID.Length == 0)
            {
                errorMessage = "当前没有预览成功的临时模型";
                return false;
            }
            if (string.IsNullOrWhiteSpace(filePath))
            {
                errorMessage = "候选模型暂存路径为空";
                return false;
            }

            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                HOperatorSet.WriteShapeModel(DATA.modelID, filePath);
                return TryValidateShapeModelFile(filePath, out errorMessage);
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 将形状模型安全发布到指定文件。
        /// 临时模型通过 HALCON 读回验证后才覆盖正式文件，避免半写入文件在工程重启或切换后被当作有效模板读取。
        /// </summary>
        /// <param name="modelId">预览生成成功的 HALCON 形状模型句柄。</param>
        /// <param name="filename">目标 .shm 完整路径，通常对应当前工程的 Tool 序号。</param>
        /// <param name="errorMessage">保存或验证失败时返回的可追溯原因。</param>
        /// <returns>正式模型完成替换或首次落盘时返回 true。</returns>
        private static bool TryWriteShapeModelAtomically(HTuple modelId, string filename, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (modelId == null || modelId.Length == 0)
            {
                errorMessage = "当前没有可保存的预览模型";
                return false;
            }

            if (string.IsNullOrWhiteSpace(filename))
            {
                errorMessage = "模型文件路径为空";
                return false;
            }

            string targetFile = System.IO.Path.GetFullPath(filename);
            string tempFile = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string replaceBackupFile = targetFile + "." + Guid.NewGuid().ToString("N") + ".replacebak";
            bool replaced = false;
            try
            {
                string directory = System.IO.Path.GetDirectoryName(targetFile);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                HOperatorSet.WriteShapeModel(modelId, tempFile);
                if (!TryValidateShapeModelFile(tempFile, out errorMessage))
                {
                    return false;
                }

                if (File.Exists(targetFile))
                {
                    File.Replace(tempFile, targetFile, replaceBackupFile);
                    replaced = true;
                }
                else
                {
                    File.Move(tempFile, targetFile);
                }

                return true;
            }
            catch (Exception ex)
            {
                if (replaced && File.Exists(replaceBackupFile))
                {
                    try
                    {
                        File.Replace(replaceBackupFile, targetFile, null);
                    }
                    catch (Exception rollbackException)
                    {
                        errorMessage = $"{ex.Message}；恢复旧 .shm 失败：{rollbackException.Message}";
                        return false;
                    }
                }
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                TryDeleteFile(tempFile);
                if (replaced)
                {
                    TryDeleteFile(replaceBackupFile);
                }
            }
        }

        /// <summary>
        /// 验证临时 .shm 是否能由 HALCON 重新读取。
        /// 该校验只使用临时句柄，完成后立即释放，不影响模型设置窗口内用于预览和保存的原始句柄。
        /// </summary>
        /// <param name="filename">待验证的临时模型文件完整路径。</param>
        /// <param name="errorMessage">读取失败时的 HALCON 或文件系统原因。</param>
        /// <returns>文件可被 HALCON 读取且模型句柄有效时返回 true。</returns>
        internal static bool TryValidateShapeModelFile(string filename, out string errorMessage)
        {
            errorMessage = string.Empty;
            HTuple validationModelId = null;
            try
            {
                HOperatorSet.ReadShapeModel(filename, out validationModelId);
                if (validationModelId == null || validationModelId.Length == 0)
                {
                    errorMessage = "HALCON 未返回有效模型句柄";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                if (validationModelId != null)
                {
                    try
                    {
                        if (validationModelId.Length > 0)
                        {
                            HOperatorSet.ClearShapeModel(validationModelId);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        validationModelId.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// 使用文件系统替换语义发布已校验的模型文件。
        /// 替换过程产生的系统级临时备份只服务本次事务；工程级人工恢复由 AOI 工程快照负责。
        /// </summary>
        /// <param name="sourceFile">已完成 HALCON 读回校验的临时模型文件。</param>
        /// <param name="destinationFile">当前工程内正式生效的 .shm 文件。</param>
        private static void ReplaceExistingShapeModel(string sourceFile, string destinationFile)
        {
            string replaceBackupFile = destinationFile + ".replacebak";
            TryDeleteFile(replaceBackupFile);
            File.Replace(sourceFile, destinationFile, replaceBackupFile);
            TryDeleteFile(replaceBackupFile);
        }

        /// <summary>
        /// 清理形状模型保存过程的临时文件。
        /// 清理失败保留文件供现场诊断，正式模型文件和已发布模型句柄保持当前状态。
        /// </summary>
        /// <param name="filename">待清理的临时文件完整路径。</param>
        private static void TryDeleteFile(string filename)
        {
            try
            {
                if (File.Exists(filename))
                {
                    File.Delete(filename);
                }
            }
            catch
            {
            }
        }


    }
}
