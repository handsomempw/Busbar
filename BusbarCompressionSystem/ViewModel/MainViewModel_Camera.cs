using BusbarCompressionSystem.Model.FaraVision.Tool.QRCode;
using BusbarCompressionSystem.Model.FaraVision.Tool;
using BusbarCompressionSystem.Model.FaraVision;
using BusbarCompressionSystem.Model.Record;
using BusbarCompressionSystem.Utils;
using Camera;
using GalaSoft.MvvmLight;
using HalconDotNet;
using Panuon.WPF.UI;
using PositionDetect;
using SQLITEDATABASE;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows;
using System;


namespace BusbarCompressionSystem.ViewModel
{
    public partial class MainViewModel : ViewModelBase
    {
        // 相机相关方法拆分到独立文件，便于维护
        // 运行态日志节流：避免相机回调高频导致日志刷屏（尤其在无产品/空跑时）
        private readonly object _cameraReceiveLogLock = new object();
        private DateTime[] _lastCameraReceiveLogUtc = new DateTime[6]; // 1..5使用

        // 相机帧所有权与 AOI UI 队列诊断：
        // - 触发模式帧由相机回调交给订阅者，UI 任务 finally 释放；相机不再释放已交接帧。
        // - 生产帧（C4/C5 的 AOI 检测）逐帧按触发顺序执行，绝不静默丢弃；
        //   仅显示刷新在队列积压时合并，且回包/报工顺序保持原样。
        private int _aoiPendingFrameCount;
        private DateTime _lastAoiQueueLogUtc;
        private DateTime _lastAoiDisplayMergeLogUtc;
        private const int AoiQueueBacklogThreshold = 2;
        private const int AoiQueueLogIntervalMs = 1000;

        private void LogCameraReceiveThrottled(int cameraIndex, bool onlyWhenExpectingShot)
        {
            // cameraIndex: 1..5
            if (cameraIndex < 1 || cameraIndex > 5) { return; }

            // 对拍照留底(1~3)：仅在“本次流程确实在等照片”(finished=false)时记录一次
            if (onlyWhenExpectingShot)
            {
                try
                {
                    bool finished;
                    if (cameraIndex == 1)
                        finished = DataModel.Settingmodel.camedata1.CameraModel.finished;
                    else if (cameraIndex == 2)
                        finished = DataModel.Settingmodel.camedata2.CameraModel.finished;
                    else if (cameraIndex == 3)
                        finished = DataModel.Settingmodel.camedata3.CameraModel.finished;
                    else
                        finished = true;
                    if (finished)
                    {
                        return;
                    }
                }
                catch
                {
                    // 任何异常都不影响拍照回调主流程
                }
            }

            // 对AOI/其他(4~5) 或者异常触发：做时间节流，默认 1s 最多一次
            DateTime nowUtc = DateTime.UtcNow;
            lock (_cameraReceiveLogLock)
            {
                if (_lastCameraReceiveLogUtc[cameraIndex] != default
                    && (nowUtc - _lastCameraReceiveLogUtc[cameraIndex]).TotalMilliseconds < 1000)
                {
                    return;
                }
                _lastCameraReceiveLogUtc[cameraIndex] = nowUtc;
            }

            writeLog($"相机->视觉:接收照片(C{cameraIndex})", false);
        }

        /// <summary>
        /// 记录 AOI UI 队列积压与排队延迟。仅做节流日志，不改变生产帧执行顺序。
        /// </summary>
        private void LogAoiQueueState(int cameraId, MyEventArgs args, Stopwatch queueWatch, int pendingFrames)
        {
            if (pendingFrames <= AoiQueueBacklogThreshold && queueWatch.ElapsedMilliseconds < 200)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            bool shouldLog;
            lock (_cameraReceiveLogLock)
            {
                shouldLog = (nowUtc - _lastAoiQueueLogUtc).TotalMilliseconds >= AoiQueueLogIntervalMs;
                if (shouldLog)
                {
                    _lastAoiQueueLogUtc = nowUtc;
                }
            }

            if (!shouldLog)
            {
                return;
            }

            string detail = $"CameraID={cameraId} FrameId={args?.FrameId} QueueMs={queueWatch.ElapsedMilliseconds} PendingFrames={pendingFrames} {args?.DiagnosticContext}";
            writePerfLog("CAMERA", "AOI_QUEUE_BACKLOG", "AOI界面队列积压，生产帧按序执行不丢弃", queueWatch.ElapsedMilliseconds, detail);
            writeLog($"[AOI队列积压] {detail}", false);
        }

        /// <summary>
        /// 将已交接所有权的 AOI 生产帧排到 UI 线程。
        /// 帧按相机回调到达顺序进入单一 Dispatcher 队列；积压只告警，不合并生产检测帧。
        /// </summary>
        private void EnqueueAoiFrame(int cameraId, MyEventArgs args, Stopwatch queueWatch)
        {
            HObject ownedFrame = args?.Image;
            int frameHeight = args?.Height ?? 0;
            int frameWidth = args?.Width ?? 0;
            string frameCommand = DataModel.FaraVisionDataModel.Processmodel.RCMD;
            string frameProductSn = DataModel.Processmodel.TakePhotoTestMode2?.Productinfo?.SN;
            int pending = Interlocked.Increment(ref _aoiPendingFrameCount);
            bool ownershipTransferred = false;
            try
            {
                LogAoiQueueState(cameraId, args, queueWatch, pending);
                Action processFrame = () =>
                {
                    try
                    {
                        writeLog($"相机->视觉:AOI界面处理开始(C{cameraId}) QueueMs={queueWatch.ElapsedMilliseconds} PendingFrames={Interlocked.CompareExchange(ref _aoiPendingFrameCount, 0, 0)} {args?.DiagnosticContext}", false);
                        OnReceiveProcessAOI(ownedFrame, frameHeight, frameWidth, frameCommand, frameProductSn);
                    }
                    catch (Exception ex)
                    {
                        writeLog($"[AOI] 界面处理异常(C{cameraId}) FrameId={args?.FrameId} {ex}", true);
                    }
                    finally
                    {
                        // 触发模式帧所有权归本 UI 任务；处理完成后统一释放，
                        // 无论检测是否异常，都不让下一帧或留底访问已释放对象。
                        ownedFrame?.Dispose();
                        Interlocked.Decrement(ref _aoiPendingFrameCount);
                    }
                };

                System.Windows.Threading.Dispatcher dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                {
                    throw new InvalidOperationException("AOI 界面调度器已停止，无法接收生产帧");
                }

                dispatcher.BeginInvoke(processFrame);
                ownershipTransferred = true;
            }
            catch (Exception ex)
            {
                writeLog($"[AOI] 入队异常(C{cameraId}) FrameId={args?.FrameId} {ex}", true);
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    ownedFrame?.Dispose();
                    Interlocked.Decrement(ref _aoiPendingFrameCount);
                }
            }
        }

