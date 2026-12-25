using BusbarCompressionSystem.Model;
using BusbarCompressionSystem.Model.Record;
using BusbarCompressionSystem.Utils;
using GalaSoft.MvvmLight;
using Panuon.WPF.UI;
using SQLITEDATABASE;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TcpServerHelper;

namespace BusbarCompressionSystem.ViewModel
{
    public partial class MainViewModel : ViewModelBase
    {
        // 机器人与外观检测相关方法拆分到独立文件，便于维护
        #region 外观检测
        #endregion

        #region 机器人
        /// <summary>
        /// 机器人掉线告警的显示门闩。
        /// 同一轮断线只向操作员弹出一次保留型提示，重连后允许再次提示，避免重复告警覆盖现场判断。
        /// </summary>
        private int robotDisconnectNoticeShown = 0;

        /// <summary>
        /// 将视觉结果发送给机器人，作为 CHECK 与AOI流程之间的联动回执。
        /// 发送成功时同步记录通讯日志；发送失败由底层 TCP 事件和断线提示接管。
        /// </summary>
        /// <param name="cmd">发送给机器人控制器的指令码，OK / NG1 前检或工单核验异常 / NG2 高风险 / NG3 低风险 / NG4 视觉。</param>
        public void SendMsgRobot(string cmd)
        {
            DataModel.Settingmodel.TcpServerRobot.SendMessage(cmd);
            writeLog($"视觉->机器人:{cmd}");
        }