        /// <summary>
        /// 把触发帧排到 UI 线程显示，随后后台保存原图；只有 SaveImage 正常完成后才置拍照完成标志。
        /// 入队或保存失败时帧由收尾任务释放，既有拍照等待超时判定沿用现有流程。
        /// </summary>
        /// <param name="cameraId">拍照留底相机序号 1 至 3。</param>
        /// <param name="args">相机交接帧与原始尺寸。</param>
        /// <param name="displayWindow">当前相机的留底预览窗口。</param>
        private void EnqueuePhotoArchiveFrame(int cameraId, MyEventArgs args, HWindow displayWindow)
        {
            HObject ownedFrame = args?.Image;
            int frameHeight = args?.Height ?? 0;
            int frameWidth = args?.Width ?? 0;
            Productinfo productInfo = DataModel.Processmodel.TakePhotoTestModel.Productinfo;
            string sn = productInfo?.SN;
            string workOrderCode = productInfo?.WOCODE;
            string partNoId = productInfo?.PartNOID;
            try
            {
                System.Windows.Threading.Dispatcher dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                {
                    throw new InvalidOperationException("拍照留底界面调度器已停止");
                }
                var completion = new TaskCompletionSource<bool>();
                var operation = dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        OnReceiveProcess(displayWindow, ownedFrame, frameHeight, frameWidth, cameraId);
                        Task saveTask = Task.Run(() => SaveImage(
                            ownedFrame, sn, workOrderCode, partNoId, "拍照留底", cameraId, "OK"));
                        saveTask.ContinueWith(task =>
                        {
                            try
                            {
                                if (task.IsFaulted)
                                {
                                    Exception saveError = task.Exception?.GetBaseException()
                                        ?? new IOException("拍照留底后台存图失败");
                                    writeLog($"[拍照留底] C{cameraId} SN={sn} 存图失败：{saveError}", true);
                                    completion.TrySetException(saveError);
                                    return;
                                }

                                if (task.IsCanceled)
                                {
                                    completion.TrySetCanceled();
                                    return;
                                }

                                SetPhotoArchiveFinished(cameraId);
                                completion.TrySetResult(true);
                            }
                            finally
                            {
                                ownedFrame?.Dispose();
                            }
                        }, TaskScheduler.Default);
                    }
                    catch (Exception ex)
                    {
                        writeLog($"[拍照留底] C{cameraId} FrameId={args?.FrameId} 显示或留底失败：{ex}", true);
                        completion.TrySetException(ex);
                        ownedFrame?.Dispose();
                    }
                }));
                _ = completion.Task.ContinueWith(task =>
                {
                    if (task.IsFaulted)
                    {
                        writeLog($"[拍照留底] C{cameraId} 任务失败：{task.Exception?.GetBaseException()}", true);
                    }
                    else if (task.IsCanceled)
                    {
                        writeLog($"[拍照留底] C{cameraId} 任务取消，拍照完成标志保持原状态", true);
                    }
                }, TaskScheduler.Default);
                _ = operation.Task.ContinueWith(task =>
                {
                    if (task.IsCanceled || task.IsFaulted)
                    {
                        writeLog($"[拍照留底] C{cameraId} Dispatcher 未执行，完成标志保持原状态");
                    }
                }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                ownedFrame?.Dispose();
                writeLog($"[拍照留底] C{cameraId} 入队失败：{ex}", true);
            }
        }

        private void SetPhotoArchiveFinished(int cameraId)
        {
            switch (cameraId)
            {
                case 1: DataModel.Settingmodel.camedata1.CameraModel.finished = true; break;
                case 2: DataModel.Settingmodel.camedata2.CameraModel.finished = true; break;
                case 3: DataModel.Settingmodel.camedata3.CameraModel.finished = true; break;
            }
        }

        #region 相机初始化
        public void InitCamera()
        {
            if (IsDualYElectricalTestDeployment())
            {
                writeLog("[双Y电测] 部署模式跳过相机硬件初始化");
                return;
            }

            DataModel.Settingmodel.camedata1.init1($"{Environment.CurrentDirectory}\\配置\\相机配置1.xml");
            DataModel.Settingmodel.camedata2.init1($"{Environment.CurrentDirectory}\\配置\\相机配置2.xml");
            DataModel.Settingmodel.camedata3.init1($"{Environment.CurrentDirectory}\\配置\\相机配置3.xml");
            DataModel.Settingmodel.camedata4.init1($"{Environment.CurrentDirectory}\\配置\\相机配置4.xml");
            DataModel.Settingmodel.camedata5.init1($"{Environment.CurrentDirectory}\\配置\\相机配置5.xml");

            DataModel.Settingmodel.camedata1.CameraModel.camera.ErrorReceived += OnCameraErrorReceive;
            DataModel.Settingmodel.camedata2.CameraModel.camera.ErrorReceived += OnCameraErrorReceive;
            DataModel.Settingmodel.camedata3.CameraModel.camera.ErrorReceived += OnCameraErrorReceive;
            DataModel.Settingmodel.camedata4.CameraModel.camera.ErrorReceived += OnCameraErrorReceive;
            DataModel.Settingmodel.camedata5.CameraModel.camera.ErrorReceived += OnCameraErrorReceive;

            DataModel.Settingmodel.camedata1.init2();
            DataModel.Settingmodel.camedata2.init2();
            DataModel.Settingmodel.camedata3.init2();
            DataModel.Settingmodel.camedata4.init2();
            DataModel.Settingmodel.camedata5.init2();

            start();
        }

        public void CloseCamera()
        {
            DataModel.Settingmodel.camedata1.closing($"{Environment.CurrentDirectory}\\配置\\相机配置1.xml");
            DataModel.Settingmodel.camedata2.closing($"{Environment.CurrentDirectory}\\配置\\相机配置2.xml");
            DataModel.Settingmodel.camedata3.closing($"{Environment.CurrentDirectory}\\配置\\相机配置3.xml");
            DataModel.Settingmodel.camedata4.closing($"{Environment.CurrentDirectory}\\配置\\相机配置4.xml");
            DataModel.Settingmodel.camedata5.closing($"{Environment.CurrentDirectory}\\配置\\相机配置5.xml");
        }

        #endregion

        #region 拍照留底
        /// <summary>
        /// 初始化拍照留底和AOI检测的相机事件订阅。
        /// </summary>
        /// <remarks>
        /// 订阅5个相机的图像接收事件：
        /// - 相机1-3：拍照留底工位使用，图像保存成功后设置完成标志
        /// - 相机4：AOI外观检测工位使用，接收到图像后进行视觉识别
        /// - 相机5：预留相机（如有需要）
        /// 
        /// 调用时机：
        /// - 系统初始化时调用一次，建立相机与事件处理函数的绑定关系
        /// </remarks>
        public void start()
        {
            DataModel.Settingmodel.camedata1.CameraModel.camera.ImageReceived += OnCamera1Receive;
            DataModel.Settingmodel.camedata2.CameraModel.camera.ImageReceived += OnCamera2Receive;
            DataModel.Settingmodel.camedata3.CameraModel.camera.ImageReceived += OnCamera3Receive;
            DataModel.Settingmodel.camedata4.CameraModel.camera.ImageReceived += OnCamera4Receive;
            DataModel.Settingmodel.camedata5.CameraModel.camera.ImageReceived += OnCamera5Receive;
        }

        /// <summary>将相机错误提示先写入通用日志，再显示弹窗，供现场按序列号核对相机诊断文件。</summary>
        /// <param name="sender">产生错误提示的相机。</param>
        /// <param name="e">相机序列号及 SDK 错误信息。</param>
        private void OnCameraErrorReceive(object sender, EventArgs e)
        {
            try
            {
                Camera.ErrorEventArgs errorEventArgs = e as Camera.ErrorEventArgs;
                writeLog($"相机->视觉:相机提示 CameraID={errorEventArgs.CameraID} Error={errorEventArgs.Error}", false);
                NoticeBox.Show($"{errorEventArgs.Error}", $"相机错误-{errorEventArgs.CameraID}", MessageBoxIcon.Error, true, 10000);
            }
            catch (Exception ex)
            {
                writeLog($"相机->视觉:错误提示处理异常 {ex}", false);
            }
        }

        private void OnCamera1Receive(object sender, EventArgs e)
        {
            try
            {
                LogCameraReceiveThrottled(1, onlyWhenExpectingShot: true);
                EnqueuePhotoArchiveFrame(1, e as MyEventArgs, DataModel.Settingmodel.HWindow1);
            }
            catch (Exception ex)
            {
                writeLog($"[拍照留底] C1 入队异常：{ex}", true);
            }
        }

        private void OnCamera2Receive(object sender, EventArgs e)
        {
            try
            {
                LogCameraReceiveThrottled(2, onlyWhenExpectingShot: true);
                EnqueuePhotoArchiveFrame(2, e as MyEventArgs, DataModel.Settingmodel.HWindow2);
            }
            catch (Exception ex)
            {
                writeLog($"[拍照留底] C2 入队异常：{ex}", true);
            }
        }

        /// <summary>
        /// 相机3图像接收事件处理函数（拍照留底工位）。
        /// 帧所有权由相机回调交接，UI 任务显示、留底完成后释放同一帧；
        /// 显示转换图单独释放，不再释放调用方原图，也不再每帧强制 GC。
        /// </summary>
        private void OnCamera3Receive(object sender, EventArgs e)
        {
            try
            {
                LogCameraReceiveThrottled(3, onlyWhenExpectingShot: true);
                EnqueuePhotoArchiveFrame(3, e as MyEventArgs, DataModel.Settingmodel.HWindow3);
            }
            catch (Exception ex)
            {
                writeLog($"[拍照留底] C3 入队异常：{ex}", true);
            }
        }


        /// <summary>接收 C4 的 AOI 图像，记录收图上下文和界面排队耗时后交给检测流程。</summary>
        /// <param name="sender">C4 相机实例。</param>
        /// <param name="e">图像及收帧时的诊断上下文。</param>
        private void OnCamera4Receive(object sender, EventArgs e)
        {
            try
            {
                LogCameraReceiveThrottled(4, onlyWhenExpectingShot: false);
                MyEventArgs myEventArgs = e as MyEventArgs;
                Stopwatch queueWatch = Stopwatch.StartNew();
                writeLog($"相机->视觉:AOI图像入队(C4) {myEventArgs?.DiagnosticContext}", false);
                EnqueueAoiFrame(4, myEventArgs, queueWatch);
            }
            catch (Exception ex)
            {
                (e as MyEventArgs)?.Image?.Dispose();
                writeLog($"相机->视觉:AOI图像入队异常(C4) {(e as MyEventArgs)?.DiagnosticContext} Exception={ex}", false);
            }
        }

        /// <summary>接收 C5 的 AOI 图像，记录收图上下文和界面排队耗时后交给检测流程。</summary>
        /// <param name="sender">C5 相机实例。</param>
        /// <param name="e">图像及收帧时的诊断上下文。</param>
        private void OnCamera5Receive(object sender, EventArgs e)
        {
            try
            {
                LogCameraReceiveThrottled(5, onlyWhenExpectingShot: false);
                MyEventArgs myEventArgs = e as MyEventArgs;
                Stopwatch queueWatch = Stopwatch.StartNew();
                writeLog($"相机->视觉:AOI图像入队(C5) {myEventArgs?.DiagnosticContext}", false);
                EnqueueAoiFrame(5, myEventArgs, queueWatch);
            }
            catch (Exception ex)
            {
                (e as MyEventArgs)?.Image?.Dispose();
                writeLog($"相机->视觉:AOI图像入队异常(C5) {(e as MyEventArgs)?.DiagnosticContext} Exception={ex}", false);
            }
        }


        /// <summary>
        /// 处理相机接收到的图像并显示到指定窗口（拍照留底工位）。
        /// </summary>
        /// <param name="hwindow">Halcon显示窗口对象</param>
        /// <param name="Image">相机采集的图像对象（HObject）</param>
        /// <param name="H">图像高度（像素）</param>
        /// <param name="W">图像宽度（像素）</param>
        /// <param name="Index">相机编号（1-5）</param>
        /// <remarks>
        /// 所有权：只显示、不释放调用方传入的 Image；留底由 EnqueuePhotoArchiveFrame
        /// 在 SaveImage 之后统一释放。单通道显示所需的 Compose3 转换图作为本方法局部对象，
        /// DispObj 后立即在 finally 释放，不再误释放调用方原图。
        /// </remarks>
        public void OnReceiveProcess(HWindow hwindow, HObject Image, int H, int W, int Index)
        {
            HObject displayImage = Image;
            HObject convertedImage = null;
            try
            {
                HOperatorSet.CountChannels(Image, out var channels);
                if (channels == 1)
                {
                    HOperatorSet.Compose3(Image, Image, Image, out convertedImage);
                    displayImage = convertedImage;
                }
                hwindow.ClearWindow();
                hwindow.DispObj(displayImage);
            }
            finally
            {
                convertedImage?.Dispose();
            }
        }

        /// <summary>
        /// AOI外观检测工位的图像接收和视觉识别处理（相机4）。
        /// </summary>
        /// <param name="Image">相机采集的图像对象（HObject）</param>
        /// <param name="H">图像高度（像素）</param>
        /// <param name="W">图像宽度（像素）</param>
        /// <remarks>
        /// 处理流程：
        /// 1. 图像预处理：单通道转三通道，显示到AOI窗口
        /// 2. 遍历所有配置的视觉工具（Tools），执行对应的检测算法：
        ///    - 二维码识别：读取二维码并可选上报给扫码汇报软件
        ///    - 模板匹配：检测产品位置、角度偏移是否在允许范围内
        ///    - 面积检测：计算区域面积是否在阈值范围内
        ///    - 尺寸测量：测量产品尺寸是否符合规格
        /// 3. 根据保存开关在当前线程准备原图副本和成品标注图，保存路径沿用既有 OK/NG/点检目录
        /// 4. 综合判断所有工具的结果：
        ///    - 全部OK → 状态=OK
        ///    - 有NG2（缺件/测量失败）→ 状态=NG2
        ///    - 有NG（不合格）→ 状态=NG
        /// 5. 更新数据库中的外观检测结果（UpdateTakePhoto2）
        /// 6. 将本帧图片交给后台编码写盘，再按本指令最后一个启用 SendStatus 的判定工具配置回包一次
        /// 
        /// 调用时机：
        /// - 相机4（AOI工位）接收到图像后自动触发
        /// - 在 OnCamera4Receive() 事件处理函数中调用
        /// 
        /// 注意：
        /// - 此方法包含复杂的视觉算法，执行时间较长（通常几百毫秒）
        /// - 需要在UI线程中执行，以便更新界面显示
        /// - 存图交给后台有序批次，UI 线程不等待磁盘写入；尺寸测量落盘复测仍在判定前完成
        /// </remarks>
        /// <summary>
        /// 按收帧快照的指令与产品 SN 执行一帧 AOI；直接调用兼容既有当前上下文默认值。
        /// 归档上下文只用于帧日志和图片归档，判定及回包沿用现有工具与 PLC 流程。
        /// </summary>
        /// <param name="Image">当前 AOI 帧；所有权由调用方持有并在 UI 任务结束后释放。</param>
        /// <param name="H">相机帧高，单位 px。</param>
        /// <param name="W">相机帧宽，单位 px。</param>
        /// <param name="receivedCommand">收帧时锁定的拍照指令，null 时读当前指令。</param>
        /// <param name="receivedProductSn">收帧时锁定的产品 SN，null 时读当前产品。</param>
        public void OnReceiveProcessAOI(HObject Image, int H, int W, string receivedCommand = null, string receivedProductSn = null)
        {
            if (Image == null)
            {
                return;
            }

            // 发布候选统一在本帧入口且早于任何工具检测切换：下一帧 AOI 使用已发布新模型；失败保留旧版。
            ApplyPendingAoiPublishedModels();
            if (_aoiImageSavingStopped)
            {
                return;
            }

            var frameWatch = Stopwatch.StartNew();
            var imageBatch = new AoiImageSaveBatch
            {
                Command = receivedCommand ?? DataModel.FaraVisionDataModel.Processmodel.RCMD,
                ProductSn = receivedProductSn ?? DataModel.Processmodel.TakePhotoTestMode2?.Productinfo?.SN
            };
            string frameCommand = imageBatch.Command;
            string frameProductSn = imageBatch.ProductSn;
            HObject convertedImage = null;
            try
            {
                #region 图片接收
                //Image
                HOperatorSet.CountChannels(Image, out var channels);
                if (channels == 1)
                {
                    HOperatorSet.Compose3(Image, Image, Image, out var multiChannelImage);
                    Image = multiChannelImage;
                    convertedImage = multiChannelImage;
                }

                HWindow hwindow = DataModel.FaraVisionDataModel.Settingmodel.HWindow;
                // 积压时仅合并显示刷新，检测与留底仍逐帧执行，不改变回包/报工顺序。
                int pendingFrames = Interlocked.CompareExchange(ref _aoiPendingFrameCount, 0, 0);
                if (pendingFrames <= AoiQueueBacklogThreshold)
                {
                    hwindow.ClearWindow();
                    hwindow.DispObj(Image);
                }
                else
                {
                    bool shouldLogMerge;
                    lock (_cameraReceiveLogLock)
                    {
                        shouldLogMerge = (DateTime.UtcNow - _lastAoiDisplayMergeLogUtc).TotalMilliseconds >= AoiQueueLogIntervalMs;
                        if (shouldLogMerge)
                        {
                            _lastAoiDisplayMergeLogUtc = DateTime.UtcNow;
                        }
                    }
                    if (shouldLogMerge)
                    {
                        writePerfLog("CAMERA", "AOI_DISPLAY_MERGED", "AOI队列积压，仅合并显示刷新并保留逐帧检测", null, $"PendingFrames={pendingFrames} Command={frameCommand}");
                    }
                }
                ResetLocatorCorrectionState();
                string currentRcmd = imageBatch.Command;
                int judgingToolCount = DataModel.FaraVisionDataModel.Processmodel.Tools.Count(t => t.Command == currentRcmd && IsJudgingTool(t));
                int lastCurrentCommandToolIndex = DataModel.FaraVisionDataModel.Processmodel.Tools
                    .Select((t, index) => new { Tool = t, Index = index })
                    .Where(t => t.Tool.Command == currentRcmd)
                    .Select(t => t.Index)
                    .DefaultIfEmpty(-1)
                    .Max();
                if (judgingToolCount == 0)
                {
                    string rcmd = currentRcmd;
                    writeLog($"[AOI] 指令{rcmd}未配置参与产品判定的外观工具", true);

                    DateTime dt = DateTime.Now;
                    bool aoiOverallResult = updatetakephoto2(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN, false, dt);
                    WriteAoiJudgementTraceLog(rcmd, 0, 0, 0, 0, 0, 2, aoiOverallResult);
                    bool updateAoiDbOk = sqlite.UpdateTakePhoto2(
                        DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                        DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                        DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                        aoiOverallResult);
                    if (!updateAoiDbOk)
                    {
                        writeLog($"[AOI] 写入数据库TAKEPHOTO2失败：WOCODE={DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE}, PartNOID={DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID}, SN={DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN}, 结果=NG", true);
                    }

                    SendMsgRobot("NG");
                    return;
                }

                for (int i = 0; i < DataModel.FaraVisionDataModel.Processmodel.Tools.Count; i++)
                {
                    if (DataModel.FaraVisionDataModel.Processmodel.Tools[i].Command == currentRcmd)
                    {
                        Stopwatch stopwatch = new Stopwatch();
                        stopwatch.Start();

                        if (i == 0)
                        {
                            DataModel.FaraVisionDataModel.Processmodel.Status = ToolStatus.识别中;
                        }
                        DataModel.FaraVisionDataModel.Processmodel.ToolIndex = i + 1;
                        ToolModel tool = DataModel.FaraVisionDataModel.Processmodel.Tools[i];
                        string templateMatchTraceDetail = string.Empty;
                        Bitmap bmp = null;
                        HObject dst = null;
                        try
                        {
                            dst = GetReducedImage(DataModel.FaraVisionDataModel.Settingmodel.ImageSize, DataModel.FaraVisionDataModel.Settingmodel.ImageSize, Image);
                            Hobject2Bitmap.HobjectToBitmap24(dst, out bmp);
                            // 修复GDI句柄泄漏：GetHbitmap()创建的句柄需要手动释放
                            IntPtr hBitmap = bmp.GetHbitmap();
                            try
                            {
                                tool.CurrentBitmapSource = null;
                                tool.CurrentBitmapSource = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            }
                            finally
                            {
                                DeleteObject(hBitmap); // 释放GDI句柄
                            }
                        }
                        catch (Exception e)
                        {
                            writePerfLog("AOI", "TOOL_THUMBNAIL", "工具缩略图准备失败，不影响检测与归档", null, $"Tool{tool.Index} {e.Message}");
                        }
                        finally
                        {
                            bmp?.Dispose();
                            dst?.Dispose();
                        }



                        //Bitmap bmp;
                        //try
                        //{
                        //    Hobject2Bitmap.HobjectToBitmap24(Image, out bmp);

                        //    using (Bitmap bmp1 = GetReducedImage(DataModel.Settingmodel.ImageSize, DataModel.Settingmodel.ImageSize, bmp))
                        //    {
                        //        tool.CurrentBitmapSource = null;
                        //        tool.CurrentBitmapSource = Imaging.CreateBitmapSourceFromHBitmap(bmp1.GetHbitmap(), IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        //    }
                        //    bmp.Dispose();
                        //}
                        //catch (Exception ex)
                        //{

                        //}


                        ClearTool(tool);
                        tool.ToolStatus = ToolStatus.识别中;
                        if (tool.TestMode == TestModes.模板匹配 || tool.TestMode == TestModes.模板定位)
                        {
                            EnsureShapeModelLoaded(tool, "执行前加载");
                        }
                        try
                        {
                            if (tool.TestMode == TestModes.二维码)
                            {
                                #region 读取二维码
                                List<Reg.Barcode> barcodelist = null;

                                try
                                {
                                    barcodelist = tool.Reg.ReadBarcode(Image, 1, tool.BarCodeROI.Row1, tool.BarCodeROI.Col1, tool.BarCodeROI.Row2, tool.BarCodeROI.Col2, true);
                                    if (barcodelist.Count > 0)
                                    {
                                        tool.BarcodeStr = barcodelist[0].codestr;
                                        //  NoticeBox.Show(barcodelist[0].codestr, "二维码读取成功", MessageBoxIcon.Success, true, 5000);
                                        //if (tool.SendBarcodeData)
                                        //{
                                        //    SendMsgSoft(tool.BarcodeStr);
                                        //}
                                        writeLog($"二维码读取成功:{barcodelist[0].codestr}");

                                        if (tool.MPMode)
                                        {
                                            DataModel.FaraVisionDataModel.Processmodel.Barcodes += barcodelist[0].codestr + ";";
                                        }
                                        if (tool.SendBarcode)
                                        {
                                            tool.ToolStatus = ToolStatus.等待中;

                                            if (DataModel.FaraVisionDataModel.Settingmodel.TcpClientH.Connect(DataModel.FaraVisionDataModel.Settingmodel.BarcodeReporter.RemoteIP, DataModel.FaraVisionDataModel.Settingmodel.BarcodeReporter.RemotePort))
                                            {

                                                DataModel.FaraVisionDataModel.Settingmodel.TcpClientH.SendMsg($"{DataModel.FaraVisionDataModel.Processmodel.Scannerstr};{DataModel.FaraVisionDataModel.Processmodel.Barcodes}{tool.FinishedCode}\r\n");
                                                string s = DataModel.FaraVisionDataModel.Settingmodel.TcpClientH.ReceiveMsg(10000);
                                                s = s.Replace("\r", "").Replace("\n", "");
                                                if (!string.IsNullOrEmpty(s))
                                                {
                                                    App.Current.Dispatcher.BeginInvoke(new Action(() =>
                                                    {
                                                        DataModel.FaraVisionDataModel.Processmodel.SNList.Add(s);
                                                    }));
                                                    tool.ToolStatus = ToolStatus.OK;
                                                    writeLog($"扫码汇报软件返回成品编号:{s}");
                                                    DataModel.FaraVisionDataModel.Processmodel.Barcodes = string.Empty;


                                                }
                                                else
                                                {
                                                    tool.ToolStatus = ToolStatus.NG2;
                                                    writeLog($"扫码汇报软件返回为空");

                                                }

                                                DataModel.FaraVisionDataModel.Settingmodel.TcpClientH.DisConnect();
                                            }
                                            else
                                            {
                                                tool.ToolStatus = ToolStatus.NG2;
                                                writeLog($"连接扫码汇报软件NG2");
                                            }


                                        }
                                        else
                                        {
                                            tool.ToolStatus = ToolStatus.OK;
                                        }



                                        //#region 发送二维码给上位机设备
                                        //DataModel.Settingmodel.TcpServerSoft.SendMessage(tool.BarcodeStr);
                                        //Thread.Sleep(tool.Delaytimes);
                                        //string s = DataModel.Settingmodel.TcpServerSoft.GetMsg();

                                        //writeLog($"二维码校验返回错误:{s}");

                                        //if (string.IsNullOrEmpty(s) || s != "OK")
                                        //{

                                        //}
                                        //else
                                        //{

                                        //}

                                        //if (!string.IsNullOrEmpty(tool.FinishedCode))
                                        //{
                                        //    DataModel.Settingmodel.TcpServerSoft.SendMessage(tool.FinishedCode);
                                        //    Thread.Sleep(tool.Delaytimes);
                                        //    string sn = DataModel.Settingmodel.TcpServerSoft.GetMsg();
                                        //    if (!string.IsNullOrEmpty(sn))
                                        //    {
                                        //        App.Current.Dispatcher.BeginInvoke(new Action(() =>
                                        //        {
                                        //            DataModel.Processmodel.SNList.Add(sn);
                                        //        }));
                                        //    }
                                        //}

                                        //#endregion


                                    }
                                    else
                                    {
                                        tool.BarcodeStr = string.Empty;
                                        writeLog($"二维码读取失败:{barcodelist[0].codestr}");
                                        tool.ToolStatus = ToolStatus.NG;

                                    }
                                }
                                catch
                                {
                                    ;
                                }

                                #endregion
                            }
                            else if (tool.TestMode == TestModes.模板定位)
                            {
                                #region 模板定位（辅助）
                                try
                                {
                                    string locatorTraceDetail;
                                    ProcessTemplateLocatorTool(tool, Image, out locatorTraceDetail);
                                    WriteLocatorCorrectionTraceLog(
                                        "定位",
                                        tool,
                                        ResolveAoiProductInfo(tool),
                                        locatorTraceDetail,
                                        FormatRoiForLog(tool.PositionROI),
                                        string.Empty,
                                        false);
                                }
                                catch (Exception ex)
                                {
                                    tool.ToolStatus = ToolStatus.定位未生效;
                                    WriteLocatorCorrectionTraceLog(
                                        "定位",
                                        tool,
                                        ResolveAoiProductInfo(tool),
                                        ex.Message,
                                        FormatRoiForLog(tool.PositionROI),
                                        string.Empty,
                                        false);
                                    writeLog($"模板定位异常: {ex.Message}", false);
                                }
                                #endregion
                            }
                            else if (tool.TestMode == TestModes.模板匹配)
                            {
                                #region 读取位置
                                /// NG  未安装好  NG2:缺少配件  OK:合格              

                                try
                                {
                                    if (!tool.ShapeMatch.ModelLoaded)
                                    {
                                        tool.ToolStatus = ToolStatus.NG2;
                                        templateMatchTraceDetail = "形状模型未加载，已跳过 FindShapeModel";
                                    }
                                    else
                                    {
                                        ShapeMatch.Result shapmatchresult = new ShapeMatch.Result();
                                        tool.ShapeMatch.BasicData.matchcenter_X = tool.InitX;
                                        tool.ShapeMatch.BasicData.matchcenter_Y = tool.InitY;
                                        tool.ShapeMatch.BasicData.matchcenterX_Basic = tool.InitX;
                                        tool.ShapeMatch.BasicData.matchcenterY_Basic = tool.InitY;
                                        tool.ShapeMatch.BasicData.productcenter_X = tool.InitX;
                                        tool.ShapeMatch.BasicData.productcenter_Y = tool.InitY;
                                        if (!tool.TryValidateShapeMatchParameters(out string parameterError))
                                        {
                                            throw new InvalidOperationException($"模板匹配参数无效：{parameterError}");
                                        }
                                        ShapeMatch.GetFindShapeModelAngles(tool.AllowAngleDelta, out double angleStartDeg, out double angleExtentDeg);
                                        shapmatchresult = tool.ShapeMatch.Match(
                                            Image,
                                            1,
                                            tool.PositionROI.Row1,
                                            tool.PositionROI.Col1,
                                            tool.PositionROI.Row2,
                                            tool.PositionROI.Col2,
                                            angleStartDeg,
                                            angleExtentDeg,
                                            true,
                                            tool.CandidateMinScore);

                                        if (!shapmatchresult.IsSuccess)
                                        {
                                            tool.ToolStatus = ToolStatus.NG2;
                                            templateMatchTraceDetail = string.IsNullOrEmpty(shapmatchresult.ErrorInfo)
                                                ? "Match返回失败"
                                                : shapmatchresult.ErrorInfo;
                                        }
                                        else
                                        {
                                            var Result_Data = tool.ShapeMatch.Analysis_Result(shapmatchresult);
                                            if (Result_Data != null)
                                            {
                                                tool.ActualX = Result_Data.X_actual;
                                                tool.ActualY = Result_Data.Y_actual;
                                                tool.ActualAngle = (Result_Data.angle / Math.PI * 180.0);
                                                tool.ActualScore = Result_Data.score;
                                                tool.DeltaX = Result_Data.deltaX_actual * tool.K / 1000;
                                                tool.DeltaY = Result_Data.deltaY_actual * tool.K / 1000;


                                                if (tool.ActualScore >= tool.MinScore)
                                                {
                                                    if (Math.Abs(tool.DeltaX) < tool.Allow_X_Delta &&
                                                        Math.Abs(tool.DeltaY) < tool.Allow_Y_Delta &&
                                                        Math.Abs(tool.ActualAngle) <= tool.AllowAngleDelta
                                                        )
                                                    {
                                                        tool.ToolStatus = ToolStatus.OK;
                                                        templateMatchTraceDetail = "偏差在允许范围内";
                                                    }
                                                    else
                                                    {
                                                        tool.ToolStatus = ToolStatus.NG;
                                                        templateMatchTraceDetail = "位置或角度超差";
                                                    }

                                                }
                                                else
                                                {
                                                    tool.ToolStatus = ToolStatus.NG2;
                                                    templateMatchTraceDetail = $"匹配分值低于合格下限({tool.ActualScore:F3} < {tool.MinScore:F3})";
                                                }

                                            }
                                            else
                                            {
                                                tool.ToolStatus = ToolStatus.NG2;
                                                tool.ActualScore = 0;
                                                templateMatchTraceDetail = string.IsNullOrEmpty(shapmatchresult.ErrorInfo)
                                                    ? "未找到匹配目标"
                                                    : shapmatchresult.ErrorInfo;
                                            }
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    tool.ToolStatus = ToolStatus.NG2;
                                    templateMatchTraceDetail = ex.Message;
                                    writeLog($"模板匹配异常: {ex.Message}", false);
                                }


                                #endregion
                            }
                            else if (tool.TestMode == TestModes.面积)
                            {
                                #region 读取面积

                                bool correctionApplied = false;
                                string correctionDetail = string.Empty;
                                ROI effectiveDimensionRoi = tool.DimensionROI;
                                if (ShouldApplyLocatorCorrectionForTool(tool))
                                {
                                    effectiveDimensionRoi = ResolveEffectiveRoi(tool.DimensionROI, out correctionApplied, out correctionDetail);
                                }

                                int Areaint = CoculateDimension(Image, tool, hwindow, false, effectiveDimensionRoi);
                                tool.ActualDimension = Areaint;

                                if (Areaint >= tool.MinDimension && Areaint <= tool.MaxDimension)
                                {
                                    tool.ToolStatus = ToolStatus.OK;
                                }
                                else
                                {
                                    tool.ToolStatus = ToolStatus.NG;
                                }

                                if (DataModel.FaraVisionDataModel.Processmodel.LocatorCorrection.FollowEnabled)
                                {
                                    WriteLocatorCorrectionTraceLog(
                                        "ROI矫正",
                                        tool,
                                        ResolveAoiProductInfo(tool),
                                        correctionDetail,
                                        FormatRoiForLog(tool.DimensionROI),
                                        FormatRoiForLog(effectiveDimensionRoi),
                                        correctionApplied);
                                }

                                #endregion
                            }
                            else if (tool.TestMode == TestModes.尺寸测量)
                            {
                                #region 尺寸测量

                                try
                                {
                                    ClearDimensionRemeasureTrace(tool);

                                    bool correctionApplied = false;
                                    string correctionDetail = string.Empty;
                                    ROI effectiveRoi1 = tool.MeasureObject1ROI;
                                    ROI effectiveRoi2 = tool.MeasureObject2ROI;
                                    if (ShouldApplyLocatorCorrectionForTool(tool))
                                    {
                                        effectiveRoi1 = ResolveEffectiveRoi(tool.MeasureObject1ROI, out correctionApplied, out correctionDetail);
                                        bool correctionApplied2;
                                        string correctionDetail2;
                                        effectiveRoi2 = ResolveEffectiveRoi(tool.MeasureObject2ROI, out correctionApplied2, out correctionDetail2);
                                        correctionApplied = correctionApplied || correctionApplied2;
                                        if (!string.IsNullOrEmpty(correctionDetail2))
                                        {
                                            correctionDetail = string.IsNullOrEmpty(correctionDetail)
                                                ? correctionDetail2
                                                : $"{correctionDetail};{correctionDetail2}";
                                        }
                                    }

                                    // AOI 流程在接收图像时已经清空窗口并显示当前图像；
                                    // 尺寸测量这里只叠加完整测量层，避免找边预览覆盖测距结果。
                                    double measureValue = MeasureDimension(Image, tool, hwindow, true, false, effectiveRoi1, effectiveRoi2);
                                    tool.ActualMeasureValue = measureValue;

                                    if (tool.LastRawMeasureValue >= 0 && measureValue >= tool.MinMeasureValue && measureValue <= tool.MaxMeasureValue)
                                    {
                                        tool.ToolStatus = ToolStatus.OK;
                                    }
                                    else if (tool.LastRawMeasureValue < 0)
                                    {
                                        tool.ToolStatus = ToolStatus.NG2; // 测量失败
                                    }
                                    else
                                    {
                                        tool.ToolStatus = ToolStatus.NG; // 测量值超出范围
                                    }

                                    if (DataModel.FaraVisionDataModel.Processmodel.LocatorCorrection.FollowEnabled)
                                    {
                                        WriteLocatorCorrectionTraceLog(
                                            "ROI矫正",
                                            tool,
                                            ResolveAoiProductInfo(tool),
                                            correctionDetail,
                                            $"ROI1={FormatRoiForLog(tool.MeasureObject1ROI)}|ROI2={FormatRoiForLog(tool.MeasureObject2ROI)}",
                                            $"ROI1={FormatRoiForLog(effectiveRoi1)}|ROI2={FormatRoiForLog(effectiveRoi2)}",
                                            correctionApplied);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    tool.ToolStatus = ToolStatus.NG2;
                                    // 明确失败态测量值，避免保留上一次/初始值导致误判
                                    tool.ActualMeasureValue = -1;
                                    tool.LastMeasurePixelValue = -1;
                                    tool.LastRawMeasureValue = -1;
                                    writeLog($"尺寸测量失败: {ex.Message}", false);

                                    if (IsDimensionEdgeDetectFailure(ex))
                                    {
                                        TryRemeasureDimensionFromSavedNgImage(Image, tool, hwindow, ex);
                                    }
                                }

                                #endregion
                            }
                            else if (tool.TestMode == TestModes.直线检测)
                            {
                                #region 直线检测

                                try
                                {
                                    var lineResult = DetectLinePresence(Image, tool, hwindow, true);
                                    if (lineResult.DetectFailed)
                                    {
                                        tool.ToolStatus = ToolStatus.NG2;
                                        tool.LastLineDetectFailReason = lineResult.FailReason;
                                        writeLog($"直线检测失败[{tool.Name}]: {lineResult.FailReason}", false);
                                    }
                                    else if (lineResult.JudgementOk)
                                    {
                                        tool.ToolStatus = ToolStatus.OK;
                                        writeLog(
                                            $"直线检测OK[{tool.Name}]: 角度偏差={lineResult.AngleDeviation:F2}°, 命中率={lineResult.EdgeHitRatio:P0}, 分数={lineResult.FitScore:F2}",
                                            false);
                                    }
                                    else
                                    {
                                        tool.ToolStatus = ToolStatus.NG;
                                        tool.LastLineDetectFailReason = lineResult.FailReason;
                                        writeLog(
                                            $"直线检测NG[{tool.Name}]: {lineResult.FailReason}, 角度偏差={lineResult.AngleDeviation:F2}°, 命中率={lineResult.EdgeHitRatio:P0}",
                                            false);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    tool.ToolStatus = ToolStatus.NG2;
                                    tool.LastLineDetectFailReason = ex.Message;
                                    writeLog($"直线检测异常[{tool.Name}]: {ex.Message}", false);
                                }

                                #endregion
                            }
                        }
                        catch {; }

                        writeLog($"视觉->视觉:计算完成", false);
                        string s1 = $"{DataModel.FaraVisionDataModel.Processmodel.Tools[i].Name}:识别耗时:{stopwatch.ElapsedMilliseconds}ms";
                        Save_record(s1);
                        stopwatch.Restart();

                        #region 保存结果到数据库和更新状态
                        if (i == lastCurrentCommandToolIndex)
                        {
                            int status = -1;
                            string rcmd = currentRcmd;
                            int c = DataModel.FaraVisionDataModel.Processmodel.Tools.Count(t => t.Command == rcmd && IsJudgingTool(t));

                            var ok = (from ToolModel in DataModel.FaraVisionDataModel.Processmodel.Tools
                                      where ToolModel.Command == rcmd && ToolModel.ToolStatus == ToolStatus.OK && IsJudgingTool(ToolModel)
                                      select ToolModel);
                            var NG1 = (from ToolModel in DataModel.FaraVisionDataModel.Processmodel.Tools
                                       where ToolModel.Command == rcmd && ToolModel.ToolStatus == ToolStatus.NG && IsJudgingTool(ToolModel)
                                       select ToolModel);
                            var NG2 = (from ToolModel in DataModel.FaraVisionDataModel.Processmodel.Tools
                                       where ToolModel.Command == rcmd && ToolModel.ToolStatus == ToolStatus.NG2 && IsJudgingTool(ToolModel)
                                       select ToolModel);
                            var wait = (from ToolModel in DataModel.FaraVisionDataModel.Processmodel.Tools
                                        where ToolModel.Command == rcmd
                                              && IsJudgingTool(ToolModel)
                                              && (ToolModel.ToolStatus == ToolStatus.等待中 || ToolModel.ToolStatus == ToolStatus.识别中)
                                        select ToolModel);

                            if (ok.Count() == c)
                            {
                                status = 0;
                            }
                            else if (NG2.Count() > 0)
                            {
                                status = 2;
                            }
                            else
                            {
                                status = 1;
                            }

                            if (status == 0)
                            {
                                DataModel.FaraVisionDataModel.Processmodel.Status = ToolStatus.OK;
                                //PLC_write((UInt16)1);
                            }
                            else if (status == 2)
                            {
                                DataModel.FaraVisionDataModel.Processmodel.Status = ToolStatus.NG2;
                                //PLC_write((UInt16)3);
                            }
                            else
                            {
                                DataModel.FaraVisionDataModel.Processmodel.Status = ToolStatus.NG;
                                //PLC_write((UInt16)2);
                            }

                            #region 保存拍照记录到本地
                            DateTime dt = DateTime.Now;
                            bool aoiOverallResult = updatetakephoto2(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN, status == 0, dt);
                            WriteAoiJudgementTraceLog(rcmd, c, ok.Count(), NG1.Count(), NG2.Count(), wait.Count(), status, aoiOverallResult);
                            bool updateAoiDbOk = sqlite.UpdateTakePhoto2(
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                                aoiOverallResult);
                            if (!updateAoiDbOk)
                            {
                                // 写库失败必须在UI日志可见，否则会出现“UI/DB不一致、CHECK2判定异常”难排查
                                writeLog($"[AOI] 写入数据库TAKEPHOTO2失败：WOCODE={DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE}, PartNOID={DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID}, SN={DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN}, 结果={(aoiOverallResult ? "OK" : "NG")}", true);
                            }
                            #endregion
                        }
                        #endregion

                        #region 准备后台归档图片
                        try
                        {
                            Productinfo productInfo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo;
                            string sn = productInfo?.SN;
                            string workOrderCode = productInfo?.WOCODE;
                            string partNoId = productInfo?.PartNOID;
                            if (string.IsNullOrWhiteSpace(sn))
                            {
                                sn = DataModel.FaraVisionDataModel.Processmodel.BarcodeStr;
                            }

                            string archivePartNoId;
                            string expectedResult;
                            string inspectionType;
                            bool isInspectionImage = TryResolveInspectionImageArchive(
                                sn,
                                workOrderCode,
                                partNoId,
                                out archivePartNoId,
                                out expectedResult,
                                out inspectionType);
                            string resultFolder = isInspectionImage
                                ? expectedResult
                                : ResolveToolResultImageFolder(tool);
                            bool shouldSave = isInspectionImage
                                || (tool.ToolStatus == ToolStatus.OK
                                    ? DataModel.FaraVisionDataModel.Settingmodel.ImageSaveSetting.SaveOK
                                    : DataModel.FaraVisionDataModel.Settingmodel.ImageSaveSetting.SaveNG);
                            if (shouldSave)
                            {
                                DateTime captureTime = DateTime.Now;
                                string specification = ResolveImageSpecificationName(archivePartNoId);
                                string toolName = SanitizeImagePathPart(tool.Name, "NOTOOL");
                                string inspectionIdentity = isInspectionImage
                                    ? $"-{SanitizeImagePathPart(inspectionType, "点检")}-{expectedResult}标准件"
                                    : string.Empty;
                                string savefilename = Path.Combine(
                                    BuildImageArchiveDirectory(
                                        DataModel.FaraVisionDataModel.Settingmodel.ImageSaveSetting.ImageSaveDir,
                                        isInspectionImage ? "点检" : "外观检测",
                                        archivePartNoId,
                                        captureTime,
                                        resultFolder),
                                    $"{specification}-{SanitizeImagePathPart(sn, "NOSN")}{inspectionIdentity}-{SanitizeImagePathPart(currentRcmd, "NOCMD")}-{tool.Index:00}-{toolName}-{tool.TestMode}-{tool.ToolStatus}-{captureTime:yyyyMMddHHmmssFFF}.jpg");
                                if (imageBatch.OriginalImage == null)
                                {
                                    // 保存任务持有本帧独立像素，下一次相机回调可按自身生命周期释放采集图。
                                    HOperatorSet.CopyImage(Image, out imageBatch.OriginalImage);
                                }
                                string annotatedImagePath = BuildAnnotatedImagePath(savefilename);
                                imageBatch.Images.Add(PrepareToolResultImages(Image, tool, currentRcmd, savefilename, annotatedImagePath));
                                // 追溯日志关联已确定的归档路径；实际保存结果由 AOI存图 日志记录。
                                tool.LastResultImagePath = annotatedImagePath;
                            }
                        }
                        catch (Exception ex)
                        {
                            writeLog($"视觉->保存照片:图片准备失败：{ex}", false);
                        }

                        #endregion

                        #region 保存尺寸测量日志
                        // 仅当测试模式为尺寸测量时，记录测量结果到日志文件
                        if (tool.TestMode == TestModes.尺寸测量)
                        {
                            try
                            {
                                // 直接使用AOI工位的产品信息（扫码时已填充，包含完整的SN、WOCODE、PartNOID）
                                Productinfo productInfo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo;
                                
                                // 安全检查：如果产品信息为空或SN为空，使用备用方案
                                if (productInfo == null || string.IsNullOrEmpty(productInfo.SN))
                                {
                                    // 备用方案：从SNList获取SN
                                    string sn = "";
                                    try
                                    {
                                        sn = DataModel.FaraVisionDataModel.Processmodel.SNList[tool.ProductPositionNO];
                                    }
                                    catch
                                    {
                                        sn = DataModel.FaraVisionDataModel.Processmodel.BarcodeStr ?? "UNKNOWN";
                                    }
                                    
                                    productInfo = new Productinfo
                                    {
                                        SN = sn,
                                        WOCODE = "",
                                        PartNOID = ""
                                    };
                                }

                                // 写入测量日志 + 诊断日志（同一把锁、同一时间戳，便于对齐排查）
                                DateTime measureTime = DateTime.Now;
                                WriteMeasurementLogs(tool, productInfo, measureTime);
                            }
                            catch (Exception ex)
                            {
                                // 日志写入失败不影响主流程，仅记录错误
                                writeLog($"保存尺寸测量日志异常: {ex.Message}", false);
                            }
                        }
                        #endregion

                        #region 保存模板匹配追溯日志
                        if (tool.TestMode == TestModes.模板匹配)
                        {
                            try
                            {
                                string shmfilename = $"{DataModel.FaraVisionDataModel.Settingmodel.Prjdir}\\{DataModel.FaraVisionDataModel.Settingmodel.Name}\\Tool{tool.Index}.shm";
                                Productinfo productInfo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo;

                                if (productInfo == null || string.IsNullOrEmpty(productInfo.SN))
                                {
                                    string sn = string.Empty;
                                    try
                                    {
                                        sn = DataModel.FaraVisionDataModel.Processmodel.SNList[tool.ProductPositionNO];
                                    }
                                    catch
                                    {
                                        sn = DataModel.FaraVisionDataModel.Processmodel.BarcodeStr ?? "UNKNOWN";
                                    }

                                    productInfo = new Productinfo
                                    {
                                        SN = sn,
                                        WOCODE = string.Empty,
                                        PartNOID = string.Empty
                                    };
                                }

                                DateTime traceTime = DateTime.Now;
                                WriteTemplateMatchTraceLog(
                                    "在线匹配",
                                    tool,
                                    shmfilename,
                                    templateMatchTraceDetail,
                                    productInfo,
                                    traceTime);
                            }
                            catch (Exception ex)
                            {
                                writeLog($"保存模板匹配追溯日志异常: {ex.Message}", false);
                            }
                        }
                        #endregion

                        writeLog($"视觉->视觉:图片准备完成", false);

                        string s2 = $"{tool.Name}:结果记录及图片准备耗时:{stopwatch.ElapsedMilliseconds}ms";
                        Save_record(s2);
                    }
                }

                StartAoiImageSave(imageBatch);
                imageBatch = null;
                SendAoiCommandResult(currentRcmd);
                #endregion

            }
            catch (Exception ex)
            {
                writeLog($"[AOI] 图像处理异常：{ex}", true);
            }
            finally
            {
                // 部分工具完成后发生异常时，已准备的图片仍按本次路径归档。
                if (imageBatch != null)
                {
                    try
                    {
                        StartAoiImageSave(imageBatch);
                    }
                    finally
                    {
                        imageBatch = null;
                    }
                }
                convertedImage?.Dispose();
                writePerfLog("AOI", "FRAME_COMPLETE", "AOI单帧处理完成", frameWatch.ElapsedMilliseconds,
                    $"Command={frameCommand}, SN={frameProductSn}, PendingFrames={Interlocked.CompareExchange(ref _aoiPendingFrameCount, 0, 0)}");
            }
        }

        /// <summary>
        /// 在下一帧 AOI 工具检测开始前应用已发布并校验通过的模型候选（不做 SN 屏障，下一帧生效）。
        /// 切换失败保留旧模型句柄并记录告警。
        /// </summary>
        private void ApplyPendingAoiPublishedModels()
        {
            var tools = DataModel.FaraVisionDataModel.Processmodel.Tools;
            if (tools == null)
            {
                return;
            }

            foreach (ToolModel tool in tools)
            {
                if (tool?.ShapeMatch == null || !tool.ShapeMatch.HasPendingModel)
                {
                    continue;
                }

                try
                {
                    bool applied = tool.ShapeMatch.ApplyPendingModel(out string applyError);
                    if (applied)
                    {
                        writePerfLog("PUBLISH", "MODEL_SWITCH", "已发布模板模型在下一帧AOI生效", null,
                            $"Tool{tool.Index}, Model={tool.ShapeMatch.LoadedModelPath}");
                        writeLog($"[模板发布] Tool{tool.Index} 已发布模型在下一帧 AOI 生效", false);
                    }
                    else
                    {
                        writePerfLog("PUBLISH", "MODEL_SWITCH_FAILED", "已发布模板模型切换失败，保留旧模型", null,
                            $"Tool{tool.Index}, Reason={applyError}");
                        writeLog($"[模板发布] Tool{tool.Index} 模型切换失败，继续使用旧模型：{applyError}", true);
                    }
                }
                catch (Exception ex)
                {
                    WriteInteractionLog("PUBLISH", "MODEL_SWITCH", "异常", $"Tool{tool.Index} 切换已发布模型失败：{ex.Message}", null, ex);
                }
            }
        }

        /// <summary>
        /// 当前指令全部工具处理并完成结果记录后回包一次。使用工具列表中最后一个启用发送的判定工具的指令码；
        /// 全部关闭 SendStatus 时保持静默，模板定位保持辅助职责，OK/NG2/NG 优先级沿用产品判定口径。
        /// </summary>
        /// <param name="command">本帧开始处理时确定的拍照指令。</param>
        private void SendAoiCommandResult(string command)
        {
            var tools = DataModel.FaraVisionDataModel.Processmodel.Tools
                .Where(t => t.Command == command && IsJudgingTool(t)).ToList();
            ToolModel replyTool = tools.LastOrDefault(t => t.SendStatus);
            if (replyTool == null || tools.Any(t => t.ToolStatus == ToolStatus.等待中 || t.ToolStatus == ToolStatus.识别中))
            {
                return;
            }

            string reply = tools.All(t => t.ToolStatus == ToolStatus.OK)
                ? replyTool.OKCMD
                : tools.Any(t => t.ToolStatus == ToolStatus.NG2) ? replyTool.NG2CMD : replyTool.NG1CMD;
            SendMsgRobot(reply.Trim());
        }

        /// <summary>
        /// 判断尺寸测量失败是否属于 Metrology 找边失败。
        /// 该判断只用于 AOI 在线图失败后的落盘图复测，校准缺失、ROI 无效和尺寸超限保持原判定路径。
        /// </summary>
        /// <param name="ex">尺寸测量流程抛出的异常，通常包含 MeasureDimension 包装后的业务提示。</param>
        /// <returns>true 表示失败原因来自测量对象边缘检测，可进入落盘图复测；false 表示保持原失败结果。</returns>
        private bool IsDimensionEdgeDetectFailure(Exception ex)
        {
            return DimensionDetectionFailure.CanRetryFromSavedImage(ex);
        }

        /// <summary>
        /// 清理尺寸测量复测的运行态诊断字段。
        /// AOI 每个工具进入尺寸测量前调用，保证日志只描述当前拍照周期的在线图和落盘图结果。
        /// </summary>
        /// <param name="tool">当前 AOI 尺寸测量工具；为空时直接返回。</param>
        private void ClearDimensionRemeasureTrace(ToolModel tool)
        {
            if (tool == null)
            {
                return;
            }

            tool.DimensionRemeasureAttempted = false;
            tool.DimensionRemeasureSucceeded = false;
            tool.DimensionRemeasureImagePath = null;
            tool.DimensionRemeasureOriginalError = string.Empty;
            tool.DimensionRemeasureError = string.Empty;
            tool.DimensionRemeasureMeasureValue = -1;
            tool.DimensionRemeasurePixelValue = -1;
            tool.DimensionRemeasureMessage = string.Empty;
        }

        /// <summary>
        /// 在线相机内存图尺寸测量找边失败后，保存 NG 图片并读取该图片复测一次。
        /// 复测使用同一个工具参数和尺寸上下限；复测成功时最终状态按复测尺寸判定，复测失败时保持 NG2。
        /// 诊断字段记录首次失败原因、复测图片、复测测量值和复测失败原因，供现场对齐“在线图”和“落盘图”差异。
        /// </summary>
        /// <param name="sourceImage">相机回调得到的在线 HALCON 图像，作为复测 NG 图片的保存来源。</param>
        /// <param name="tool">当前尺寸测量工具，包含 ROI、校准系数、Metrology 参数和尺寸上下限。</param>
        /// <param name="hwindow">AOI 显示窗口；复测只计算尺寸，传入窗口用于保持 MeasureDimension 调用签名一致。</param>
        /// <param name="originalException">在线图首次尺寸测量失败原因，写入诊断日志用于追溯。</param>
        private void TryRemeasureDimensionFromSavedNgImage(HObject sourceImage, ToolModel tool, HWindow hwindow, Exception originalException)
        {
            if (sourceImage == null || tool == null)
            {
                return;
            }

            tool.DimensionRemeasureAttempted = true;
            tool.DimensionRemeasureSucceeded = false;
            tool.DimensionRemeasureOriginalError = originalException?.Message ?? string.Empty;
            tool.DimensionRemeasureError = string.Empty;
            tool.DimensionRemeasureMeasureValue = -1;
            tool.DimensionRemeasurePixelValue = -1;
            tool.DimensionRemeasureMessage = "在线图找边失败，准备保存NG图复测";

            string remeasureImagePath = string.Empty;
            HObject remeasureImage = null;

            try
            {
                remeasureImagePath = BuildDimensionRemeasureImagePath(tool);
                string dir = Path.GetDirectoryName(remeasureImagePath);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                HOperatorSet.WriteImage(sourceImage, "jpg", 0, remeasureImagePath);
                tool.DimensionRemeasureImagePath = remeasureImagePath;

                HOperatorSet.ReadImage(out remeasureImage, remeasureImagePath);
                double remeasureValue = MeasureDimension(remeasureImage, tool, hwindow, false);
                if (tool.LastRawMeasureValue < 0)
                {
                    throw new Exception("落盘图复测返回失败值-1");
                }

                tool.DimensionRemeasureSucceeded = true;
                tool.DimensionRemeasureMeasureValue = remeasureValue;
                tool.DimensionRemeasurePixelValue = tool.LastMeasurePixelValue;
                tool.ActualMeasureValue = remeasureValue;

                if (remeasureValue >= tool.MinMeasureValue && remeasureValue <= tool.MaxMeasureValue)
                {
                    tool.ToolStatus = ToolStatus.OK;
                }
                else
                {
                    tool.ToolStatus = ToolStatus.NG;
                }

                tool.DimensionRemeasureMessage = "在线图找边失败，落盘图复测成功，最终按复测尺寸判定";
                writeLog($"尺寸测量复测成功[{tool.Name}]: 在线图找边失败，落盘图={Path.GetFileName(remeasureImagePath)}，复测值={remeasureValue:F3}mm，最终状态={tool.ToolStatus}", false);
            }
            catch (Exception retryEx)
            {
                tool.ToolStatus = ToolStatus.NG2;
                tool.ActualMeasureValue = -1;
                tool.LastMeasurePixelValue = -1;
                tool.LastRawMeasureValue = -1;
                tool.DimensionRemeasureSucceeded = false;
                tool.DimensionRemeasureMeasureValue = -1;
                tool.DimensionRemeasurePixelValue = -1;
                tool.DimensionRemeasureError = retryEx.Message;
                tool.DimensionRemeasureMessage = "在线图找边失败，落盘图复测失败，工具结果保持NG2";
                writeLog($"尺寸测量复测失败[{tool.Name}]: 在线图找边失败，落盘图={Path.GetFileName(remeasureImagePath)}，原因={retryEx.Message}", false);
            }
            finally
            {
                remeasureImage?.Dispose();
            }
        }

        /// <summary>
        /// 按当前工具状态生成图片归档目录。
        /// 模板定位属于同指令的辅助定位工具，单独归档到“定位”目录；其他工具沿用产品 OK/NG 目录，
        /// 图片目录分类只影响追溯文件位置；工具判定、指令汇总与 PLC/MES 通信保持既有口径。
        /// </summary>
        /// <param name="tool">当前完成检测的视觉工具。</param>
        /// <returns>用于图片归档的结果目录名。</returns>
        private static string ResolveToolResultImageFolder(ToolModel tool)
        {
            if (tool?.TestMode == TestModes.模板定位)
            {
                return "定位";
            }

            return tool?.ToolStatus == ToolStatus.OK ? "OK" : "NG";
        }

        /// <summary>
        /// 在当前工具计算完成后准备包含本次 ROI 和结果文字的成品标注图，交给本帧归档批次后台保存。
        /// 当前线程读取工具与定位状态并完成绘制，后台只访问成品图片和固定路径。
        /// 原图沿用既有文件名；标注图位于“标注图/结果”目录，图层准备异常时按原图归档。
        /// </summary>
        /// <param name="image">当前相机周期的原始 HALCON 图像，坐标单位为像素。</param>
        /// <param name="tool">当前工具及本次运行态结果，只在本方法内用于绘制。</param>
        /// <param name="command">当前 AOI 触发指令，用于结果图中的追溯文字。</param>
        /// <param name="originalImagePath">原始相机图 JPG 完整路径。</param>
        /// <param name="annotatedImagePath">标注图 JPG 完整路径；运行态图片追溯指向该路径。</param>
        /// <returns>由本帧保存任务负责释放的成品标注图及归档路径。</returns>
        private AoiPreparedImage PrepareToolResultImages(
            HObject image,
            ToolModel tool,
            string command,
            string originalImagePath,
            string annotatedImagePath)
        {
            HWindow resultWindow = null;
            HObject resultImage = null;
            var prepared = new AoiPreparedImage
            {
                OriginalPath = originalImagePath,
                AnnotatedPath = annotatedImagePath
            };
            try
            {
                HTuple width;
                HTuple height;
                HOperatorSet.GetImageSize(image, out width, out height);
                int imageWidth = width.I;
                int imageHeight = height.I;
                width.Dispose();
                height.Dispose();

                resultWindow = new HWindow(0, 0, imageWidth, imageHeight, IntPtr.Zero, "invisible", "");
                resultWindow.SetPart(0, 0, imageHeight - 1, imageWidth - 1);
                resultWindow.DispObj(image);
                DrawToolResultOverlay(resultWindow, tool);
                HOperatorSet.SetWindowParam(resultWindow, "flush", "true");
                HOperatorSet.DumpWindowImage(out resultImage, resultWindow);

                try
                {
                    Hobject2Bitmap.HobjectToBitmap24(resultImage, out prepared.AnnotatedBitmap);
                    DrawToolText(prepared.AnnotatedBitmap, tool, command, BuildToolResultDetail(tool));
                }
                catch (Exception textEx)
                {
                    // ROI 已进入 resultImage；文字渲染环境异常时保留框选范围，确保现场仍能核对本次检测区域。
                    writeLog($"视觉->结果图文字标注失败，保留ROI图片：{textEx.Message}", false);
                    prepared.AnnotatedBitmap?.Dispose();
                    prepared.AnnotatedBitmap = null;
                    prepared.OverlayImage = resultImage;
                    resultImage = null;
                }
            }
            catch (Exception ex)
            {
                // 标注窗口依赖 HALCON 图形资源；准备失败时后台在标注图位置保存本批原图。
                writeLog($"视觉->结果图标注失败，标注图位置保留原图：{ex.Message}", false);
            }
            finally
            {
                resultImage?.Dispose();
                resultWindow?.Dispose();
            }
            return prepared;
        }

        /// <summary>
        /// 为同一次 AOI 检测生成独立的标注图路径。
        /// 原图保持日期下的结果目录；标注图进入日期下的“标注图/结果”目录，文件名及其中的规格、SN、
        /// 指令、工具身份、判定和时间戳保持一致，便于现场配对核查。图片保存开关和结果目录分类沿用现有口径。
        /// </summary>
        /// <param name="originalImagePath">当前工具按既有归档规则生成的原图 JPG 路径。</param>
        /// <returns>位于独立标注图目录、文件名与原图一致的完整路径。</returns>
        private static string BuildAnnotatedImagePath(string originalImagePath)
        {
            string resultDirectory = Path.GetDirectoryName(originalImagePath);
            string dateDirectory = Path.GetDirectoryName(resultDirectory);
            string resultFolder = Path.GetFileName(resultDirectory);
            return Path.Combine(dateDirectory, "标注图", resultFolder, Path.GetFileName(originalImagePath));
        }

        /// <summary>
        /// 在独立结果窗口上绘制工具级 ROI、十字和定位图层。
        /// 该图层直接使用 HALCON 原图坐标，保证框选范围与算法本轮生效区域一致；文字由结果窗口转出的位图统一处理，
        /// 避免生产电脑的 HALCON 字体列表影响追溯图片。该图层只作用于落盘图片，工具状态计算、AOI 后续工具输入、
        /// 机器人回包和 PLC/MES 流程保持当前口径。
        /// </summary>
        /// <param name="hwindow">已显示原图的结果窗口。</param>
        /// <param name="tool">当前工具，包含 ROI、工具类型和运行态结果。</param>
        private void DrawToolResultOverlay(HWindow hwindow, ToolModel tool)
        {
            if (hwindow == null || tool == null)
            {
                return;
            }

            try
            {
                switch (tool.TestMode)
                {
                    case TestModes.面积:
                        {
                            ROI roi = ShouldApplyLocatorCorrectionForTool(tool)
                                ? ResolveEffectiveRoi(tool.DimensionROI, out _, out _)
                                : tool.DimensionROI;
                            DrawRoiOverlay(hwindow, roi, "green");
                            break;
                        }
                    case TestModes.尺寸测量:
                        {
                            ROI roi1 = ShouldApplyLocatorCorrectionForTool(tool)
                                ? ResolveEffectiveRoi(tool.MeasureObject1ROI, out _, out _)
                                : tool.MeasureObject1ROI;
                            ROI roi2 = ShouldApplyLocatorCorrectionForTool(tool)
                                ? ResolveEffectiveRoi(tool.MeasureObject2ROI, out _, out _)
                                : tool.MeasureObject2ROI;
                            DrawRoiOverlay(hwindow, roi1, "green");
                            DrawRoiOverlay(hwindow, roi2, "yellow");
                            break;
                        }
                    case TestModes.直线检测:
                        {
                            DrawRoiOverlay(hwindow, tool.LineDetectROI, "green");
                            break;
                        }
                    case TestModes.模板匹配:
                    case TestModes.模板定位:
                        {
                            DrawRoiOverlay(hwindow, tool.PositionROI, "green");
                            if (tool.ActualX != 0 || tool.ActualY != 0)
                            {
                                hwindow.SetColor("cyan");
                                hwindow.SetLineWidth(2);
                                hwindow.DispCross(tool.ActualY, tool.ActualX, 12, 0);
                            }
                            break;
                        }
                    case TestModes.二维码:
                        {
                            DrawRoiOverlay(hwindow, tool.BarCodeROI, "green");
                            break;
                        }
                }
            }
            catch (Exception ex)
            {
                writeLog($"视觉->结果图绘制失败[{tool.Name}]：{ex.Message}", false);
            }
        }

        /// <summary>
        /// 在结果图上绘制工具生效 ROI，支持矩形、线段和圆形坐标。
        /// 坐标直接使用 HALCON 原图像素坐标，供现场通过图片核对工程配置与本次定位后的搜索范围。
        /// </summary>
        /// <param name="hwindow">当前结果图片窗口。</param>
        /// <param name="roi">需要绘制的工具 ROI，坐标单位为 px。</param>
        /// <param name="color">HALCON 颜色名称。</param>
        private static void DrawRoiOverlay(HWindow hwindow, ROI roi, string color)
        {
            if (hwindow == null || roi == null)
            {
                return;
            }

            hwindow.SetColor(color);
            hwindow.SetLineWidth(3);
            hwindow.SetDraw("margin");
            if (roi.Type == ROIType.Circle && roi.CircleRadius > 0)
            {
                hwindow.DispCircle(roi.CircleCenterRow, roi.CircleCenterCol, roi.CircleRadius);
            }
            else if (roi.Type == ROIType.Line)
            {
                hwindow.DispLine((double)roi.Row1, (double)roi.Col1, (double)roi.Row2, (double)roi.Col2);
            }
            else if (roi.Row1 != roi.Row2 && roi.Col1 != roi.Col2)
            {
                hwindow.DispRectangle1((double)roi.Row1, (double)roi.Col1, (double)roi.Row2, (double)roi.Col2);
            }
        }

        /// <summary>
        /// 汇总当前工具已经完成的检测字段，用于生成落盘图片的左上角追溯文字。
        /// 文字字段只读取本轮运行态，不重跑算法；工具状态、日志字段和对外通信保持当前结果。
        /// </summary>
        /// <param name="tool">当前已完成检测的工具，提供工具类型和对应运行态检测值。</param>
        /// <returns>用于结果图片的多行检测信息；未识别工具类型返回空文本。</returns>
        private static string BuildToolResultDetail(ToolModel tool)
        {
            if (tool == null)
            {
                return string.Empty;
            }

            switch (tool.TestMode)
            {
                case TestModes.面积:
                    return $"面积={tool.ActualDimension:F0}px²\r\n范围={tool.MinDimension:F0}~{tool.MaxDimension:F0}px²\r\n结果={tool.ToolStatus}";
                case TestModes.尺寸测量:
                    return $"尺寸={tool.ActualMeasureValue:F3}mm\r\n像素={tool.LastMeasurePixelValue:F2}px\r\n范围={tool.MinMeasureValue:F3}~{tool.MaxMeasureValue:F3}mm\r\n结果={tool.ToolStatus}";
                case TestModes.直线检测:
                    return $"角度={tool.ActualLineAngle:F2}°\r\n偏差={tool.ActualAngleDeviation:F2}°\r\n命中率={tool.LastEdgeHitRatio:P0}\r\n分数={tool.LastLineDetectScore:F2}\r\n结果={tool.ToolStatus}";
                case TestModes.模板匹配:
                case TestModes.模板定位:
                    return $"Score={tool.ActualScore:F3}\r\n位置=({tool.ActualX:F1},{tool.ActualY:F1})\r\n角度={tool.ActualAngle:F2}°\r\nΔX={tool.DeltaX:F3}mm\r\nΔY={tool.DeltaY:F3}mm\r\n结果={tool.ToolStatus}";
                case TestModes.二维码:
                    return $"二维码={tool.BarcodeStr}\r\n结果={tool.ToolStatus}";
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        /// 在结果位图左上角写入当前指令、工具身份和检测值。
        /// 固定锚点使同一相机、同一规格下的图片可直接横向比较；绿色透明文字保留原图可见区域，
        /// ROI 继续负责定位范围追溯。GDI 字体来自 Windows 字体服务，避免 HALCON 隐藏窗口的字体列表影响落盘图片。
        /// 文本只进入 JPEG 追溯证据，判定结果、日志字段和对外通信保持当前结果。
        /// </summary>
        /// <param name="resultBitmap">包含 HALCON ROI 图层的结果位图，坐标单位为 px。</param>
        /// <param name="tool">当前已完成检测的工具，提供序号和名称以关联工程配置与落盘图片。</param>
        /// <param name="command">机器人或测试流程传入的 AOI 触发指令。</param>
        /// <param name="detail">工具类型对应的测量值、判定范围与结果文本。</param>
        private static void DrawToolText(Bitmap resultBitmap, ToolModel tool, string command, string detail)
        {
            if (resultBitmap == null)
            {
                return;
            }

            int safeImageHeight = Math.Max(1, resultBitmap.Height);
            int margin = Math.Max(20, Math.Min(60, safeImageHeight / 80));
            int fontSize = Math.Max(28, Math.Min(48, safeImageHeight / 45));
            string toolName = tool?.Name ?? string.Empty;
            string toolIdentity = tool == null
                ? "工具=未知"
                : $"工具={tool.Index:00}-{toolName}";

            using (Graphics graphics = Graphics.FromImage(resultBitmap))
            using (var textFont = new System.Drawing.Font(
                "Microsoft YaHei",
                fontSize,
                System.Drawing.FontStyle.Regular,
                System.Drawing.GraphicsUnit.Pixel))
            using (var textBrush = new SolidBrush(Color.Green))
            {
                graphics.DrawString($"指令={command ?? string.Empty}\r\n{toolIdentity}\r\n{detail}", textFont, textBrush, margin, margin);
            }
        }

        /// <summary>
        /// 生成尺寸测量找边失败后的落盘复测图片路径。
        /// 普通产品沿用 AOI 当天 NG 目录；点检标准件进入“点检/规格/日期/期望OK或NG”目录。
        /// 文件名保留点检类型、期望类别、工具身份和 NG2-Remeasure 标记，便于核对标准件与实际找边结果。
        /// </summary>
        /// <param name="tool">当前尺寸测量工具，提供产品位置、工具序号和工具名。</param>
        /// <returns>用于写入和读回复测的 JPG 图片完整路径。</returns>
        private string BuildDimensionRemeasureImagePath(ToolModel tool)
        {
            string imageSaveDir = DataModel.FaraVisionDataModel.Settingmodel.ImageSaveSetting.ImageSaveDir;
            Productinfo productInfo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo;
            string sn = productInfo?.SN;
            if (string.IsNullOrWhiteSpace(sn))
            {
                sn = DataModel.FaraVisionDataModel.Processmodel.BarcodeStr;
            }

            string partNoId = productInfo?.PartNOID;
            string archivePartNoId;
            string expectedResult;
            string inspectionType;
            bool isInspectionImage = TryResolveInspectionImageArchive(
                sn,
                productInfo?.WOCODE,
                partNoId,
                out archivePartNoId,
                out expectedResult,
                out inspectionType);
            DateTime captureTime = DateTime.Now;
            string specification = ResolveImageSpecificationName(archivePartNoId);
            string directory = BuildImageArchiveDirectory(
                imageSaveDir,
                isInspectionImage ? "点检" : "外观检测",
                archivePartNoId,
                captureTime,
                isInspectionImage ? expectedResult : "NG");
            string inspectionIdentity = isInspectionImage
                ? $"-{SanitizeImagePathPart(inspectionType, "点检")}-{expectedResult}标准件"
                : string.Empty;
            return Path.Combine(
                directory,
                $"{specification}-{SanitizeImagePathPart(sn, "NOSN")}{inspectionIdentity}-{tool.Index:00}-{SanitizeImagePathPart(tool.Name, "NOTOOL")}-NG2-Remeasure-{captureTime:yyyyMMddHHmmssFFF}.jpg");
        }

        /// <summary>
        /// 记录 AOI 指令组汇总到 TAKEPHOTO2 之前的判定依据。
        /// 该日志用于把现场看到的工具状态、已完成指令累计、整轮是否拍齐与 SQLite 中的 TAKEPHOTO2 写入记录对齐；
        /// 机器人回包仍按本指令结果发送，CHECK2 量产外观口径读取写入后的 TAKEPHOTO2。
        /// </summary>
        /// <param name="rcmd">当前机器人 AOI 指令组，来自 FaraVision 运行态。</param>
        /// <param name="judgingCount">当前指令组中参与产品外观判定的工具数量。</param>
        /// <param name="okCount">参与判定工具中状态为 OK 的数量。</param>
        /// <param name="ngCount">参与判定工具中状态为 NG 的数量。</param>
        /// <param name="ng2Count">参与判定工具中状态为 NG2 的数量。</param>
        /// <param name="waitCount">参与判定工具中仍处于等待或识别中的数量。</param>
        /// <param name="commandStatus">当前指令组折算结果；0 表示 OK，1 表示 NG，2 表示 NG2。</param>
        /// <param name="overallResult">按「拍齐且全 OK」闸门后的外观结果，随后写入 TAKEPHOTO2；true 仅表示整轮可放行。</param>
        private void WriteAoiJudgementTraceLog(string rcmd, int judgingCount, int okCount, int ngCount, int ng2Count, int waitCount, int commandStatus, bool overallResult)
        {
            try
            {
                string sn = DataModel.Processmodel.TakePhotoTestMode2.Productinfo?.SN ?? string.Empty;
                string wocode = DataModel.Processmodel.TakePhotoTestMode2.Productinfo?.WOCODE ?? string.Empty;
                var judgingTools = DataModel.FaraVisionDataModel.Processmodel.Tools
                    .Where(t => t.Command == rcmd && IsJudgingTool(t))
                    .Select(t => $"{t.Index}-{t.Name}:{t.ToolStatus}");
                bool allJudgingToolsOk = AreAllAoiJudgingToolsCompleteAndOk();

                sqlite.WriteErrorLog("[追踪]AOI-TAKEPHOTO2判定依据",
                    $"RCMD={rcmd}, 参与判定工具={judgingCount}, OK={okCount}, NG={ngCount}, NG2={ng2Count}, 等待={waitCount}, 本指令结果={FormatAoiCommandStatus(commandStatus)}, 全部判定工具拍齐OK={allJudgingToolsOk}, 写入TAKEPHOTO2={(overallResult ? "OK" : "NG")}, 工具明细=[{string.Join(";", judgingTools)}]",
                    sn, wocode);
            }
            catch (Exception ex)
            {
                writeLog($"[AOI] 记录TAKEPHOTO2判定依据失败：{ex.Message}", true);
            }
        }

        /// <summary>
        /// 将 AOI 指令组状态码转换为现场日志可读文本。
        /// 该文本用于追踪日志，保持现有 OK/NG/NG2 判定与机器人通信口径。
        /// </summary>
        /// <param name="status">当前 AOI 指令组汇总状态；0=OK，1=NG，2=NG2。</param>
        /// <returns>用于追踪日志的状态文本。</returns>
        private static string FormatAoiCommandStatus(int status)
        {
            switch (status)
            {
                case 0:
                    return "OK";
                case 1:
                    return "NG";
                case 2:
                    return "NG2";
                default:
                    return $"未知({status})";
            }
        }

        public void ClearTools()
        {
            for (int i = 0; i < DataModel.FaraVisionDataModel.Processmodel.Tools.Count; i++)
            {
                ClearTool(DataModel.FaraVisionDataModel.Processmodel.Tools[i]);
            }
        }

        public void ClearTool(ToolModel tool)
        {
            tool.BarcodeStr = string.Empty;
            tool.DeltaX = 0;
            tool.DeltaY = 0;
            tool.ActualScore = 0;
            tool.ActualX = 0;
            tool.ActualY = 0;
            tool.ActualAngle = 0;
            tool.ActualDimension = 0;
            // 清理运行态字段，避免界面/日志误用上一周期残留数据
            tool.ActualMeasureValue = 0;
            tool.LastRawMeasureValue = -1;
            tool.LastResultImagePath = null;
            tool.LastMeasurePixelValue = -1;
            ClearDimensionRemeasureTrace(tool);
            tool.ActualLineAngle = 0;
            tool.ActualAngleDeviation = 0;
            tool.LastEdgeHitRatio = 0;
            tool.LastLineDetectScore = 0;
            tool.LastLineDetectFailReason = string.Empty;
            tool.ToolStatus = ToolStatus.等待中;

        }

        #endregion

    }
}