        /// <summary>
        /// 在机器人通讯掉线时向操作员弹出需要人工关闭的提示。
        /// 该提示挂在机器人联动流程上，用于提醒现场暂停依赖 CHECK 指令并检查机器人连接。
        /// </summary>
        /// <param name="message">提示正文，说明当前机器人掉线状态和现场处置要求。</param>
        private void ShowRobotDisconnectNotice(string message)
        {
            if (System.Threading.Interlocked.Exchange(ref robotDisconnectNoticeShown, 1) == 1)
            {
                return;
            }

            App.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                NoticeBox.Show(message, "机器人离线", MessageBoxIcon.Error, true);
            }));
        }

        /// <summary>
        /// 判断消息处理过程中的异常是否属于机器人链路断开。
        /// 该判断覆盖发送时的写入失败和远程主机主动关闭连接两类现场表现。
        /// </summary>
        /// <param name="ex">机器人指令处理期间抛出的异常。</param>
        /// <returns>返回 true 时按机器人断线处理并弹出人工确认提示。</returns>
        private static bool IsRobotDisconnectException(Exception ex)
        {
            if (ex == null)
            {
                return false;
            }

            string message = ex.Message ?? string.Empty;
            return message.Contains("无法将数据写入传输连接")
                || message.Contains("远程主机强迫关闭")
                || message.Contains("发送失败，客户端掉线")
                || message.Contains("客户端掉线");
        }

        /// <summary>
        /// 启动机器人 TCP 监听并挂接上线、掉线和消息接收事件。
        /// 该入口只负责建立机器人联动通道，后续 CHECK 流程由消息回调驱动。
        /// </summary>
        public void InitRobotServer()
        {
            if (IsDualYElectricalTestDeployment())
            {
                writeLog("[双Y电测] 部署模式跳过机器人TCP监听");
                return;
            }

            DataModel.Settingmodel.TcpServerRobot = new TCPServerH();


            DataModel.Settingmodel.TcpServerRobot.ClientConnected += RobotTcpServer_ClientConnected;
            DataModel.Settingmodel.TcpServerRobot.ClientDisconnected += RobotTcpServer_ClientDisconnected;
            DataModel.Settingmodel.TcpServerRobot.MessageReceived += RobotTcpServer_MessageReceived;
            var listenerThread = new Thread(() =>
            {
                try
                {
                    DataModel.Settingmodel.TcpServerRobot.StartListener(DataModel.Settingmodel.RobotConnect.LocalIP, DataModel.Settingmodel.RobotConnect.LocalPort);
                    writeLog("TCP服务端启动侦听[等待机器人连线]");
                }
                catch (Exception ex2)
                {
                    writeError(ex2.Message + Environment.NewLine + ex2.StackTrace);
                }
            })
            {
                IsBackground = true,
                Name = "机器人TCP监听启动"
            };
            listenerThread.Start();

        }
        /// <summary>
        /// 记录机器人上线或重连状态，并清理断线提示门闩。
        /// </summary>
        /// <param name="sender">机器人 TCP 服务端实例。</param>
        /// <param name="e">连接事件载体，包含客户端上线或重连的业务文本。</param>
        private void RobotTcpServer_ClientConnected(TCPServerH sender, object e)
        {
            try
            {
                TCPevent TCPevent = (TCPevent)e;
                if (TCPevent.Msg == "客户端连接")
                {
                    writeLog("机器人已经连接");
                    DataModel.Settingmodel.RobotConnect.IsConnected = true;
                    System.Threading.Interlocked.Exchange(ref robotDisconnectNoticeShown, 0);
                }
                else if (TCPevent.Msg == "客户端重新连接")
                {
                    writeLog("机器人重新连接");
                    DataModel.Settingmodel.RobotConnect.IsConnected = true;
                    System.Threading.Interlocked.Exchange(ref robotDisconnectNoticeShown, 0);
                }
            }
            catch (Exception ex) {; }
        }

        /// <summary>
        /// 记录机器人掉线状态，并向操作员弹出需要人工关闭的告警。
        /// 该提示用于提醒现场机器人链路中断后先完成人工确认
        /// </summary>
        /// <param name="sender">机器人 TCP 服务端实例。</param>
        /// <param name="e">断线事件载体，包含客户端掉线或发送失败的业务文本。</param>
        private void RobotTcpServer_ClientDisconnected(TCPServerH sender, object e)
        {
            try
            {
                TCPevent TCPevent = (TCPevent)e;
                if (TCPevent.Msg == "客户端掉线")
                {
                    writeLog("机器人已经离线");
                    DataModel.Settingmodel.RobotConnect.IsConnected = false;
                    ShowRobotDisconnectNotice("机器人通讯已断开，请检查机器人连接");
                }
                else if (TCPevent.Msg == "发送失败，客户端掉线")
                {
                    writeLog("发送失败，客户端掉线");
                    DataModel.Settingmodel.RobotConnect.IsConnected = false;
                    ShowRobotDisconnectNotice("消息发送失败，请检查机器人连接");
                }
                else
                {
                    writeLog(TCPevent.Msg);
                    DataModel.Settingmodel.RobotConnect.IsConnected = false;
                    ShowRobotDisconnectNotice("请检查机器人TCP连接");
                }
            }
            catch (Exception ex) {; }
        }

        public void Save_record(string info)
        {
            if (DataModel.FaraVisionDataModel.Settingmodel.SaveProcessData)
            {
                DateTime dt = DateTime.Now;
                string filename = $"{Environment.CurrentDirectory}\\识别过程日志\\{dt.ToString("yyyy-MM-dd")}\\{dt.ToString("yyyyMMddHH")}.txt";
                string dir = Path.GetDirectoryName(filename);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                using (StreamWriter sw = new StreamWriter(filename, true))
                {
                    sw.WriteLine($"[{dt.ToString("yyyy-MM-dd HH:mm:ss.FFF")}]{info}");
                }
            }
        }

        /// <summary>
        /// 压力阈值判定后写入数据库追踪日志（合格与不合格均记录）。
        /// 只追溯压力落库结论，不单独发送机器人回包；最终分流仍由本阶段综合校验返回码决定。
        /// </summary>
        /// <param name="stageTag">流程阶段标识，如 CHECK1、点检CHECK1、双Y-工位1流程结束。</param>
        /// <param name="maxPressure">PLC 读取的最大压力；双Y为 uint32，标准流程的 uint16 值按同一单位提升。</param>
        /// <param name="minPressure">PLC 读取的最小压力；双Y为 uint32，标准流程的 uint16 值按同一单位提升。</param>
        /// <param name="averagePressure">PLC 读取的平均压力；双Y为 uint32，标准流程的 uint16 值按同一单位提升。</param>
        /// <param name="pressureResult">当前判定的压力合格标志，与已写入库的 PRESSURE_RESULT 一致。</param>
        /// <param name="sn">产品 SN。</param>
        /// <param name="wocode">批次号。</param>
        private void TracePressureThresholdResult(
            string stageTag,
            UInt32 maxPressure,
            UInt32 minPressure,
            UInt32 averagePressure,
            bool pressureResult,
            string sn,
            string wocode)
        {
            sqlite.WritePressureThresholdTrace(
                stageTag,
                maxPressure,
                minPressure,
                averagePressure,
                DataModel.Processmodel.PressureParamter.Max_Pressure,
                DataModel.Processmodel.PressureParamter.Min_Pressure,
                pressureResult,
                sn,
                wocode);
        }

        /// <summary>A 类（绕开耐压、本轮无电测）的 TVInfo 本地与 MES 同一归档标记。</summary>
        private const string NotTestedTvInfoMarker = "[NOTESTED]未进行电测";

        /// <summary>B 类（耐压入口复测拦截、本轮无电测）的 TVInfo 本地与 MES 同一归档标记。</summary>
        private const string RetestLimitNotTestedTvInfoMarker = "[RETEST_LIMIT]复测拦截未进行电测";

        /// <summary>仪器真测过但结果落库异常（NG2 高风险）的 TVInfo 本地与 MES 同一归档标记。</summary>
        private const string TvResultLostTvInfoMarker = "[TV_RESULT_LOST]电测结果落库异常";

        /// <summary>
        /// 标准产线 CHECK 阶段的 MES 过程数据上传入口。
        /// 上传前按当前 SN 的最新非 IR 记录ID确认本轮已形成 ACW/DCW 结果，参数下发失败留下的新占位行会阻止历史电测行进入MES；
        /// 其它 SN 在耐压1、耐压2并行流程中产生的交错记录ID不参与当前产品判断，双Y仍按独立会话记录ID归档。
        /// CHECK1 按当前测试模式上传本轮应存在的 ACW/DCW/IR 过程行，用于补齐前段电测追溯；
        /// CHECK2 从本轮最新非 IR 基础行读取 AOI 结果，上传独立 AOI 过程行及第二工站最终判定。
        /// </summary>
        /// <param name="stageTag">当前 CHECK 阶段标识，用于日志区分 CHECK1 与 CHECK2。</param>
        /// <param name="stationCode">MES 过程数据工站号；CHECK1 使用一工站，CHECK2 使用二工站。</param>
        /// <param name="machineId">当前设备编号，用于 MES 过程数据设备维度追溯。</param>
        /// <param name="partnoid">当前产品规格编码，来自扫码建账或 MES 解析结果。</param>
        /// <param name="wocode">当前产品工单号，用于定位本地 SQLite 工单库并写入 MES。</param>
        /// <param name="sn">当前产品序列号，用于读取同一产品的 ACW/DCW/IR 过程数据。</param>
        /// <param name="resultstr">当前 CHECK 综合判定结果，作为 MES 过程数据的最终业务结果文本。</param>
        /// <param name="uploadAllModes">true 表示按本轮测试模式上传全部期望电测过程；false 表示上传一条 AOI 过程记录。</param>
        /// <param name="failReason">失败原因；成功时为空，供上传专用日志使用。</param>
        /// <param name="notTestedTvInfoMarker">仅标准线 CHECK1 本轮无电测时传入的归档标记；其它场景传 null，不启用未测分支。</param>
        /// <param name="lostModes">本轮确认结果丢失的期望模式集合；用于从正常上传期望集合中剔除。</param>
        /// <param name="lostRowIds">本轮补写的 [TV_RESULT_LOST] 独立行 ID 集合；与正常行并存上传。</param>
        /// <returns>全部目标过程行写入 MES 成功时返回 true；任一目标行失败时返回 false，并写入现场日志。</returns>
        private bool SaveStandardElectricalProcessDataToMes(string stageTag, string stationCode, string machineId,
            string partnoid, string wocode, string sn, string resultstr, bool uploadAllModes, out string failReason,
            string notTestedTvInfoMarker = null, List<string> lostModes = null, List<long> lostRowIds = null)
        {
            failReason = string.Empty;
            bool hasLostRows = lostRowIds != null && lostRowIds.Count > 0;
            List<sqlite.ElectricalTestProcessRow> rows = sqlite.GetStandardElectricalTestProcessRows(wocode, partnoid, sn);

            // 并列新增「传本轮扫码行」分支：只覆盖标准线 CHECK1、本轮确实未形成 ACW/DCW/IR 电测行的 A/B 类。
            // 原两道门禁（rows.Count==0 与轮次边界）完整保留，参数下发失败仍走正常 [ACW] 失败行上传，
            // 历史 ACW 行绝不会被错当本轮上传。已补写 [TV_RESULT_LOST] 独立行的双测场景走下方正常行+丢失行并存上传。
            if (stageTag == "CHECK1" && uploadAllModes && !string.IsNullOrEmpty(notTestedTvInfoMarker) && !hasLostRows)
            {
                long attemptId = sqlite.GetLatestStandardAttemptRecordId(wocode, partnoid, sn);
                long withstandId = rows
                    .Where(row => !string.Equals(row.TestMode, "IR", StringComparison.OrdinalIgnoreCase))
                    .Select(row => row.Id)
                    .DefaultIfEmpty(-1)
                    .Max();
                if (attemptId > 0 && withstandId < attemptId)
                {
                    return SaveNotTestedAttemptToMes(stageTag, stationCode, machineId, partnoid, wocode, sn,
                        resultstr, notTestedTvInfoMarker, attemptId, out failReason);
                }
            }

            if (!hasLostRows)
            {
                if (rows.Count == 0)
                {
                    failReason = "本地未找到本轮ACW/DCW/IR电测过程行，未上传历史数据";
                    writeLog($"[{stageTag}] MES过程数据上传失败，SN={sn}, WO={wocode}, 原因={failReason}", true);
                    return false;
                }

                long latestAttemptRecordId = sqlite.GetLatestStandardAttemptRecordId(wocode, partnoid, sn);
                long latestWithstandRecordId = rows
                    .Where(row => !string.Equals(row.TestMode, "IR", StringComparison.OrdinalIgnoreCase))
                    .Select(row => row.Id)
                    .DefaultIfEmpty(-1)
                    .Max();
                if (latestAttemptRecordId <= 0 || latestWithstandRecordId < latestAttemptRecordId)
                {
                    failReason = $"本轮未形成有效ACW/DCW记录，轮次记录ID={latestAttemptRecordId}, 最新耐压记录ID={latestWithstandRecordId}；未上传历史数据";
                    writeLog($"[{stageTag}] MES过程数据上传跳过，SN={sn}, WO={wocode}, 原因={failReason}", true);
                    return false;
                }
            }

            sqlite.ElectricalTestProcessRow failedFirstTestRow = null;
            bool firstTestCommunicationFailure = false;
            bool secondTestSkippedAfterFirstFailure = !hasLostRows && TryGetStandardDualTestFirstFailure(
                wocode,
                partnoid,
                sn,
                out failedFirstTestRow,
                out firstTestCommunicationFailure);

            bool includeIr = uploadAllModes
                && !secondTestSkippedAfterFirstFailure
                && ShouldExpectStandardIrUpload(rows);
            List<string> expectedModes = secondTestSkippedAfterFirstFailure
                ? new List<string> { failedFirstTestRow.TestMode }
                : GetStandardExpectedElectricalModes(includeIr);
            if (lostModes != null && lostModes.Count > 0)
            {
                expectedModes = expectedModes
                    .Where(mode => !lostModes.Any(lost => string.Equals(lost, mode, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }
            if (secondTestSkippedAfterFirstFailure)
            {
                writeLog(
                    $"[{stageTag}] 双电测首项{(firstTestCommunicationFailure ? "通信异常" : "耐压NG")}后第二项按工艺跳过，"
                    + $"SN={sn}, WO={wocode}, MES仅上传实际执行的{failedFirstTestRow.TestMode}过程行");
            }

            List<sqlite.ElectricalTestProcessRow> expectedRows = SelectStandardRowsByExpectedModes(rows, expectedModes, stageTag, sn, wocode);
            bool allOk = expectedRows.Count == expectedModes.Count;

            if (!uploadAllModes)
            {
                sqlite.ElectricalTestProcessRow finalRow = SelectStandardFinalSnapshotRow(expectedRows);
                if (finalRow == null)
                {
                    failReason = $"本轮测试模式未找到最终AOI基础行，期望模式={string.Join(",", expectedModes.ToArray())}";
                    writeLog($"[{stageTag}] MES AOI过程数据上传失败，SN={sn}, WO={wocode}, 原因={failReason}", true);
                    return false;
                }

                bool aoiSaveOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveAoiProcessData(
                    stationCode,
                    machineId,
                    partnoid,
                    wocode,
                    sn,
                    finalRow.HasTakePhoto2 ? (bool?)finalRow.TakePhoto2 : null,
                    resultstr);

                string aoiStatus = !finalRow.HasTakePhoto2 ? "待检测" : (finalRow.TakePhoto2 ? "OK" : "NG");
                if (!aoiSaveOk) failReason = $"MES AOI过程行写入失败，AOI结果={aoiStatus}";
                else if (!allOk) failReason = "本轮期望电测过程行不完整";
                writeLog($"[{stageTag}] MES AOI过程数据上传{(aoiSaveOk ? "成功" : "失败")}，SN={sn}, WO={wocode}, AOI结果={aoiStatus}, 结果={resultstr}", !aoiSaveOk);
                return allOk && aoiSaveOk;
            }

            if (expectedRows.Count == 0 && !hasLostRows)
            {
                failReason = $"本轮测试模式未找到可上传电测行，期望模式={string.Join(",", expectedModes.ToArray())}";
                writeLog($"[{stageTag}] MES过程数据上传失败，SN={sn}, WO={wocode}, 原因={failReason}", true);
                return false;
            }

            foreach (var row in expectedRows)
            {
                // 正常路径幂等：按本轮行 MES_UPLOADED 标志去重，重复 CHECK1 不重复插行；MES 失败未置位仍可补传。
                if (sqlite.IsMesUploaded(wocode, partnoid, sn, row.Id))
                {
                    writeLog($"[{stageTag}] 本轮电测行已上传MES，跳过重复插入，SN={sn}, WO={wocode}, rowId={row.Id}, 模式={row.TestMode}");
                    continue;
                }
                var persistedTvInfo = GetLocalizedTvStatus(row.TVInfo);
                bool saveOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveStandardBusBarData(
                    stationCode, machineId, partnoid, wocode, sn,
                    row.TakePhoto1, row.Res, row.TVMaxVoltage, row.DCStableMaxVoltage, row.TVMaxCurrent, row.TVMeterID, persistedTvInfo, row.TVResult,
                    row.PressureMax, row.PressureAverage, row.PressureMin, row.PressureResult, row.TakePhoto2, resultstr,
                    row.DCStableMaxCurrent, row.CurrentHighLimit, row.CurrentLowLimit);
                if (saveOk) sqlite.MarkMesUploaded(wocode, partnoid, sn, row.Id);

                writeLog($"[{stageTag}] MES过程数据上传{(saveOk ? "成功" : "失败")}，SN={sn}, WO={wocode}, 模式={row.TestMode}, TVInfo={persistedTvInfo}, 结果={resultstr}", !saveOk);
                if (!saveOk) failReason = $"模式={row.TestMode} 的 MES 过程行写入失败";
                allOk = allOk && saveOk;
            }

            // 双测丢失项补写行：与另一项正常行并存上传，电测字段 NULL、阻值/压力按本轮实测（有则传、无则 NULL）。
            if (hasLostRows)
            {
                foreach (long lostRowId in lostRowIds)
                {
                    if (sqlite.IsMesUploaded(wocode, partnoid, sn, lostRowId))
                    {
                        writeLog($"[{stageTag}] 本轮落库异常补写行已上传MES，跳过重复插入，SN={sn}, WO={wocode}, rowId={lostRowId}");
                        continue;
                    }
                    var lostSnapshot = sqlite.GetStandardAttemptSnapshotRow(wocode, partnoid, sn, lostRowId);
                    if (lostSnapshot == null)
                    {
                        failReason = $"落库异常补写行读取失败，rowId={lostRowId}";
                        writeLog($"[{stageTag}] MES过程数据上传失败（落库异常补写行），SN={sn}, WO={wocode}, 原因={failReason}", true);
                        allOk = false;
                        continue;
                    }
                    string lostStation = string.IsNullOrWhiteSpace(lostSnapshot.StationCode) ? stationCode : lostSnapshot.StationCode;
                    string lostMachine = string.IsNullOrWhiteSpace(lostSnapshot.EquipmentId) ? machineId : lostSnapshot.EquipmentId;
                    string lostPart = string.IsNullOrWhiteSpace(lostSnapshot.PartNoId) ? partnoid : lostSnapshot.PartNoId;
                    string lostWo = string.IsNullOrWhiteSpace(lostSnapshot.WoCode) ? wocode : lostSnapshot.WoCode;
                    string lostSn = string.IsNullOrWhiteSpace(lostSnapshot.Sn) ? sn : lostSnapshot.Sn;
                    bool lostSaveOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveNullableBusBarData(
                        lostStation, lostMachine, lostPart, lostWo, lostSn,
                        lostSnapshot.TakePhoto1, lostSnapshot.Res,
                        null, null, null, null, TvResultLostTvInfoMarker, null,
                        lostSnapshot.PressureMax, lostSnapshot.PressureAverage, lostSnapshot.PressureMin, lostSnapshot.PressureResult,
                        null, resultstr);
                    if (lostSaveOk)
                    {
                        sqlite.MarkMesUploaded(wocode, partnoid, sn, lostRowId);
                        sqlite.UpdateProcessTvInfoMarker(wocode, partnoid, sn, lostRowId, TvResultLostTvInfoMarker);
                    }
                    writeLog($"[{stageTag}] MES过程数据上传{(lostSaveOk ? "成功" : "失败")}（电测结果落库异常补写行），SN={sn}, WO={wocode}, rowId={lostRowId}, TVInfo={TvResultLostTvInfoMarker}, 结果={resultstr}", !lostSaveOk);
                    if (!lostSaveOk) failReason = $"落库异常补写行 rowId={lostRowId} 的 MES 过程行写入失败";
                    allOk = allOk && lostSaveOk;
                }
            }

            return allOk;
        }

        /// <summary>判断 TVInfo 是否为「未测 / 复测拦截 / 电测结果落库异常」三类归档标记之一，供幂等判断使用。</summary>
        private static bool IsNoElectricalEvidenceMarker(string tvInfo)
        {
            if (string.IsNullOrWhiteSpace(tvInfo)) return false;
            return tvInfo.StartsWith(TvStatusTranslator.NotTestedMarkerPrefix, StringComparison.OrdinalIgnoreCase)
                || tvInfo.StartsWith(TvStatusTranslator.RetestLimitNotTestedMarkerPrefix, StringComparison.OrdinalIgnoreCase)
                || tvInfo.StartsWith(TvStatusTranslator.TvResultLostMarkerPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 按本轮期望模式集合与实际本轮电测行集合逐项比对，找出「真测过但结果丢失」的模式：
        /// 缺期望模式且该模式存在本轮「已测待落库」状态即判丢失。首项 NG/通信异常按工艺跳过第二项时收窄期望集合，不误判。
        /// </summary>
        private List<string> FindLostElectricalModes(string wocode, string partnoid, string sn,
            List<sqlite.ElectricalTestProcessRow> checkElectricalRows,
            List<string> expectedElectricalModes,
            long latestRowId,
            out List<sqlite.TvResultPendingCommitRow> pendingRows)
        {
            var lost = new List<string>();
            pendingRows = sqlite.GetTvResultPendingCommitRows(wocode, partnoid, sn, latestRowId);
            if (pendingRows == null || pendingRows.Count == 0) return lost;

            sqlite.ElectricalTestProcessRow failedFirst;
            bool firstCommFailure;
            bool secondSkipped = TryGetStandardDualTestFirstFailure(wocode, partnoid, sn,
                out failedFirst, out firstCommFailure);
            var expected = secondSkipped && failedFirst != null
                ? new List<string> { failedFirst.TestMode }
                : (expectedElectricalModes ?? new List<string>());

            long roundStartRowId = pendingRows.Where(p => p.AttemptRowId > 0)
                .Select(p => p.AttemptRowId).DefaultIfEmpty(latestRowId).Min();
            var actualModes = new HashSet<string>(
                (checkElectricalRows ?? new List<sqlite.ElectricalTestProcessRow>())
                    .Where(r => r.Id >= roundStartRowId)
                    .Select(r => r.TestMode), StringComparer.OrdinalIgnoreCase);
            var pendingModes = new HashSet<string>(
                pendingRows.Select(p => p.TestMode ?? string.Empty), StringComparer.OrdinalIgnoreCase);

            foreach (string mode in expected)
            {
                if (string.IsNullOrWhiteSpace(mode)) continue;
                if (!actualModes.Contains(mode) && pendingModes.Contains(mode)) lost.Add(mode);
            }
            return lost;
        }

        /// <summary>
        /// 上传「本轮未形成电测行」的扫码行（A 类绕开耐压 / B 类入口拦截 / TV_RESULT_LOST 电测结果落库异常）。
        /// 按 rowId 精确读取带 NULL 语义的本地快照；电测字段恒写 NULL，A 类与 TV_RESULT_LOST 阻值/压力照传本轮实测值
        /// （有则传、无则 NULL），B 类阻值/压力与本地一致均为 NULL。MES 写入成功后才按 rowId 回写本地 TVInfo 同一标记；
        /// 本地标记兼作本轮已上传幂等标志，同一轮重复 CHECK1 不再重复插入 MES。
        /// </summary>
        private bool SaveNotTestedAttemptToMes(string stageTag, string stationCode, string machineId,
            string partnoid, string wocode, string sn, string resultstr, string marker, long attemptId, out string failReason)
        {
            failReason = string.Empty;
            sqlite.NullableAttemptSnapshotRow snapshot = sqlite.GetStandardAttemptSnapshotRow(wocode, partnoid, sn, attemptId);
            if (snapshot == null || snapshot.Id <= 0)
            {
                failReason = $"本轮未测行上传失败，无法按rowId={attemptId}读取本轮扫码行";
                writeLog($"[{stageTag}] MES过程数据上传失败（本轮未测），SN={sn}, WO={wocode}, 原因={failReason}", true);
                return false;
            }

            // 幂等判断：本地已是任一「未测/复测拦截/落库异常」标记即视为本轮已上传，避免异标记重复插行。
            if (IsNoElectricalEvidenceMarker(snapshot.TVInfo))
            {
                writeLog($"[{stageTag}] 本轮未测/落库异常行已上传，跳过重复插入MES，SN={sn}, WO={wocode}, rowId={snapshot.Id}, 本地TVInfo={snapshot.TVInfo}, 期望标记={marker}");
                return true;
            }

            bool isB = string.Equals(marker, RetestLimitNotTestedTvInfoMarker, StringComparison.Ordinal);
            string rowStation = string.IsNullOrWhiteSpace(snapshot.StationCode) ? stationCode : snapshot.StationCode;
            string rowMachine = string.IsNullOrWhiteSpace(snapshot.EquipmentId) ? machineId : snapshot.EquipmentId;
            string rowPart = string.IsNullOrWhiteSpace(snapshot.PartNoId) ? partnoid : snapshot.PartNoId;
            string rowWo = string.IsNullOrWhiteSpace(snapshot.WoCode) ? wocode : snapshot.WoCode;
            string rowSn = string.IsNullOrWhiteSpace(snapshot.Sn) ? sn : snapshot.Sn;

            bool saveOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveNullableBusBarData(
                rowStation, rowMachine, rowPart, rowWo, rowSn,
                snapshot.TakePhoto1,
                isB ? null : snapshot.Res,
                null, null, null, null, marker, null,
                isB ? null : snapshot.PressureMax,
                isB ? null : snapshot.PressureAverage,
                isB ? null : snapshot.PressureMin,
                isB ? null : snapshot.PressureResult,
                null, resultstr);

            if (saveOk)
            {
                // MES 成功后才回写本地标记；按 rowId 限定且仅当 TVInfo 为空或已是同一标记，绝不覆盖电测行。
                if (!sqlite.UpdateProcessTvInfoMarker(wocode, partnoid, sn, snapshot.Id, marker))
                    writeLog($"[{stageTag}] ⚠ MES已成功但本地标记回写失败，下轮可能重复上传，SN={sn}, WO={wocode}, rowId={snapshot.Id}, TVInfo={marker}", true);
            }
            else
            {
                failReason = $"本轮未测行MES写入失败，rowId={snapshot.Id}, TVInfo={marker}，本地未写标记保留重试机会";
            }
            writeLog($"[{stageTag}] MES过程数据上传{(saveOk ? "成功" : "失败")}（本轮未测），SN={sn}, WO={wocode}, "
                + $"rowId={snapshot.Id}, TVInfo={marker}, 结果={resultstr}", !saveOk);
            return saveOk;
        }

        /// <summary>
        /// 保存 AOI 点检过程数据到 MES。
        /// AOI 点检沿用现有点检判定和综合结果，只把归档字段组织为独立 AOI 记录，
        /// 使耐压点检、IR 点检和 AOI 点检在 Navicat 导出中保持可区分的业务语义。
        /// </summary>
        /// <param name="stageTag">CHECK1 或 CHECK2 阶段标识，用于现场日志定位。</param>
        /// <param name="stationCode">本次点检上传使用的 MES 工站代码。</param>
        /// <param name="machineId">执行点检的设备编号。</param>
        /// <param name="record">内存中的点检产品记录，用于提供产品身份信息。</param>
        /// <param name="aoiResult">AOI 实测结果；true 表示合格，false 表示不合格，null 表示 AOI 尚未检测。</param>
        /// <param name="resultText">现有点检综合结果文案，继续写入 MES RESULT 字段。</param>
        /// <returns>MES 插入成功时返回 true；记录缺失或上传失败时返回 false。</returns>
        private bool SaveAoiInspectionProcessDataToMes(string stageTag, string stationCode, string machineId,
            ProductInfoRecord record, bool? aoiResult, string resultText)
        {
            if (record == null || record.Productinfo == null)
            {
                writeLog($"[{stageTag}] MES AOI点检过程数据上传失败，原因=点检产品记录为空", true);
                return false;
            }

            bool saveOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveAoiProcessData(
                stationCode,
                machineId,
                record.Productinfo.PartNOID,
                record.Productinfo.WOCODE,
                record.Productinfo.SN,
                aoiResult,
                resultText);

            string aoiStatus = !aoiResult.HasValue ? "待检测" : (aoiResult.Value ? "OK" : "NG");
            writeLog($"[{stageTag}] MES AOI点检过程数据上传{(saveOk ? "成功" : "失败")}，SN={record.Productinfo.SN}, AOI结果={aoiStatus}, 结果={resultText}", !saveOk);
            return saveOk;
        }

        /// <summary>
        /// 标准产线 CHECK 报工对耐压可信态的归类。
        /// Trusted：ACW/DCW 已形成仪器可信结束态，或双电测首项真实耐压 NG 已构成完整失败结论，按综合校验原文报工；
        /// CommunicationFailure：已有电测行且 TVInfo 标记通信异常，按 COMM_FAIL 归入 NG2，便于与测前参数异常区分；
        /// NotTested：本轮起点缺失，或本轮 ID 边界内缺少期望 ACW/DCW 过程行（含复测仅完成首项、历史次项仍在库的情形），文案与真阻值/压力 NG 区分。
        /// </summary>
        private enum StandardTvReportKind
        {
            Trusted,
            CommunicationFailure,
            NotTested
        }

        /// <summary>
        /// 按本轮期望 ACW/DCW 行是否齐全、是否通信异常，决定标准产线 CHECK 报工文案口径。
        /// 轮次边界与 SelectStandardRowsByExpectedModes / GetExpectedElectricalTestResult 一致：
        /// 以期望清单中第一个非 IR 模式的最新行为本轮起点，后续模式只接受 ID 不早于该起点的行，避免复测时用历史 DCW/ACW 充数成 Trusted。
        /// AOI-only 不看电测门禁；双电测首项真实耐压 NG 后第二项工艺跳过视为可信失败结论；
        /// 本轮内同时缺行与通信异常时优先归为通信异常；起点模式本身缺失则归为 NotTested。
        /// 不影响点检不报工规则；双Y产线仍使用各自归档门禁。
        /// </summary>
        /// <param name="wocode">当前产品工单号，用于定位 SQLite 工单库。</param>
        /// <param name="partnoid">当前产品规格编码。</param>
        /// <param name="sn">当前产品序列号。</param>
        /// <returns>Trusted / CommunicationFailure / NotTested 三选一。</returns>
        private StandardTvReportKind ClassifyStandardTvReportKind(string wocode, string partnoid, string sn)
        {
            if (IsAoiOnlyMode)
            {
                return StandardTvReportKind.Trusted;
            }

            // 新轮只有扫码占位时，上一轮通信异常属于历史证据，不能覆盖本轮拍照或参数结论。
            long attemptId = sqlite.GetLatestStandardAttemptRecordId(wocode, partnoid, sn);
            List<sqlite.ElectricalTestProcessRow> rows = sqlite.GetStandardElectricalTestProcessRows(wocode, partnoid, sn);
            if (attemptId <= 0 || !rows.Any(item => item.Id >= attemptId
                && !string.Equals(item.TestMode, "IR", StringComparison.OrdinalIgnoreCase)))
                return StandardTvReportKind.NotTested;

            sqlite.ElectricalTestProcessRow failedFirstTestRow;
            bool firstTestCommunicationFailure;
            if (TryGetStandardDualTestFirstFailure(
                wocode,
                partnoid,
                sn,
                out failedFirstTestRow,
                out firstTestCommunicationFailure)
                && !firstTestCommunicationFailure)
            {
                return StandardTvReportKind.Trusted;
            }

            List<string> expectedModes = GetStandardExpectedElectricalModes(includeIr: false);
            string firstNonIrMode = expectedModes.FirstOrDefault(mode =>
                !string.Equals(mode, "IR", StringComparison.OrdinalIgnoreCase));
            sqlite.ElectricalTestProcessRow roundStartRow = rows
                .Where(item => string.Equals(item.TestMode, firstNonIrMode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.Id)
                .FirstOrDefault();

            // 本轮首模式尚未落库：与 MES 过程筛选无法定位起点相同，按未测处理，不借用历史同模式行。
            if (roundStartRow == null)
            {
                return StandardTvReportKind.NotTested;
            }

            bool anyMissing = false;
            bool anyCommunicationFailure = false;
            foreach (string mode in expectedModes)
            {
                sqlite.ElectricalTestProcessRow row = rows
                    .Where(item => string.Equals(item.TestMode, mode, StringComparison.OrdinalIgnoreCase))
                    .Where(item => item.Id >= roundStartRow.Id)
                    .OrderByDescending(item => item.Id)
                    .FirstOrDefault();
                if (row == null)
                {
                    anyMissing = true;
                    continue;
                }

                if (BusbarCompressionSystem.Utils.TvStatusTranslator.IsCommunicationFailure(row.TVInfo))
                {
                    anyCommunicationFailure = true;
                }
            }

            if (anyCommunicationFailure)
            {
                return StandardTvReportKind.CommunicationFailure;
            }

            if (anyMissing)
            {
                return StandardTvReportKind.NotTested;
            }

            return StandardTvReportKind.Trusted;
        }

        /// <summary>
        /// 「旧改写」实际生效的类别。返回值用于让<b>落库</b>与机器人回包 / MES 文案保持一致
        /// （回包说 NG3 而库里写 NULL，会导致查询外挂查不出"本轮未测试"，也无法锁定通讯异常）。
        /// </summary>
        private enum StandardTvOutcomeOverride
        {
            /// <summary>未改写（新体系已判定 / 耐压可信 / 保留明确主因）。</summary>
            None = 0,

            /// <summary>改写为 NG2 高风险：电测通讯异常。</summary>
            CommunicationFailure = 1,

            /// <summary>改写为 NG3 低风险：本轮电测未测试。</summary>
            NotTested = 2
        }

        /// <summary>
        /// 将通信异常 / 本轮未测映射为机器人回包与可区分的 MES 原因文案。
        /// 通信异常 → <b>NG2 高风险</b>（客户决策 2-b：产品已测但结果不可信）；
        /// 本轮未测 → <b>NG3 低风险</b>（产品尚未测，可重测）。
        /// 标准线 NG1 已由入口或前检确定，按原主因报工。未测场景保留已有明确主因。
        /// </summary>
        /// <param name="kind">ClassifyStandardTvReportKind 的归类结果。</param>
        /// <param name="checkCode">sqlite.Check1/Check2 返回码：0合格，1拍照，2耐压，3阻值或压力，4AOI。</param>
        /// <param name="msg">机器人回包，可被改写。</param>
        /// <param name="resultstr">MES 报工与界面校验结果文案。</param>
        /// <param name="stageTag">CHECK1 或 CHECK2，写入现场日志。</param>
        /// <param name="sn">当前产品序列号。</param>
        /// <returns>本次实际生效的改写类别；<see cref="StandardTvOutcomeOverride.None"/> 表示未改写。</returns>
        private StandardTvOutcomeOverride ApplyStandardIncompleteTvReportOutcome(
            StandardTvReportKind kind,
            int checkCode,
            ref string msg,
            ref string resultstr,
            string stageTag,
            string sn)
        {
            if (kind == StandardTvReportKind.CommunicationFailure)
            {
                msg = NgRiskLevel.HighProtocol;
                resultstr = NgRiskLevel.HighProtocol + "|" + NgFailureCodes.CommFail + "|" +
                            NgFailureCodes.GetDisplayName(NgFailureCodes.CommFail);
                writeLog($"[{stageTag}] 电测通讯异常按{msg}高风险分流并报工（产品已测但结果不可信），SN={sn}", true);
                return StandardTvOutcomeOverride.CommunicationFailure;
            }

            if (kind == StandardTvReportKind.NotTested && checkCode != 1)
            {
                msg = NgRiskLevel.LowProtocol;                       // 保持 NG3（产品尚未测 → 低风险可重测）
                resultstr = NgRiskLevel.LowProtocol + "|" + NgFailureCodes.CommFail + "|电测未测试";
                writeLog($"[{stageTag}] 本轮电测未测试按{msg}分流并报工，SN={sn}", true);
                return StandardTvOutcomeOverride.NotTested;
            }

            return StandardTvOutcomeOverride.None;
        }

        /// <summary>
        /// 判断标准 CHECK1 是否应把 IR 作为本轮 MES 过程数据上传对象。
        /// 当前工艺的第一个 ACW/DCW 最新行作为本轮起点；只有起点之后实际产生的 IR 行才进入 CHECK1 判定和 MES 追溯。
        /// M3033 表示仪器可用能力，未触发 IR 的产品保持 ACW/DCW 判定口径；同 SN 历史 IR 行保留在 SQLite 供追溯。
        /// </summary>
        /// <param name="rows">同一产品从 SQLite 读取到的 ACW/DCW/IR 最新过程快照。</param>
        /// <returns>true 表示本轮已形成 IR 过程行，CHECK1 与 MES 需要纳入 IR；false 表示本轮只按 ACW/DCW 测试模式处理。</returns>
        private bool ShouldExpectStandardIrUpload(List<sqlite.ElectricalTestProcessRow> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                return false;
            }

            string firstNonIrMode = GetStandardExpectedElectricalModes(includeIr: false)
                .FirstOrDefault(mode => !string.Equals(mode, "IR", StringComparison.OrdinalIgnoreCase));
            var roundStartRow = rows
                .Where(row => string.Equals(row.TestMode, firstNonIrMode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(row => row.Id)
                .FirstOrDefault();
            var latestIrRow = rows
                .Where(row => string.Equals(row.TestMode, "IR", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(row => row.Id)
                .FirstOrDefault();

            return roundStartRow != null
                && latestIrRow != null
                && latestIrRow.Id >= roundStartRow.Id;
        }

        /// <summary>
        /// 根据当前测试模式生成标准产线 CHECK 阶段的期望电测模式清单。
        /// 该清单决定 CHECK1 与 MES 的过程数据读取边界：单测只取对应 ACW 或 DCW，双测按工艺顺序取 ACW 与 DCW，本轮已形成 IR 行时追加 IR。
        /// </summary>
        /// <param name="includeIr">true 表示本轮 CHECK1 需要包含 IR 过程追溯；false 表示仅生成 ACW/DCW 期望模式。</param>
        /// <returns>按工艺顺序排列的期望电测模式，值为 ACW、DCW、IR。</returns>
        private List<string> GetStandardExpectedElectricalModes(bool includeIr)
        {
            var expectedModes = new List<string>();
            switch (DataModel.Settingmodel.CurrentTestMode)
            {
                case AT9620.ElectricalTestMode.ACWOnly:
                    expectedModes.Add("ACW");
                    break;
                case AT9620.ElectricalTestMode.DCWOnly:
                    expectedModes.Add("DCW");
                    break;
                case AT9620.ElectricalTestMode.ACWThenDCW:
                    expectedModes.Add("ACW");
                    expectedModes.Add("DCW");
                    break;
                case AT9620.ElectricalTestMode.DCWThenACW:
                    expectedModes.Add("DCW");
                    expectedModes.Add("ACW");
                    break;
                default:
                    expectedModes.Add("ACW");
                    writeLog($"[MES过程数据] 测试模式未识别，按只测交流口径上传，当前模式={DataModel.Settingmodel.CurrentTestMode}", true);
                    break;
            }

            if (includeIr)
            {
                expectedModes.Add("IR");
            }

            return expectedModes;
        }

        /// <summary>
        /// 从 SQLite 电测快照中按期望模式各选择最新一条过程行。
        /// 当前测试模式的第一个非 IR 行作为本轮电测起点；只有 ID 不早于该起点的行允许进入 MES 上传，避免同一 SN 上一轮未清掉的模式行混入本轮。
        /// </summary>
        /// <param name="rows">同一产品从 SQLite 读取到的 ACW/DCW/IR 最新过程快照。</param>
        /// <param name="expectedModes">本轮测试模式要求上传的 ACW/DCW/IR 模式清单。</param>
        /// <param name="stageTag">当前 CHECK 阶段标识，用于现场日志定位。</param>
        /// <param name="sn">当前产品序列号，用于日志追溯。</param>
        /// <param name="wocode">当前产品工单号，用于日志追溯。</param>
        /// <returns>按期望模式顺序排列的 MES 上传候选行；缺失模式不会生成占位行。</returns>
        private List<sqlite.ElectricalTestProcessRow> SelectStandardRowsByExpectedModes(
            List<sqlite.ElectricalTestProcessRow> rows, List<string> expectedModes, string stageTag, string sn, string wocode)
        {
            var selectedRows = new List<sqlite.ElectricalTestProcessRow>();
            var missingModes = new List<string>();
            string firstNonIrMode = expectedModes.FirstOrDefault(mode => !string.Equals(mode, "IR", StringComparison.OrdinalIgnoreCase));
            var roundStartRow = rows
                .Where(item => string.Equals(item.TestMode, firstNonIrMode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.Id)
                .FirstOrDefault();

            if (roundStartRow == null)
            {
                writeLog($"[{stageTag}] MES过程数据上传失败，SN={sn}, WO={wocode}, 原因=无法定位本轮电测起点，期望首模式={firstNonIrMode}", true);
                return selectedRows;
            }

            foreach (string mode in expectedModes)
            {
                var row = rows
                    .Where(item => string.Equals(item.TestMode, mode, StringComparison.OrdinalIgnoreCase))
                    .Where(item => item.Id >= roundStartRow.Id)
                    .OrderByDescending(item => item.Id)
                    .FirstOrDefault();

                if (row == null)
                {
                    missingModes.Add(mode);
                    continue;
                }

                selectedRows.Add(row);
            }

            if (missingModes.Count > 0)
            {
                writeLog($"[{stageTag}] MES过程数据缺少期望电测行，SN={sn}, WO={wocode}, 当前测试模式={DataModel.Settingmodel.CurrentTestModeDisplay}, 缺少模式={string.Join(",", missingModes.ToArray())}", true);
            }

            return selectedRows;
        }

        /// <summary>
        /// 选择 CHECK2 写入 MES 的最终/AOI 快照行。
        /// CHECK2 的 AOI 判定写回当前测试模式期望的最新非 IR 电测行；IR 作为 CHECK1 过程追溯，不承载第二工站最终/AOI 快照。
        /// </summary>
        /// <param name="rows">同一产品按当前测试模式筛选后的 ACW/DCW 过程快照。</param>
        /// <returns>用于 CHECK2 单条 MES 过程数据上传的快照行；没有可用行时返回 null。</returns>
        private static sqlite.ElectricalTestProcessRow SelectStandardFinalSnapshotRow(List<sqlite.ElectricalTestProcessRow> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                return null;
            }

            var latestNonIrRow = rows
                .Where(row => !string.Equals(row.TestMode, "IR", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(row => row.Id)
                .FirstOrDefault();

            return latestNonIrRow;
        }

        /// <summary>
        /// 完成 IR 点检标准件在 CHECK 阶段的结果结算与机器人分流回执。
        /// 实测 OK 始终返回 OK，实测 NG 始终返回 NG2；IR NG 标准件被正确识别时仍进入 NG 分流。
        /// 本次扫码上下文隔离固定 SN 的相邻点检轮次；点检期望用于日志和 MES 留档，D1015 与机器人持续表达仪器实测结果。
        /// </summary>
        /// <param name="stageTag">CHECK1 或 CHECK2 阶段名称，用于日志和现场追溯。</param>
        /// <param name="stationCode">MES 过程数据工站号；CHECK1 使用一工站，CHECK2 使用二工站。</param>
        /// <param name="productInfo">CHECK 从 PLC 产品码解析的 SN、工单和当前料号。</param>
        private void HandleIrInspectionCheck(string stageTag, string stationCode, Productinfo productInfo)
        {
            if (productInfo == null
                || string.IsNullOrWhiteSpace(productInfo.SN)
                || string.IsNullOrWhiteSpace(productInfo.WOCODE))
            {
                writeLog($"[{stageTag}] IR点检产品码不完整，已返回{NgRiskLevel.HighProtocol}进入NG分流（FailureCode={NgFailureCodes.CommFail}）。", true);
                UploadAuditLogger.Log(stageTag, productInfo == null ? null : productInfo.SN,
                    productInfo == null ? null : productInfo.WOCODE, "MES过程上传", false,
                    "IR点检产品码不完整，未上传MES过程数据");
                SendMsgRobot(NgRiskLevel.HighProtocol);
                return;
            }

            InspectionRunContext resultContext;
            bool currentRunKnown;
            bool hasCurrentRunResult = TryGetIrInspectionResult(
                productInfo.SN,
                productInfo.WOCODE,
                out resultContext,
                out currentRunKnown);

            if (!hasCurrentRunResult)
            {
                string missingReason = currentRunKnown
                    ? "本轮IR测试结果尚未形成"
                    : "本次点检扫码上下文缺失";
                writeLog($"[{stageTag}] IR点检结算失败，SN={productInfo.SN}, WO={productInfo.WOCODE}, 原因={missingReason}，已返回{NgRiskLevel.HighProtocol}进入NG分流（FailureCode={NgFailureCodes.CommFail}）。", true);
                UploadAuditLogger.Log(stageTag, productInfo.SN, productInfo.WOCODE, "MES过程上传", false,
                    "IR点检结算失败：" + missingReason);
                SendMsgRobot(NgRiskLevel.HighProtocol);
                return;
            }

            bool actualOk = resultContext.IrActualOk.Value;
            bool expectedOk = IsIrOkInspectionSn(productInfo.SN);
            bool inspectionPassed = actualOk == expectedOk;
            string expectedText = expectedOk ? "OK" : "NG";
            string actualText = actualOk ? "OK" : "NG";
            // IR 只有两点制 GD/NG，无法再细分等级；客户决策 2-b：产品已测、结果不可信 → 保持高风险口径
            string robotMessage = actualOk ? NgRiskLevel.OkProtocol : NgRiskLevel.HighProtocol;
            string resultstr = $"IR_{expectedText}点检{(inspectionPassed ? "通过" : "不通过")}(实测{actualText})";

            string inspectionPartNoId = string.IsNullOrWhiteSpace(resultContext.PartNoId)
                ? productInfo.PartNOID
                : resultContext.PartNoId;
            bool hasArchiveContext = !string.IsNullOrWhiteSpace(inspectionPartNoId);
            bool saveOk = false;
            string mesArchiveStatus;
            if (hasArchiveContext)
            {
                string persistedTvInfo = GetLocalizedTvStatus(resultContext.IrInfo);
                saveOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveBusBarData(
                    stationCode,
                    DataModel.Settingmodel.SETTING_DATA.MachineID,
                    inspectionPartNoId,
                    productInfo.WOCODE,
                    productInfo.SN,
                    false,
                    resultContext.ContactResistance,
                    resultContext.IrResistance,
                    null,
                    resultContext.IrLeakCurrent,
                    resultContext.IrMeterId,
                    persistedTvInfo,
                    actualOk,
                    0,
                    0,
                    0,
                    false,
                    false,
                    resultstr);
                mesArchiveStatus = saveOk ? "成功" : "失败";
            }
            else
            {
                mesArchiveStatus = "跳过(点检料号为空)";
                writeLog($"[{stageTag}] IR点检MES留档跳过，SN={productInfo.SN}, WO={productInfo.WOCODE}, 原因=点检料号为空", true);
            }

            UploadAuditLogger.Log(stageTag, productInfo.SN, productInfo.WOCODE, "本地落库", resultContext.IrProcessRowSaved,
                resultContext.IrProcessRowSaved ? "IR点检过程行已留库" : "IR点检过程行留库失败", resultstr);
            UploadAuditLogger.Log(stageTag, productInfo.SN, productInfo.WOCODE, "MES过程上传",
                hasArchiveContext ? (bool?)saveOk : null,
                hasArchiveContext ? mesArchiveStatus : "IR点检MES留档跳过：点检料号为空", resultstr);
            UploadAuditLogger.Log(stageTag, productInfo.SN, productInfo.WOCODE, "报工", null,
                "IR点检按设计不报工", resultstr);
            writeLog(
                $"[{stageTag}] IR点检结算，SN={productInfo.SN}, 期望={expectedText}, 实测={actualText}, 点检={(inspectionPassed ? "通过" : "不通过")}, 机器人返回={robotMessage}, SQLite留档={(resultContext.IrProcessRowSaved ? "成功" : "失败")}, MES留档={mesArchiveStatus}",
                !inspectionPassed || !resultContext.IrProcessRowSaved || !hasArchiveContext || !saveOk);
            SendMsgRobot(robotMessage);
        }

        /// <summary>
        /// 机器人TCP服务端消息接收处理方法
        /// 业务流程：机器人作为客户端连接本视觉系统，通过指令驱动各工位的检测流程
        /// 
        /// 指令类型说明：
        /// 1. "A"开头指令 - 拍照触发指令（如A1、A2等）
        ///    - 根据指令匹配视觉工具配置中的Command字段
        ///    - 自动切换对应相机的曝光时间
        ///    - 触发相机拍照并启动视觉检测流程
        /// 
        /// 2. "CHECK1" - 第一次数据校验（外观检测前）
        ///    - 从PLC读取当前产品编号（SN）
        ///    - 从PLC读取压力测试数据（平均值、最大值、最小值）
        ///    - 调用sqlite.Check1校验拍照留底、耐压测试、阻值测试
        ///    - 根据校验和 AOI 入口结果返回 OK 或 NG1 至 NG4 给机器人
        ///    - 按测试模式从 SQLite 上传本轮期望电测过程数据到 MES，并报工一次
        /// 
        /// 3. "CHECK2" - 第二次数据校验（最终出站前）
        ///    - 调用sqlite.Check2校验所有工序（包括外观检测）
        ///    - 根据校验结果返回OK/NG1~NG4给机器人
        ///    - 上传一条最终/AOI 快照到 MES，并按第二工站报工一次
        /// 
        /// - 机器人控制产品流转节奏，视觉系统被动响应
        /// - 通过两次CHECK实现分段校验：CHECK1拦截前工序不良品，CHECK2最终全检
        /// - 所有结果通过TCP即时反馈给机器人，实现自动分拣
        /// </summary>
        private void RobotTcpServer_MessageReceived(TCPServerH sender, object e)
        {
            string cmd = string.Empty;
            try
            {

                TCPevent TCPevent = (TCPevent)e;
                string rawCmd = (string)TCPevent.Msg ?? string.Empty;
                cmd = rawCmd.Trim(' ', '\t', '\r', '\n', '\0');
                if (cmd != rawCmd)
                {
                    writeLog($"机器人->视觉:{cmd}");
                }
                else
                {
                    writeLog($"机器人->视觉:{cmd}");
                }
                if (IsDualYElectricalTestDeployment() || IsDualYElectricalTestModeActive())
                {
                    writeLog($"[双Y电测] 忽略机器人TCP消息: {cmd}", true);
                    return;
                }

                DataModel.Processmodel.CMD = cmd;
                DataModel.FaraVisionDataModel.Processmodel.RCMD = cmd;

                if (cmd.StartsWith("A"))
                {

                    //#region 临时拍照代码
                    //string s = cmd.Replace("A", "");
                    //int cmdint = -1;
                    //if (int.TryParse(s, out cmdint))
                    //{
                    //    if (cmdint <= -1)
                    //    {
                    //        DataModel.Settingmodel.camedata4.CameraModel.camera.bnTriggerExec_Click();
                    //    }
                    //    else
                    //    {
                    //        DataModel.Settingmodel.camedata5.CameraModel.camera.bnTriggerExec_Click();
                    //    }
                    //}

                    //#endregion


                    #region 正确拍照代码

                    for (int i = 0; i < DataModel.FaraVisionDataModel.Processmodel.Tools.Count; i++)
                    {
                        if (DataModel.FaraVisionDataModel.Processmodel.Tools[i].Command == cmd)
                        {
                            // 仅在命中工程工具列表首项时清空全部工具状态，表示新一轮从配方起点起拍。
                            // 报警后从非首项 A* 断点续拍时不经过此处，保留已完成工具结果；漏拍工具仍为等待中/识别中，由「拍齐且全 OK」闸门拦截误放行。
                            if (i == 0)
                            {
                                ClearTools();
                            }
                            DataModel.FaraVisionDataModel.Processmodel.ToolIndex = i + 1;
                            int cameraindex = DataModel.FaraVisionDataModel.Processmodel.Tools[i].CameraIndex;
                            var triggerCamera = DataModel.FaraVisionDataModel.Processmodel.CameraList[cameraindex].CameraModel.camera;
                            string triggerContext = $"Command={cmd} ToolIndex={i + 1} CameraListIndex={cameraindex} CameraID={triggerCamera.CameraID}";
                            writeLog($"机器人->视觉:{cmd}开始设置参数 {triggerContext} ExposureUs={DataModel.FaraVisionDataModel.Processmodel.Tools[i].ExposureTime}", false);
                            DataModel.FaraVisionDataModel.Processmodel.CameraList[cameraindex].CameraModel.exposuretime = DataModel.FaraVisionDataModel.Processmodel.Tools[i].ExposureTime;
                            DataModel.FaraVisionDataModel.Processmodel.CameraList[cameraindex].CameraModel.camera.Exposure = DataModel.FaraVisionDataModel.Processmodel.Tools[i].ExposureTime;
                            DataModel.FaraVisionDataModel.Processmodel.CameraList[cameraindex].CameraModel.camera.bnSetParam_Click();
                            Thread.Sleep(DataModel.FaraVisionDataModel.Settingmodel.ACommandTriggerWaitMs);
                            writeLog($"机器人->视觉:{cmd}开始触发", false);
                            triggerCamera.TriggerSoftwareWithDiagnostics(triggerContext);
                            writeLog($"机器人->视觉:{cmd}软触发调用返回，SDK结果见相机诊断日志，收图以回调记录为准 {triggerContext}", false);

                            break;
                        }
                    }


                    #endregion






                }
                else if (cmd == "CHECK1")
                {
                    #region 读取产品编号
                    // Debug: 读取所有相关的5个地址块数据，用于排查偏移或数据错位问题
                    /*
                    string s_base = PLC_Readstring(DataModel.Settingmodel.AddressSN);
                    string s_25 = PLC_Readstring(DataModel.Settingmodel.AddressSN + 25);
                    string s_50 = PLC_Readstring(DataModel.Settingmodel.AddressSN + 50);
                    string s_75 = PLC_Readstring(DataModel.Settingmodel.AddressSN + 75);
                    string s_100 = PLC_Readstring(DataModel.Settingmodel.AddressSN + 100); // 这是 target

                    writeLog($"[CHECK1 Debug] 全地址数据读取详情:",false);
                    writeLog($"  AddressSN+0   (地址{DataModel.Settingmodel.AddressSN}) : [{s_base}]", false);
                    writeLog($"  AddressSN+25  (地址{DataModel.Settingmodel.AddressSN + 25}) : [{s_25}]", false);
                    writeLog($"  AddressSN+50  (地址{DataModel.Settingmodel.AddressSN + 50}) : [{s_50}]", false);
                    writeLog($"  AddressSN+75  (地址{DataModel.Settingmodel.AddressSN + 75}) : [{s_75}]", false);
                    writeLog($"  AddressSN+100 (地址{DataModel.Settingmodel.AddressSN + 100}) : [{s_100}] <== 当前使用的Target", false);

                    string s = s_100;
                    */

                    // CHECK1是机器人交互关口：读码失败时不使用旧SN，也不主动回NG。
                    // 现场约定是不回机器人结果即可阻止继续流转，由机器人/PLC超时或重试机制接管。
                    // writeLog($"[CHECK1 Debug] PLC原始读取值: [{s}]"); // 上方已记录，此行可省略
                    string snCode;
                    string woCode;
                    string rawCode;
                    if (!TryReadProductCodeFromPlc(DataModel.Settingmodel.AddressSN + 100, "CHECK1", out snCode, out woCode, out rawCode, 3, 500))
                    {
                        DataModel.Processmodel.TakePhotoTestMode2.Productinfo = new Productinfo()
                        {
                            SN = string.Empty,
                            WOCODE = string.Empty,
                            PartNOID = DataModel.Processmodel.PartNOID
                        };
                        writeLog("[CHECK1] 产品编码读取失败，已中止本次CHECK1且不回机器人结果，等待现场超时/重试机制接管。", true);
                        return;
                    }

                    string[] ss = new string[] { snCode, woCode };
                    int inspectionMatchCount = GetInspectionSnMatchCount(snCode);
                    if (inspectionMatchCount > 1)
                    {
                        writeLog($"[CHECK1] 点检SN配置重复，SN={snCode}, 命中配置数={inspectionMatchCount}，已返回{NgRiskLevel.HighProtocol}进入NG分流（FailureCode={NgFailureCodes.ConfigError}，不落 RISK_LEVEL 以免锁定点检SN）。", true);
                        SendMsgRobot(NgRiskLevel.HighProtocol);
                        return;
                    }

                    string productPartNoId = ResolveInspectionPartNo(
                        snCode, woCode, DataModel.Processmodel.PartNOID, "CHECK1");
                    //DataModel.Processmodel.TakePhotoTestModel.Productinfo = new Model.Record.Productinfo() { SN = ss[0], WOCODE = ss[1], PartNOID = "" };
                    DataModel.Processmodel.TakePhotoTestMode2.Productinfo = new Productinfo() { SN = snCode, WOCODE = woCode, PartNOID = productPartNoId };
                    App.Current.Dispatcher.BeginInvoke((Action)(() =>
                    {
                        DataModel.FaraVisionDataModel.Processmodel.SNList.Clear();
                        DataModel.FaraVisionDataModel.Processmodel.SNList.Add(snCode);
                    }));

                    #endregion

                    // 点检标准件跳过正常报工，耐压、IR、AOI 分别使用自己的过程结果口径。
                    bool isInspectionSN = IsInspectionSn(ss[0]);

                    // AOI 点检 SN：在 CHECK1 中无论实际测试结果如何，都强制返回 OK
                    bool isAoiInspectionSN = IsAoiInspectionSn(ss[0]);
                    bool isIrInspectionSN = IsIrInspectionSn(ss[0]);

                    if (isIrInspectionSN)
                    {
                        HandleIrInspectionCheck(
                            "CHECK1",
                            DataModel.Settingmodel.SETTING_DATA.StationCode,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo);
                        return;
                    }

                    if (isInspectionSN)
                    {
                        // 从 ProductInfoRecords 取数并做综合判断的整体思路：
                        // 1. 先用 SN 在集合中找到对应的 ProductInfoRecord；
                        // 2. 使用记录中的拍照、耐压、阻值、压力等字段进行一次「内存级」综合判定；
                        // 3. 不再调用 sqlite.Check1，避免重复访问数据库；
                        // 4. 仅将最终判定结果连同过程数据一起 SaveBusBarData 到 MES，不做报工。
                        // 点检SN码：和正常流程一样读取压力数据，但跳过数据库校验和报工
                        #region 读取压力数据
                        // 从PLC读取电测过程中的压力监控数据
                        // AddressPressure: 平均压力, +2: 最大压力, +4: 最小压力
                        UInt16 AveragePressure = PLC_ReadUint16(DataModel.Settingmodel.AddressPressure);
                        UInt16 MaxPressure = PLC_ReadUint16(DataModel.Settingmodel.AddressPressure + 2);
                        UInt16 MinPressure = PLC_ReadUint16(DataModel.Settingmodel.AddressPressure + 4);

                        // 压力判定逻辑：最大值不超标 且 最小值达标（确保压接到位且不过压）
                        bool PressureResult = MaxPressure <= DataModel.Processmodel.PressureParamter.Max_Pressure && MinPressure >= DataModel.Processmodel.PressureParamter.Min_Pressure;

                        bool inspectionPressureSaved = sqlite.UpdatePressure(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                           AveragePressure, MaxPressure, MinPressure, PressureResult);
                        updatepressure(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN, AveragePressure, MaxPressure, MinPressure, PressureResult);
                        TracePressureThresholdResult("点检CHECK1",
                            MaxPressure, MinPressure, AveragePressure, PressureResult,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE);

                        #endregion

                        // 点检SN码：根据实际测试数据进行综合判断（不调用数据库校验）
                        string MSG = NgRiskLevel.PhotoProtocol;
                        string resultstr = "拍照留底不良";
                        
                        // 从 ProductInfoRecords 中获取实际测试数据（拍照留底、耐压、阻值、压力等）
                        ProductInfoRecord pi = null;
                        foreach (var p in DataModel.Recordmodel.ProductInfoRecords)
                        {
                            if (DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN == p.Productinfo.SN)
                            {
                                pi = p;
                                break;
                            }
                        }

                        if (pi != null)
                        {
                            if (isAoiInspectionSN)
                            {
                                // AOI 点检 SN：CHECK1 场景下直接视为 OK（不考虑耐压/阻值等结果）
                                MSG = NgRiskLevel.OkProtocol;
                                resultstr = "合格";
                            }
                            else
                            {
                                // 耐压点检 SN：if 链结构保留（便于 review），但只产出 FailureCode，等级由分类器统一给
                                string inspectionFailureCode = null;
                                // 点检不读库，但"仪器码 → 等级"同样必须听 xml 的显式配置（否则 ERROR/RISELOW 点检会判成 NG2）
                                var evidence = new NgJudgementInput { TvInfo = pi.TVInfo };
                                if (!pi.TakePhoto1)
                                    inspectionFailureCode = NgFailureCodes.PrePhotoNg;
                                else if (pi.Res > DataModel.Processmodel.ResParameter.Max_Res)
                                {
                                    sqlite.WriteErrorLog("[追踪]点检阻值阈值判定",
                                        $"RES={pi.Res} > Max_Res={DataModel.Processmodel.ResParameter.Max_Res}",
                                        pi.Productinfo?.SN ?? "", pi.Productinfo?.WOCODE ?? "");
                                    inspectionFailureCode = NgFailureCodes.ResOver;
                                }
                                else if (pi.TVMaxVoltage == 0 || pi.TVMaxVoltage == -1 || !pi.TVResult)
                                {
                                    // 细分：通信异常 → COMM_FAIL(NG2)；仪器结束态 → 由 耐压状态映射.xml 决定等级
                                    // （改造前统一判 NG2，无法区分击穿/短路/超上限/超下限）
                                    TvStatusTranslator.ApplyTerminalEvidence(ref evidence, pi.TerminalStatus);
                                    inspectionFailureCode = evidence.TvFailureCode ?? NgFailureCodes.CommFail;
                                    if (evidence.TvFailureCode == null) evidence.TvConfiguredRisk = null;
                                }
                                // 压力失败判定为NG3（与阻值同级）
                                // 直接使用本地变量PressureResult，避免异步更新时序问题导致误判
                                // 因为updatepressure()是异步的(BeginInvoke)，此时pi.Pressure_Result可能还未更新
                                else if (!PressureResult)
                                {
                                    inspectionFailureCode = NgFailureCodes.PressureOver;
                                }

                                // PersistedFailureCode = 这里复用分类器「码→等级」分支，不是读库；
                                // PersistedRisk = xml 对该仪器码的显式配置，保证点检与量产件判级同源
                                NgJudgement inspectionJudgement = string.IsNullOrEmpty(inspectionFailureCode)
                                    ? new NgJudgement { Risk = RiskLevel.None, Reason = "点检全部合格" }
                                    : NgFailureClassifier.Classify(new NgJudgementInput
                                    {
                                        PersistedFailureCode = inspectionFailureCode,
                                        PersistedRisk = evidence.TvConfiguredRisk,
                                        TvFailureCode = evidence.TvFailureCode,
                                        TvFailureName = evidence.TvFailureName,
                                        ResMax = DataModel.Processmodel.ResParameter.Max_Res
                                    });
                                ApplyJudgementToOutcome(inspectionJudgement, ref MSG, ref resultstr, "点检CHECK1", isInspection: true);
                            }
                        }

                        #region 保存过程数据到服务器
                        // 这里仍然把 ProductInfoRecords 中汇总的过程数据保存到 MES，
                        // 但不会触发报工，仅用于过程追溯和点检记录留档。
                        string pointSn = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN;
                        string pointWo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE;
                        bool pointUploadOk = false;
                        string pointUploadReason = "点检产品记录为空，未上传MES过程数据";
                        if (pi != null)
                        {
                            if (isAoiInspectionSN)
                            {
                                // CHECK1 只完成点检入口放行，AOI 实测结果由后续 CHECK2 形成。
                                pointUploadOk = SaveAoiInspectionProcessDataToMes(
                                    "CHECK1",
                                    DataModel.Settingmodel.SETTING_DATA.StationCode,
                                    DataModel.Settingmodel.SETTING_DATA.MachineID,
                                    pi,
                                    null,
                                    resultstr);
                                pointUploadReason = pointUploadOk ? "AOI点检过程行已上传" : "AOI点检过程行上传失败";
                            }
                            else
                            {
                                var persistedTvInfo = GetLocalizedTvStatus(pi.TVInfo);
                                pointUploadOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveBusBarData(
                                   DataModel.Settingmodel.SETTING_DATA.StationCode, DataModel.Settingmodel.SETTING_DATA.MachineID, pi.Productinfo.PartNOID, pi.Productinfo.WOCODE, pi.Productinfo.SN,
                                    pi.TakePhoto1, pi.Res, pi.TVMaxVoltage, pi.DCStableMaxVoltage, pi.TVMaxCurrent, pi.TVMeterID, persistedTvInfo, pi.TVResult,
                                    pi.Pressure_Max, pi.Pressure_Average, pi.Pressure_Min, pi.Pressure_Result, pi.AppearanceInspection, resultstr);
                                pointUploadReason = pointUploadOk ? "点检过程行已上传" : "点检过程行上传失败";
                            }
                        }
                        if (pi == null) writeLog($"[点检CHECK1] {pointUploadReason}，SN={pointSn}", true);
                        UploadAuditLogger.Log("点检CHECK1", pointSn, pointWo, "本地落库", inspectionPressureSaved,
                            inspectionPressureSaved ? "点检压力落库成功（判定列按设计不写）" : "点检压力落库失败", resultstr);
                        UploadAuditLogger.Log("点检CHECK1", pointSn, pointWo, "MES过程上传", pointUploadOk,
                            pointUploadReason, resultstr);
                        UploadAuditLogger.Log("点检CHECK1", pointSn, pointWo, "报工", null,
                            "点检按设计不报工", resultstr);
                        #endregion
                        // 点检SN码不进行报工，跳过 report 调用

                        writeLog($"数据校验1->点检SN码->结果:{resultstr}");
                        SendMsgRobot(MSG);
                    }
                    else
                    {
                        // 正常产品流程
                        string check1Wo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE;
                        string check1Part = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID;
                        string check1Sn = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN;
                        bool interceptedAtWithstandEntry = false;
                        bool currentRowAlreadyNg2AtCheck1Entry = false;
                        long check1AttemptId = -1;
                        sqlite.NgJudgementRow check1EntryRow;
                        if (!IsAoiOnlyMode && !IsDualYElectricalTestModeActive()
                            && sqlite.TryLoadNgJudgementRow(check1Wo, check1Part, check1Sn, out check1EntryRow))
                        {
                            check1AttemptId = check1EntryRow.Id;
                            currentRowAlreadyNg2AtCheck1Entry = check1EntryRow.RiskLevel == "NG2";
                            // B 类：耐压入口复测拦截已先写 RETEST_LIMIT/NG2 占位判定，本轮没有实测压力/阻值。
                            interceptedAtWithstandEntry = currentRowAlreadyNg2AtCheck1Entry
                                && string.Equals(check1EntryRow.FailureCode, NgFailureCodes.RetestLimit, StringComparison.OrdinalIgnoreCase);
                            if (interceptedAtWithstandEntry && check1AttemptId > 0)
                            {
                                bool cleared = sqlite.ClearInterceptedAttemptMeasuredValues(check1Wo, check1Part, check1Sn, check1AttemptId);
                                if (!cleared)
                                {
                                    string clearWarning = $"B类入口拦截轮本地阻值/压力清空失败，SN={check1Sn}, WO={check1Wo}, 本轮行ID={check1AttemptId}；MES仍按空值上传，请核对本地残留";
                                    writeLog($"[CHECK1] ⚠ {clearWarning}", true);
                                    UploadAuditLogger.Log("CHECK1", check1Sn, check1Wo, "本地清值", false, clearWarning);
                                }
                            }
                        }

                        #region 读取压力数据
                        // AOI-only模式、B 类入口拦截轮跳过全部电测（TV/RES/压力），压力数据不读取/不落库：
                        // 拦截轮 PLC 压力寄存器是上一件残留值，从源头停写并在上面清成 NULL，保证本地与 MES 都为空。
                        if (!IsAoiOnlyMode && !interceptedAtWithstandEntry)
                        {
                            // 从PLC读取电测过程中的压力监控数据
                            // AddressPressure: 平均压力, +2: 最大压力, +4: 最小压力
                            UInt16 AveragePressure = PLC_ReadUint16(DataModel.Settingmodel.AddressPressure);
                            UInt16 MaxPressure = PLC_ReadUint16(DataModel.Settingmodel.AddressPressure + 2);
                            UInt16 MinPressure = PLC_ReadUint16(DataModel.Settingmodel.AddressPressure + 4);

                            // 压力判定逻辑：最大值不超标 且 最小值达标（确保压接到位且不过压）
                            bool PressureResult = MaxPressure <= DataModel.Processmodel.PressureParamter.Max_Pressure && MinPressure >= DataModel.Processmodel.PressureParamter.Min_Pressure;

                            sqlite.UpdatePressure(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                               AveragePressure, MaxPressure, MinPressure, PressureResult);
                            updatepressure(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN, AveragePressure, MaxPressure, MinPressure, PressureResult);
                            TracePressureThresholdResult("CHECK1",
                                MaxPressure, MinPressure, AveragePressure, PressureResult,
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE);
                        }

                        #endregion


                        // 调用Check1进行第一次综合校验（拍照留底、耐压测试、阻值测试）
                        // AOI-only模式：当耐压工位均不可用时，不伪造耐压记录，CHECK阶段跳过全部电测校验（TV/RES/压力）
                        bool isAoiOnlyMode = IsAoiOnlyMode;
                        List<sqlite.ElectricalTestProcessRow> checkElectricalRows = sqlite.GetStandardElectricalTestProcessRows(
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN);
                        bool includeIrInCheck = ShouldExpectStandardIrUpload(checkElectricalRows);
                        List<string> expectedElectricalModes = GetStandardExpectedElectricalModes(includeIrInCheck);
                        var r = sqlite.Check1(
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            DataModel.Processmodel.ResParameter.Max_Res,
                            aoiOnlyMode: isAoiOnlyMode,
                            expectedElectricalModes: expectedElectricalModes);
                        string MSG = NgRiskLevel.PhotoProtocol;
                        // 初始化resultstr为"拍照留底不良"作为默认值（兜底）
                        // 实际会根据Check1返回值在switch中被覆盖
                        string resultstr = "拍照留底不良";
                        // 根据Check1返回的错误代码，映射为机器人可识别的消息和中文结果描述
                        // Check1返回值：0=全部合格, 1=前检或工单核验失败, 2=耐压不良, 3=阻值或压力不良
                        // 注意：case 4(AOI不良)在Check1中不会出现，仅在Check2中才有
                        // 说明：本 switch 现在只作「兜底文案」，最终等级与文案由下方 ApplyJudgementToOutcome 统一给出
                        switch (r)
                        {
                            case 0:
                                {
                                    MSG = NgRiskLevel.OkProtocol;
                                    resultstr = "合格";
                                    break;
                                }
                            case 1:
                                {
                                    MSG = NgRiskLevel.PhotoProtocol;
                                    resultstr = "拍照留底不良";
                                    break;
                                }
                            case 2:
                                {
                                    MSG = NgRiskLevel.HighProtocol;
                                    resultstr = "耐压测试不合格";
                                    break;
                                }
                            case 3:
                                {
                                    MSG = NgRiskLevel.LowProtocol;
                                    resultstr = "阻值或压力测试不合格";
                                    break;
                                }
                            case 4:
                                {
                                    MSG = NgRiskLevel.AoiProtocol;
                                    resultstr = "AOI测试不合格";
                                    break;
                                }
                        }

                        // 汇总本轮明确不良，分类器无主因时保留原校验码与电测完整性判断。
                        // 注意：ⓐ pressureResultOverride 传 null 的前提是 MainViewModel.cs 里 PLC_ReadUint16 +
                        //    sqlite.UpdatePressure 是同步调用且在 Check1 之前（异步的只有 UI 侧 updatepressure）；
                        //    ⓑ r==4 在 Check1 不会出现，aoiNg 恒为 false。
                        NgJudgement judgement = JudgeCurrentProduct(
                            "CHECK1",
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            pressureResultOverride: null,
                            aoiNg: false,
                            aoiNgPoints: null,
                            isInspection: false);

                        // 通信异常 / 本轮未测：机器人分流，MES 用独立原因报工，与真阻值压力 NG、真耐压 NG 区分。
                        StandardTvReportKind tvReportKind = ClassifyStandardTvReportKind(
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN);
                        StandardTvOutcomeOverride tvOverride = StandardTvOutcomeOverride.None;
                        judgement = NgFailureClassifier.ReconcileCheck(judgement, r, tvReportKind == StandardTvReportKind.Trusted);
                        if (judgement.HasFailure && !(tvReportKind == StandardTvReportKind.CommunicationFailure
                            && judgement.Risk == RiskLevel.Low))
                        {
                            ApplyJudgementToOutcome(judgement, ref MSG, ref resultstr, "CHECK1", isInspection: false);
                        }
                        else
                        {
                            tvOverride = ApplyStandardIncompleteTvReportOutcome(
                                tvReportKind,
                                r,
                                ref MSG,
                                ref resultstr,
                                "CHECK1",
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN);
                        }

                        // CHECK1「已测待落库」兜底（修复二 + 第二轮双测逐项核对）：
                        // 按期望模式集合逐项比对本轮实际电测行；缺任一期望模式且该模式存在本轮「已测待落库」状态时，
                        // 判 NG2|TV_RESULT_LOST|电测结果落库异常，并为每个丢失模式补一行 [TV_RESULT_LOST] 独立记录，
                        // 与另一项正常行并存上传（一轮两行）。首项 NG 工艺跳过第二项时收窄期望集合，不误判。
                        // B 类入口拦截、A 类绕站未测、前检 NG1、点检、双 Y、AOI-only、CHECK2 不受影响。
                        bool tvResultLostHandled = false;
                        string tvResultLostDetail = string.Empty;
                        var lostModes = new List<string>();
                        var lostRowIds = new List<long>();
                        if (!isAoiOnlyMode && !IsDualYElectricalTestModeActive()
                            && !interceptedAtWithstandEntry
                            && judgement != null
                            && !string.Equals(judgement.FailureCode, NgFailureCodes.RetestLimit, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(judgement.FailureCode, NgFailureCodes.PrePhotoNg, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(judgement.FailureCode, NgFailureCodes.CheckFailed, StringComparison.OrdinalIgnoreCase))
                        {
                            long lostLatestId = check1AttemptId > 0 ? check1AttemptId
                                : sqlite.GetLatestStandardAttemptRecordId(check1Wo, check1Part, check1Sn);
                            List<sqlite.TvResultPendingCommitRow> pendingRows;
                            lostModes = FindLostElectricalModes(check1Wo, check1Part, check1Sn,
                                checkElectricalRows, expectedElectricalModes, lostLatestId, out pendingRows);
                            if (lostModes.Count > 0)
                            {
                                string originalOutcome = resultstr;
                                string originalCode = judgement.FailureCode ?? "无";
                                judgement = NgFailureClassifier.Classify(new NgJudgementInput { PersistedFailureCode = NgFailureCodes.TvResultLost });
                                tvOverride = StandardTvOutcomeOverride.None;
                                ApplyJudgementToOutcome(judgement, ref MSG, ref resultstr, "CHECK1", isInspection: false);
                                tvResultLostHandled = true;
                                long roundStartRowId = pendingRows.Where(p => p.AttemptRowId > 0)
                                    .Select(p => p.AttemptRowId).DefaultIfEmpty(lostLatestId).Min();
                                tvResultLostDetail = $"丢失模式={string.Join(",", lostModes.ToArray())}, 本轮行ID={roundStartRowId}, 登记时间={string.Join("/", pendingRows.Select(p => p.RegisteredAt ?? "未知").ToArray())}";
                                writeLog($"[CHECK1] 电测结果落库异常改判NG2，SN={check1Sn}, WO={check1Wo}, "
                                    + $"原判定={originalOutcome}({originalCode}), 改判={resultstr}, {tvResultLostDetail}", true);
                                // 补写独立行与标记在 persistOk 之后执行，避免判定落库失败时留下不一致标记。
                            }
                        }

                        // CHECK1 绕站兜底拦截（只拦不计数）：
                        // 历史 NG2 锁定复用 CheckAndCountEntry 同一条 RiskLookupSql（LOCAL.HasRiskLevelNg2）；
                        // 次数已满复用同一张 RetestEntryCounter 的只读查询（LOCAL.TryGetRetestEntryCount），
                        // 均不调用 RecordRetestEntry、不增加复测次数。点检、双Y、AOI-only、CHECK2 不进入此分支。
                        // 仅当本轮没有形成电测行（绕开耐压或入口拦截占位）时生效；B 类已为 RETEST_LIMIT 不重复改判。
                        if (!isAoiOnlyMode && !IsDualYElectricalTestModeActive()
                            && judgement != null
                            && !tvResultLostHandled
                            && !currentRowAlreadyNg2AtCheck1Entry
                            && !string.Equals(judgement.FailureCode, NgFailureCodes.RetestLimit, StringComparison.OrdinalIgnoreCase))
                        {
                            long bypassAttemptId = check1AttemptId > 0 ? check1AttemptId
                                : sqlite.GetLatestStandardAttemptRecordId(check1Wo, check1Part, check1Sn);
                            long bypassWithstandId = checkElectricalRows
                                .Where(row => !string.Equals(row.TestMode, "IR", StringComparison.OrdinalIgnoreCase))
                                .Select(row => row.Id)
                                .DefaultIfEmpty(-1)
                                .Max();
                            bool noElectricalTestThisRound = bypassAttemptId > 0 && bypassWithstandId < bypassAttemptId;
                            if (noElectricalTestThisRound)
                            {
                                bool historicalNg2 = false;
                                try
                                {
                                    historicalNg2 = sqlite.HasRiskLevelNg2(check1Wo, check1Part, check1Sn);
                                }
                                catch (Exception ex)
                                {
                                    writeLog($"[CHECK1] 历史NG2锁定查询异常，保持原判定，SN={check1Sn}, 异常={ex.Message}", true);
                                }
                                int electricalCount;
                                bool countKnown = sqlite.TryGetRetestEntryCount(check1Wo, check1Part, check1Sn, ElectricalRetestScope, out electricalCount);
                                int entryLimit = GetRetestEntryLimit();
                                bool entryLimitReached = countKnown && entryLimit > 0 && electricalCount >= entryLimit;
                                if (historicalNg2 || entryLimitReached)
                                {
                                    string originalOutcome = resultstr;
                                    string originalCode = judgement.FailureCode ?? "无";
                                    judgement = NgFailureClassifier.Classify(new NgJudgementInput { PersistedFailureCode = NgFailureCodes.RetestLimit });
                                    tvOverride = StandardTvOutcomeOverride.None;
                                    ApplyJudgementToOutcome(judgement, ref MSG, ref resultstr, "CHECK1", isInspection: false);
                                    writeLog($"[CHECK1] 绕站兜底拦截改判，SN={check1Sn}, WO={check1Wo}, "
                                        + $"原判定={originalOutcome}({originalCode}), 改判={resultstr}, "
                                        + $"原因={(historicalNg2 ? "历史NG2锁定" : "电测次数已满")}，只拦不计数", true);
                                }
                            }
                        }

                        // CHECK1=0 表示前置电测、阻值、压力和拍照留底均已满足 AOI 放行条件。
                        // 在发送机器人 OK 前累计一次 AOI 入口；后续 A1/A2/A3 指令属于同一轮 AOI，不再重复计数。
                        // 新体系判出不良的产品不消耗 AOI 次数（原逻辑靠 r==0 隐式保证，这里显式加一道）。
                        bool reachedAoiEntry = r == 0 && !judgement.HasFailure && tvReportKind == StandardTvReportKind.Trusted;
                        if (reachedAoiEntry)
                        {
                            var product = DataModel.Processmodel.TakePhotoTestMode2.Productinfo;
                            var entry = RecordRetestEntry(AoiRetestScope, "AOI", product.SN, product.WOCODE, product.PartNOID);
                            if (entry != sqlite.EntryDecision.Allowed)
                            {
                                judgement = NgStationRouting.ResolveAoiEntry(entry);
                                ApplyJudgementToOutcome(judgement, ref MSG, ref resultstr, "CHECK1", false);
                            }
                        }

                        // 先登记本轮隔离依据，避免 MES 等待或机器人取走产品后重扫早于本地记录。
                        bool persistOk = PersistCheckOutcome(
                            judgement,
                            tvOverride,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            "CHECK1");
                        string check1AoiPoints = judgement == null ? null : judgement.AoiNgPoints;
                        UploadAuditLogger.Log("CHECK1", check1Sn, check1Wo, "本地落库", persistOk,
                            persistOk ? "判定列已写入" : "判定列写入失败，详见数据库异常日志", resultstr, check1AoiPoints);

                        // 判定落库成功后，为每个确认丢失的期望模式补一行 [TV_RESULT_LOST] 独立记录，保留另一项正常行不覆盖。
                        if (tvResultLostHandled && persistOk)
                        {
                            long roundStartRowId = check1AttemptId > 0 ? check1AttemptId
                                : sqlite.GetLatestStandardAttemptRecordId(check1Wo, check1Part, check1Sn);
                            foreach (string lostMode in lostModes)
                            {
                                long lostRowId = sqlite.InsertLostElectricalResultRow(check1Wo, check1Part, check1Sn,
                                    lostMode, TvResultLostTvInfoMarker,
                                    DataModel.Settingmodel.SETTING_DATA.StationCode,
                                    DataModel.Settingmodel.SETTING_DATA.MachineID,
                                    roundStartRowId, lostModes.Count);
                                if (lostRowId > 0) lostRowIds.Add(lostRowId);
                                else writeLog($"[CHECK1] ⚠ 落库异常补写独立行失败，SN={check1Sn}, WO={check1Wo}, 模式={lostMode}", true);
                            }
                        }
                        else if (tvResultLostHandled && !persistOk)
                        {
                            writeLog($"[CHECK1] ⚠ 判定落库失败，不补写落库异常行与标记，保留待落库状态供重试，SN={check1Sn}, WO={check1Wo}", true);
                        }

                        // 销账不提前：待落库状态在 MES 上传成功后才按 SN+WOCODE 清除全部模式，
                        // 保留 MES 失败重试所需的 [TV_RESULT_LOST] 标记与状态依据。
                        #region 过程上传与报工
                        bool mesOk = false;
                        try
                        {
                            if (NgStationRouting.ShouldUploadProcess(MSG, reachedAoiEntry && !isAoiOnlyMode))
                            {
                                string mesFailReason;
                                try
                                {
                                    string notTestedMarker = null;
                                    // 标记按已落库判定码选，杜绝内存临时变量在重复 CHECK1 / MES 重试时漂移成 [NOTESTED]；
                                    // persistOk=false 时不写标记、不进未测上传分支，保留重试机会。
                                    if (persistOk && !isAoiOnlyMode && !IsDualYElectricalTestModeActive())
                                    {
                                        sqlite.NgJudgementRow persistedRow;
                                        string persistedCode = sqlite.TryLoadNgJudgementRow(check1Wo, check1Part, check1Sn, out persistedRow)
                                            ? persistedRow.FailureCode : null;
                                        if (string.Equals(persistedCode, NgFailureCodes.TvResultLost, StringComparison.OrdinalIgnoreCase))
                                        {
                                            notTestedMarker = TvResultLostTvInfoMarker;
                                        }
                                        else
                                        {
                                            long notTestedAttemptId = check1AttemptId > 0 ? check1AttemptId
                                                : sqlite.GetLatestStandardAttemptRecordId(check1Wo, check1Part, check1Sn);
                                            long notTestedWithstandId = checkElectricalRows
                                                .Where(row => !string.Equals(row.TestMode, "IR", StringComparison.OrdinalIgnoreCase))
                                                .Select(row => row.Id)
                                                .DefaultIfEmpty(-1)
                                                .Max();
                                            if (notTestedAttemptId > 0 && notTestedWithstandId < notTestedAttemptId)
                                            {
                                                notTestedMarker = interceptedAtWithstandEntry
                                                    ? RetestLimitNotTestedTvInfoMarker
                                                    : NotTestedTvInfoMarker;
                                            }
                                        }
                                    }
                                    mesOk = SaveStandardElectricalProcessDataToMes(
                                        "CHECK1",
                                        DataModel.Settingmodel.SETTING_DATA.StationCode,
                                        DataModel.Settingmodel.SETTING_DATA.MachineID,
                                        DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                                        check1Wo,
                                        check1Sn,
                                        resultstr,
                                        uploadAllModes: true,
                                        failReason: out mesFailReason,
                                        notTestedTvInfoMarker: notTestedMarker,
                                        lostModes: lostModes,
                                        lostRowIds: lostRowIds);
                                }
                                catch (Exception ex)
                                {
                                    // 只补专用日志，随后按原方式抛出：finally 报工与外层异常处置均保持原样。
                                    UploadAuditLogger.Log("CHECK1", check1Sn, check1Wo, "MES过程上传", false,
                                        "上传异常：" + ex.Message, resultstr, check1AoiPoints);
                                    throw;
                                }
                                UploadAuditLogger.Log("CHECK1", check1Sn, check1Wo, "MES过程上传", mesOk,
                                    mesOk ? "本轮过程行已上传" : mesFailReason, resultstr, check1AoiPoints);
                            }
                        }
                        finally
                        {
                            // 销账条件：判定落库成功 + MES 上传成功，按 SN+WOCODE 清全部模式待落库状态防残留；
                            // MES 失败或落库失败时保留状态，供同轮重试继续判 NG2 并补传。
                            if (tvResultLostHandled && persistOk && mesOk
                                && !sqlite.ClearTvResultPendingCommit(check1Wo, check1Part, check1Sn))
                            {
                                writeLog($"[CHECK1] ⚠ 已测待落库状态清除失败，SN={check1Sn}, WO={check1Wo}, {tvResultLostDetail}", true);
                            }
                            report(ss[1], ss[0], resultstr, "CHECK1", check1AoiPoints);
                        }
                        #endregion

                        writeLog($"数据校验1->结果:{resultstr}");
                        SendMsgRobot(MSG);
                    }

                }
                else if (cmd == "CHECK2")
                {
                    // SendMsgRobot("OK");

                    // CHECK2 继续保留点检专用分支，用实测结果完成最终机器人分流。
                    string currentSN = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN;
                    int inspectionMatchCount = GetInspectionSnMatchCount(currentSN);
                    if (inspectionMatchCount > 1)
                    {
                        writeLog($"[CHECK2] 点检SN配置重复，SN={currentSN}, 命中配置数={inspectionMatchCount}，已返回{NgRiskLevel.HighProtocol}进入NG分流（FailureCode={NgFailureCodes.ConfigError}，不落 RISK_LEVEL 以免锁定点检SN）。", true);
                        SendMsgRobot(NgRiskLevel.HighProtocol);
                        return;
                    }

                    bool isInspectionSN = IsInspectionSn(currentSN);

                    // 判断是否是 AOI 点检 SN（在 CHECK2 中只需检查 AOI 结果，不检查耐压、阻值）
                    bool isAoiInspectionSN = IsAoiInspectionSn(currentSN);
                    bool isIrInspectionSN = IsIrInspectionSn(currentSN);

                    if (isIrInspectionSN)
                    {
                        HandleIrInspectionCheck(
                            "CHECK2",
                            DataModel.Settingmodel.SETTING_DATA.StationCode2,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo);
                        return;
                    }

                    if (isInspectionSN)
                    {
                        // 从 ProductInfoRecords 取数并做综合判断的整体思路：
                        // 1. 先用 SN 在集合中找到对应的 ProductInfoRecord；
                         // 2. 使用记录中的拍照、耐压、阻值、压力等字段进行一次「内存级」综合判定；
                        // 3. 不再调用 sqlite.Check2，避免重复访问数据库；
                        // 4. 仅将最终判定结果连同过程数据一起 SaveBusBarData 到 MES，不做报工。
                         // 点检SN码：耐压点检按电测与压力结果判断，AOI结果仅保留过程追溯；AOI点检使用独立判定口径。
                        string MSG = NgRiskLevel.PhotoProtocol;
                        string resultstr = "拍照留底不良";

                        // 从 ProductInfoRecords 中获取实际测试数据（拍照留底、耐压、阻值、压力和 AOI 追溯结果）
                        ProductInfoRecord pi = null;
                        foreach (var p in DataModel.Recordmodel.ProductInfoRecords)
                        {
                            if (DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN == p.Productinfo.SN)
                            {
                                pi = p;
                                break;
                            }
                        }

                    bool isAoiNGInspection = isAoiInspectionSN
                        && IsConfiguredInspectionSn(
                            currentSN, DataModel.Settingmodel.SETTING_DATA.InspectionAOINGSN);

                        if (pi != null)
                        {
                            // 区分 AOI 点检和耐压点检的判断逻辑
                            if (isAoiInspectionSN)
                            {
                                // AOI 点检 SN：只判断 AOI 结果，跳过拍照、耐压、阻值检查
                                // AOI NG点检：全部判定工具须为 NG 或 NG2，才向 PLC 写通过信号
                                // 注意：WriteAOI_NG_InspectionSignal(1/0) 是 M 寄存器点检结果信号，一行都不能动
                                if (isAoiNGInspection)
                                {
                                    bool allToolsNG = CheckAllAOIToolsNG();
                                    string aoiPoints = BuildAoiNgPointList();

                                    if (allToolsNG)
                                    {
                                        MSG = NgRiskLevel.AoiProtocol;
                                        resultstr = NgRiskLevel.AoiProtocol + "|" + NgFailureCodes.AoiNg + "|" + aoiPoints + "|点检通过(所有工具均为NG/NG2)";
                                        WriteAOI_NG_InspectionSignal(1);
                                    }
                                    else
                                    {
                                        MSG = NgRiskLevel.AoiProtocol;
                                        resultstr = NgRiskLevel.AoiProtocol + "|" + NgFailureCodes.AoiNg + "|" + aoiPoints + "|点检不通过(存在OK或未完成工具)";
                                        WriteAOI_NG_InspectionSignal(0);
                                    }
                                }
                                else
                                {
                                    // AOI OK 点检按整轮工具状态判定
                                    bool allToolsOK = CheckAllAOIToolsOK();
                                    pi.AppearanceInspection = allToolsOK;

                                    if (!allToolsOK)
                                    {
                                        MSG = NgRiskLevel.AoiProtocol;
                                        resultstr = NgRiskLevel.AoiProtocol + "|" + NgFailureCodes.AoiNg + "|" + BuildAoiNgPointList();
                                    }
                                    else
                                    {
                                        MSG = NgRiskLevel.OkProtocol;
                                        resultstr = "合格";
                                    }
                                }
                            }
                            else
                            {
                                 // 耐压点检 SN：判断拍照、耐压、阻值和压力；AOI 结果保留在记录中供追溯。
                                // if 链结构保留（便于 review），只产出 FailureCode，等级由分类器统一给
                                string inspectionFailureCode = null;
                                // 点检不读库，但"仪器码 → 等级"同样必须听 xml 的显式配置
                                var evidence = new NgJudgementInput { TvInfo = pi.TVInfo };
                                if (!pi.TakePhoto1)
                                    inspectionFailureCode = NgFailureCodes.PrePhotoNg;
                                else if (pi.Res > DataModel.Processmodel.ResParameter.Max_Res)
                                {
                                    sqlite.WriteErrorLog("[追踪]点检阻值阈值判定",
                                        $"RES={pi.Res} > Max_Res={DataModel.Processmodel.ResParameter.Max_Res}",
                                        pi.Productinfo?.SN ?? "", pi.Productinfo?.WOCODE ?? "");
                                    inspectionFailureCode = NgFailureCodes.ResOver;
                                }
                                else if (pi.TVMaxVoltage == 0 || pi.TVMaxVoltage == -1 || !pi.TVResult)
                                {
                                    // 细分：通信异常 → COMM_FAIL(NG2)；仪器结束态 → 由 耐压状态映射.xml 决定等级
                                    TvStatusTranslator.ApplyTerminalEvidence(ref evidence, pi.TerminalStatus);
                                    inspectionFailureCode = evidence.TvFailureCode ?? NgFailureCodes.CommFail;
                                    if (evidence.TvFailureCode == null) evidence.TvConfiguredRisk = null;
                                }
                                // 判断压力结果（CHECK2 用已异步写入内存的 pi.Pressure_Result）
                                else if (!pi.Pressure_Result)
                                {
                                    inspectionFailureCode = NgFailureCodes.PressureOver;
                                }

                                // PersistedFailureCode = 这里复用分类器「码→等级」分支，不是读库；
                                // PersistedRisk = xml 对该仪器码的显式配置，保证点检与量产件判级同源
                                NgJudgement inspectionJudgement = string.IsNullOrEmpty(inspectionFailureCode)
                                    ? new NgJudgement { Risk = RiskLevel.None, Reason = "点检全部合格" }
                                    : NgFailureClassifier.Classify(new NgJudgementInput
                                    {
                                        PersistedFailureCode = inspectionFailureCode,
                                        PersistedRisk = evidence.TvConfiguredRisk,
                                        TvFailureCode = evidence.TvFailureCode,
                                        TvFailureName = evidence.TvFailureName,
                                        ResMax = DataModel.Processmodel.ResParameter.Max_Res
                                    });
                                ApplyJudgementToOutcome(inspectionJudgement, ref MSG, ref resultstr, "点检CHECK2", isInspection: true);
                            }
                        }

                        #region 保存过程数据到服务器
                        // 点检场景下，同样把综合判定后的一条完整过程数据写入 MES，
                        // 便于区分「正式生产」与「点检」记录，且不触发报工。
                        string point2Sn = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN;
                        string point2Wo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE;
                        string point2AoiPoints = isAoiInspectionSN ? BuildAoiNgPointList() : null;
                        bool point2UploadOk = false;
                        string point2UploadReason = "点检产品记录为空，未上传MES过程数据";
                        if (pi != null)
                        {
                            if (isAoiInspectionSN)
                            {
                                bool aoiResult = isAoiNGInspection ? AreAllAoiJudgingToolsCompleteAndOk() : pi.AppearanceInspection;
                                point2UploadOk = SaveAoiInspectionProcessDataToMes(
                                    "CHECK2",
                                    DataModel.Settingmodel.SETTING_DATA.StationCode2,
                                    DataModel.Settingmodel.SETTING_DATA.MachineID,
                                    pi,
                                    aoiResult,
                                    resultstr);
                                point2UploadReason = point2UploadOk ? "AOI点检过程行已上传" : "AOI点检过程行上传失败";
                            }
                            else
                            {
                                var persistedTvInfo = GetLocalizedTvStatus(pi.TVInfo);
                                point2UploadOk = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.SaveBusBarData(
                                DataModel.Settingmodel.SETTING_DATA.StationCode2, DataModel.Settingmodel.SETTING_DATA.MachineID, pi.Productinfo.PartNOID, pi.Productinfo.WOCODE, pi.Productinfo.SN,
                                pi.TakePhoto1, pi.Res, pi.TVMaxVoltage, pi.DCStableMaxVoltage, pi.TVMaxCurrent, pi.TVMeterID, persistedTvInfo, pi.TVResult,
                                pi.Pressure_Max, pi.Pressure_Average, pi.Pressure_Min, pi.Pressure_Result, pi.AppearanceInspection, resultstr);
                                point2UploadReason = point2UploadOk ? "点检过程行已上传" : "点检过程行上传失败";
                            }
                        }
                        if (pi == null) writeLog($"[点检CHECK2] {point2UploadReason}，SN={point2Sn}", true);
                        UploadAuditLogger.Log("点检CHECK2", point2Sn, point2Wo, "本地落库", null,
                            "CHECK2点检无本地落库动作（判定列按设计不写）", resultstr, point2AoiPoints);
                        UploadAuditLogger.Log("点检CHECK2", point2Sn, point2Wo, "MES过程上传", point2UploadOk,
                            point2UploadReason, resultstr, point2AoiPoints);
                        UploadAuditLogger.Log("点检CHECK2", point2Sn, point2Wo, "报工", null,
                            "点检按设计不报工", resultstr, point2AoiPoints);
                        #endregion
                        // 点检SN码不进行报工，跳过 report2 调用

                        writeLog($"数据校验2->点检SN码->结果:{resultstr}");
                        SendMsgRobot(MSG);
                    }
                    else
                    {
                        // 正常产品流程
                        // AOI-only模式：当耐压工位均不可用时，不伪造耐压记录，CHECK阶段跳过全部电测校验（TV/RES/压力）
                        bool isAoiOnlyMode = IsAoiOnlyMode;
                        var r = sqlite.Check2(
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            DataModel.Processmodel.ResParameter.Max_Res,
                            aoiOnlyMode: isAoiOnlyMode);
                        string MSG = NgRiskLevel.PhotoProtocol;
                        string resultstr = "拍照留底不良";
                        switch (r)
                        {
                            case 0:
                                {
                                    MSG = NgRiskLevel.OkProtocol;
                                    resultstr = "合格";
                                    break;
                                }
                            case 1:
                                {
                                    MSG = NgRiskLevel.PhotoProtocol;
                                    resultstr = "拍照留底不良";
                                    break;
                                }
                            case 2:
                                {
                                    MSG = NgRiskLevel.HighProtocol;
                                    resultstr = "耐压测试不合格";
                                    break;
                                }
                            case 3:
                                {
                                    MSG = NgRiskLevel.LowProtocol;
                                    resultstr = "阻值或压力测试不合格";
                                    break;
                                }
                            case 4:
                                {
                                    MSG = NgRiskLevel.AoiProtocol;
                                    resultstr = "AOI测试不合格";
                                    break;
                                }
                        }

                        // 汇总本轮明确不良，分类器无主因时保留原校验码与电测完整性判断。
                        // aoiNg 判据：优先用 pi.AppearanceInspection（走"整轮拍齐且全 OK"闸门后的结论，最可信），
                        // 避免直接读 ToolStatus（第 2 层禁区）；r==4 时 Check2 已明确给出 AOI 分支（含字段为空/为 false）。
                        string check2AoiPoints = null;
                        bool aoiNg = false;
                        ProductInfoRecord check2Pi;
                        if (TryFindProductInfoRecord(DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN, out check2Pi)
                            && check2Pi != null && !check2Pi.AppearanceInspection)
                        {
                            aoiNg = true;
                        }
                        if (r == 4) aoiNg = true;
                        if (aoiNg) check2AoiPoints = BuildAoiNgPointList();

                        NgJudgement judgement2 = JudgeCurrentProduct(
                            "CHECK2",
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            pressureResultOverride: null,
                            aoiNg: aoiNg,
                            aoiNgPoints: check2AoiPoints,
                            isInspection: false);

                        StandardTvReportKind tvReportKind = ClassifyStandardTvReportKind(
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN);
                        StandardTvOutcomeOverride tvOverride = StandardTvOutcomeOverride.None;
                        judgement2 = NgFailureClassifier.ReconcileCheck(judgement2, r, tvReportKind == StandardTvReportKind.Trusted);
                        if (judgement2.HasFailure && !(tvReportKind == StandardTvReportKind.CommunicationFailure
                            && judgement2.Risk == RiskLevel.Low))
                        {
                            ApplyJudgementToOutcome(judgement2, ref MSG, ref resultstr, "CHECK2", isInspection: false);
                        }
                        else
                        {
                            tvOverride = ApplyStandardIncompleteTvReportOutcome(
                                tvReportKind,
                                r,
                                ref MSG,
                                ref resultstr,
                                "CHECK2",
                                DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN);
                        }

                        // 先登记本轮隔离依据，避免 MES 等待或机器人取走产品后重扫早于本地记录。
                        bool persistOk2 = PersistCheckOutcome(
                            judgement2,
                            tvOverride,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                            DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN,
                            "CHECK2");
                        string check2Sn = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.SN;
                        string check2Wo = DataModel.Processmodel.TakePhotoTestMode2.Productinfo.WOCODE;
                        UploadAuditLogger.Log("CHECK2", check2Sn, check2Wo, "本地落库", persistOk2,
                            persistOk2 ? "判定列已写入" : "判定列写入失败，详见数据库异常日志", resultstr, check2AoiPoints);

                        writeLog($"数据校验2->结果:{resultstr}");
                        #region 过程上传与报工
                        try
                        {
                            SendMsgRobot(MSG);
                            if (NgStationRouting.ShouldUploadProcess(MSG, false))
                            {
                                string mesFailReason;
                                bool mesOk;
                                try
                                {
                                    mesOk = SaveStandardElectricalProcessDataToMes(
                                        "CHECK2",
                                        DataModel.Settingmodel.SETTING_DATA.StationCode2,
                                        DataModel.Settingmodel.SETTING_DATA.MachineID,
                                        DataModel.Processmodel.TakePhotoTestMode2.Productinfo.PartNOID,
                                        check2Wo,
                                        check2Sn,
                                        resultstr,
                                        uploadAllModes: false,
                                        failReason: out mesFailReason);
                                }
                                catch (Exception ex)
                                {
                                    // 只补专用日志，随后按原方式抛出：finally 报工与外层异常处置均保持原样。
                                    UploadAuditLogger.Log("CHECK2", check2Sn, check2Wo, "MES过程上传", false,
                                        "上传异常：" + ex.Message, resultstr, check2AoiPoints);
                                    throw;
                                }
                                UploadAuditLogger.Log("CHECK2", check2Sn, check2Wo, "MES过程上传", mesOk,
                                    mesOk ? "本轮AOI过程行已上传" : mesFailReason, resultstr, check2AoiPoints);
                            }
                        }
                        finally
                        {
                            report2(check2Wo, check2Sn, resultstr, "CHECK2", check2AoiPoints);
                        }
                        #endregion


                    }

                }
                else
                {
                    writeLog($"[机器人交互] 未知指令 cmd={cmd}，详情查看日志\\机器人通信中的日志。", true);
                }


            }
            catch (Exception ex)
            {
                if (IsRobotDisconnectException(ex))
                {
                    DataModel.Settingmodel.RobotConnect.IsConnected = false;
                    ShowRobotDisconnectNotice("机器人消息处理方法异常RobotTcpServer_MessageReceived");
                }

                writeLog($"[机器人交互] ❌ 指令处理异常 cmd={cmd}: {ex.Message}", true);
                sqlite.WriteErrorLog("[机器人交互异常]指令处理失败", $"cmd={cmd}, 异常: {ex.Message}, 堆栈: {ex.StackTrace}");
            }
        }





        private bool report(string wocode, string sn, string result, string stage = null, string aoiPoints = null)
        {
            try
            {
                string failMessage;
                var r = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.Save_EquipmentRecord_mes(
                        DataModel.Settingmodel.SETTING_DATA.StationCode,
                        wocode,
                        sn,
                        DataModel.Settingmodel.SETTING_DATA.ProcedureName,
                        DataModel.Settingmodel.SETTING_DATA.MachineID,
                        result == "OK" ? "合格" : result,
                        DataModel.Settingmodel.SETTING_DATA.StandardCode,
                        out failMessage);

                UploadAuditLogger.Log(stage ?? "CHECK1", sn, wocode, "报工", r,
                    r ? "报工成功" : failMessage, result, aoiPoints);
                if (r)
                {
                    writeLog($"{sn}:{result};报工:True");
                }
                else
                {
                    writeLog($"{sn}:{result};报工:False;{failMessage}");
                    HandleReportWorkFailure(sn, failMessage);
                }
                return r;
            }
            catch (Exception ex)
            {
                UploadAuditLogger.Log(stage ?? "CHECK1", sn, wocode, "报工", false,
                    "报工异常：" + ex.Message, result, aoiPoints);
                writeLog($"{sn}:{result};报工:False(程序异常)");
                writeError($"报工程序异常: SN={sn}, 工单={wocode}, 异常={ex.Message}");
                HandleReportWorkFailure(sn, ex.Message);
                return false;
            }
        }
        private bool report2(string wocode, string sn, string result, string stage = null, string aoiPoints = null)
        {
            try
            {
                string failMessage;
                var r = MES_ORACLE_DATABASE.MES_ORACLE_DATABASE.Save_EquipmentRecord_mes(
                        DataModel.Settingmodel.SETTING_DATA.StationCode2,
                        wocode,
                        sn,
                        DataModel.Settingmodel.SETTING_DATA.ProcedureName2,
                        DataModel.Settingmodel.SETTING_DATA.MachineID,
                        result == "OK" ? "合格" : result,
                        DataModel.Settingmodel.SETTING_DATA.StandardCode2,
                        out failMessage);

                UploadAuditLogger.Log(stage ?? "CHECK2", sn, wocode, "报工", r,
                    r ? "报工成功" : failMessage, result, aoiPoints);
                if (r)
                {
                    writeLog($"{sn}:{result};报工2:True");
                }
                else
                {
                    writeLog($"{sn}:{result};报工2:False;{failMessage}");
                    HandleReportWorkFailure(sn, failMessage);
                }
                return r;
            }
            catch (Exception ex)
            {
                UploadAuditLogger.Log(stage ?? "CHECK2", sn, wocode, "报工", false,
                    "报工异常：" + ex.Message, result, aoiPoints);
                writeLog($"{sn}:{result};报工2:False(程序异常)");
                writeError($"报工2程序异常: SN={sn}, 工单={wocode}, 异常={ex.Message}");
                HandleReportWorkFailure(sn, ex.Message);
                return false;
            }
        }




        #endregion

    }
}
