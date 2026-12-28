using System;
using System.Collections.Generic;
using System.Linq;
using BusbarCompressionSystem.Model.Record;
using BusbarCompressionSystem.Utils;
using SQLITEDATABASE;

namespace BusbarCompressionSystem.ViewModel
{
    /// <summary>
    /// 汇总 CHECK 所需的质量证据并保存分流结论。标准工单优先使用最新非 IR 行的采信原码，
    /// 历史记录兼容 TVInfo。机器人交互层还会处理原整数返回码、未测试分支和报工门禁。
    /// </summary>
    public partial class MainViewModel
    {
        /// <summary>
        /// 判定出口统一分类。
        /// 数据源优先级：本地 SQLite 最新非 IR 行（权威源，客户决策 5）→ 点检时用内存 ProductInfoRecord。
        /// </summary>
        /// <param name="stageTag">CHECK1 / CHECK2 / 点检CHECK1 / 点检CHECK2，仅用于日志。</param>
        /// <param name="wocode">工单号，用于定位工单库。</param>
        /// <param name="partnoid">料号。</param>
        /// <param name="sn">产品序列号。</param>
        /// <param name="pressureResultOverride">点检路径传入本地 pressure 变量（避免 updatepressure 异步时序）；正常路径传 null 由库提供。</param>
        /// <param name="aoiNg">AOI 是否判定不良。</param>
        /// <param name="aoiNgPoints">AOI 不良点位串。</param>
        /// <param name="isInspection">true = 点检 SN：不读落库 FAILURE_CODE、不落库、不锁定。</param>
        /// <returns>判定结果，绝不为 null。</returns>
        private NgJudgement JudgeCurrentProduct(
            string stageTag, string wocode, string partnoid, string sn,
            bool? pressureResultOverride, bool aoiNg, string aoiNgPoints, bool isInspection)
        {
            var input = new NgJudgementInput
            {
                ResMax = DataModel.Processmodel.ResParameter.Max_Res,
                AoiNg = aoiNg,
                AoiNgPoints = aoiNgPoints
            };

            string terminalStatus = null;
            sqlite.NgJudgementRow row = null;
            string queryFailureReason = null;
            sqlite.DbQueryState queryState = sqlite.DbQueryState.Found;
            if (!isInspection)
            {
                if (!sqlite.TryLoadNgJudgementRowEx(wocode, partnoid, sn, out row, out queryState, out queryFailureReason))
                {
                    string causeText = queryState == sqlite.DbQueryState.QueryFailed
                        ? $"数据库查询失败（{queryFailureReason}，非记录不存在）"
                        : "真没记录（未扫码/绕站，未重试）";
                    writeLog($"[{stageTag}] 工单={wocode}，SN={sn}，{causeText}，保持现有NG1判定与上传报工口径，详见数据库日志", true);
                    return NgFailureClassifier.Classify(new NgJudgementInput { PersistedFailureCode = NgFailureCodes.CheckFailed });
                }
            }

            if (row != null)
            {
                input.PersistedFailureCode = row.FailureCode;
                // 落库的 RISK_LEVEL 是这一行的权威结论：带着它，避免"固定码表不认识 ⇒ 高风险"把
                // xml 配成 NG3 的码（如 TV_AMP_ERROR）在同一只产品的 CHECK2 上翻成 NG2。
                RiskLevel persistedRisk;
                if (NgRiskLevel.TryParseProtocol(row.RiskLevel, out persistedRisk))
                    input.PersistedRisk = persistedRisk;
                input.TakePhoto1 = row.TakePhoto1;
                input.Res = row.Res;
                input.TvMaxVoltage = row.TvMaxVoltage;
                input.TvResult = row.TvResult;
                input.TvInfo = row.TvInfo;
                terminalStatus = row.TerminalStatus;
                input.PressureResult = row.PressureResult;
            }
            else
            {
                // 点检仅使用内存中的标准件记录。
                ProductInfoRecord pi;
                if (TryFindProductInfoRecord(sn, out pi) && pi != null)
                {
                    input.TakePhoto1 = pi.TakePhoto1;
                    input.Res = pi.Res;
                    input.TvMaxVoltage = pi.TVMaxVoltage;
                    input.TvResult = pi.TVResult;
                    input.TvInfo = pi.TVInfo;
                    terminalStatus = pi.TerminalStatus;
                    input.PressureResult = pi.Pressure_Result;
                }
            }

            if (pressureResultOverride.HasValue) input.PressureResult = pressureResultOverride;

            TvStatusTranslator.ApplyTerminalEvidence(ref input, terminalStatus);
            NgJudgement judgement = NgFailureClassifier.Classify(input);
            // TAKEPHOTO1 为空（拍照结果未知）与明确为 0（拍照不良）在日志上分开，
            // 但判定输入与既有口径保持一致，仍按 PRE_PHOTO_NG/NG1 分流。
            string detail = input.TvCommunicationFailure ? "仪器未形成可信结束态"
                : row != null && !row.TakePhoto1State.HasValue ? "TAKEPHOTO1为空，拍照结果未知（非拍照不良），保持现有NG1口径"
                : row != null && row.TakePhoto1State.HasValue && !row.TakePhoto1State.Value ? "明确前检拍照不良（TAKEPHOTO1=0）"
                : !input.TakePhoto1 ? "未取得前检合格记录"
                : input.Res < 0 ? "阻值缺失、解析失败或无效"
                : input.TvMaxVoltage <= 0 ? "无有效峰值电压"
                : !input.TvResult ? "仪器判定失败"
                : !input.PressureResult.HasValue ? "压力结果缺失或无法解析"
                : "参见实测值";
            writeLog($"[{stageTag}] 分项判定，工单={wocode}，SN={sn}, 结果={judgement}, 采信原码={terminalStatus ?? "无"}, TVInfo={input.TvInfo}, " +
                     $"RES={input.Res}/{input.ResMax}, TV={input.TvMaxVoltage}/{input.TvResult}, " +
                     $"压力={DescribeTriState(input.PressureResult)}, AOI不良标记={aoiNg}，备注={detail}", false);
            return judgement;
        }

        /// <summary>
        /// 把判定结果写到机器人回包与 MES 文案上。
        /// 注意：判定以内存结果为准，报工/落库失败不改判。
        /// AOI 不良点位全量进入 MES 文案第三段；主因非 AOI 时以 ;AOI= 追加，不再丢弃点位。
        /// </summary>
        /// <param name="judgement">判定结果。</param>
        /// <param name="msg">机器人回包，被改写为 OK / NG1 / NG2 / NG3 / NG4。</param>
        /// <param name="resultstr">MES 报工与界面校验结果文案。</param>
        /// <param name="stageTag">CHECK1 / CHECK2 / 点检，仅用于日志。</param>
        /// <param name="isInspection">是否点检路径。</param>
        private void ApplyJudgementToOutcome(NgJudgement judgement, ref string msg, ref string resultstr,
            string stageTag, bool isInspection)
        {
            if (judgement == null) return;
            if (!judgement.HasFailure)
            {
                msg = NgRiskLevel.OkProtocol;
                resultstr = "合格";
                return;
            }

            msg = judgement.ProtocolString;
            resultstr = judgement.MesErrorDesc;   // 例：NG2|TV_BREAKDOWN|击穿

            // AOI 不良：MES 第三段上报全部点位（按工具 Index 升序、按点位名去重后的逗号列表）。
            // 主因为 AOI_NG 时沿用“等级|AOI_NG|点位列表”格式；
            // 混合主因（耐压/阻值/压力为主）时保留原三段并以 ;AOI=点位列表 追加，避免丢点位。
            string aoiPoints = judgement.AoiNgPoints;
            if (!string.IsNullOrEmpty(aoiPoints))
            {
                resultstr = string.Equals(judgement.FailureCode, NgFailureCodes.AoiNg, StringComparison.OrdinalIgnoreCase)
                    ? judgement.ProtocolString + "|" + judgement.FailureCode + "|" + aoiPoints
                    : judgement.MesErrorDesc + ";AOI=" + aoiPoints;
            }

            writeLog($"[{stageTag}] 判定出口，回包={msg}，MES文案={resultstr}，点检={isInspection}", false);
        }

        /// <summary>「本轮未测试」落库用的固定中文名（不是 13 项不良项目之一，故 <c>FAILURE_CODE</c> 必须留 NULL）。</summary>
        private const string NotTestedFailureName = "电测未测试";

        /// <summary>
        /// 标准 CHECK 出口统一落库：把「机器人回包 / MES 文案 / 本地库」三处对齐。
        /// <list type="bullet">
        /// <item>新体系判出不良 → <paramref name="judgement"/> 的三列；</item>
        /// <item>本轮未测试（旧改写生效）→ <c>RISK_LEVEL='NG3'</c> + <c>FAILURE_CODE=NULL</c> + <c>FAILURE_NAME='电测未测试'</c>；</item>
        /// <item>电测通讯异常（旧改写生效）→ <c>COMM_FAIL</c> / <c>NG2</c> / 通讯异常。</item>
        /// </list>
        /// 为什么未测试必须写 NULL 码：<see cref="NgFailureClassifier.Classify"/> 第①步是"落库码最高优先"，
        /// 若把 <c>COMM_FAIL</c> 写进 <c>FAILURE_CODE</c>，固定码表会把它当高风险 → 下一次 CHECK 直接判 NG2，
        /// 把一只<b>从未测过</b>的产品永久锁死（客户口径里"未测试"也不是 13 项不良之一，不能新增码）。
        /// </summary>
        /// <param name="judgement">新体系判定结果（可能为"无不良"）。</param>
        /// <param name="tvOverride">旧改写实际生效的类别。</param>
        /// <param name="wocode">工单号。</param>
        /// <param name="partnoid">料号。</param>
        /// <param name="sn">产品序列号。</param>
        /// <param name="stageTag">CHECK1 / CHECK2。</param>
        /// <returns>落库成功返回 true。</returns>
        private bool PersistCheckOutcome(NgJudgement judgement, StandardTvOutcomeOverride tvOverride,
            string wocode, string partnoid, string sn, string stageTag)
        {
            switch (tvOverride)
            {
                case StandardTvOutcomeOverride.CommunicationFailure:
                    // 通讯异常是 13 项不良之一（固定码表为高风险）：与回包 NG2 一致地落库，
                    // 下次 CHECK 走"落库码优先"仍得 NG2，不漂移；HasRiskLevelNg2 也会据此锁定该 SN。
                    return SaveCheckClassification(wocode, partnoid, sn, stageTag,
                        NgFailureCodes.CommFail, RiskLevel.High,
                        NgFailureCodes.GetDisplayName(NgFailureCodes.CommFail));

                case StandardTvOutcomeOverride.NotTested:
                    return SaveCheckClassification(wocode, partnoid, sn, stageTag,
                        null, RiskLevel.Low, NotTestedFailureName);

                default:
                    return PersistJudgement(judgement, wocode, partnoid, sn, stageTag);
            }
        }

        /// <summary>
        /// 归档普通件最终分流和中文原因，保存失败时通过既有操作日志提示。
        /// </summary>
        /// <param name="wocode">工单号。</param>
        /// <param name="partnoid">料号。</param>
        /// <param name="sn">产品序列号。</param>
        /// <param name="stageTag">CHECK1 / CHECK2，仅用于日志。</param>
        /// <param name="failureCode">不良项目代码；未测试传 null。</param>
        /// <param name="risk">风险等级。</param>
        /// <param name="failureName">落库中文名。</param>
        /// <returns>落库成功返回 true。</returns>
        private bool SaveCheckClassification(string wocode, string partnoid, string sn, string stageTag,
            string failureCode, RiskLevel risk, string failureName)
        {
            string riskText = NgRiskLevel.ToDbText(risk);
            bool ok = sqlite.UpdateFailureClassification(wocode, partnoid, sn, failureCode, riskText, failureName);
            writeLog($"[{stageTag}] SN={sn}，工单={wocode}，结果={riskText ?? "合格"}，原因={failureName}，保存{(ok ? "成功" : "失败")}", !ok);
            return ok;
        }

        /// <summary>
        /// 落库 FAILURE_CODE / RISK_LEVEL / FAILURE_NAME。点检不调用。
        /// 合格也写（三列写 NULL），保证"同 SN 同一行"的 RISK_LEVEL 与本次结论一致。
        /// </summary>
        /// <param name="judgement">判定结果。</param>
        /// <param name="wocode">工单号。</param>
        /// <param name="partnoid">料号。</param>
        /// <param name="sn">产品序列号。</param>
        /// <param name="stageTag">阶段标签，仅用于日志。</param>
        /// <returns>落库成功返回 true。</returns>
        private bool PersistJudgement(NgJudgement judgement, string wocode, string partnoid, string sn, string stageTag)
        {
            if (judgement == null) return false;
            string code = judgement.HasFailure ? judgement.FailureCode : null;
            string name = judgement.HasFailure ? judgement.FailureName : null;
            // AOI 不良点位全量落 FAILURE_NAME：主因为 AOI_NG 时保持原有“点位串”格式；
            // 混合主因时以 ;AOI= 追加，保证查询外挂仍能取到全部 AOI 点位。
            if (judgement.HasFailure && !string.IsNullOrEmpty(judgement.AoiNgPoints))
            {
                name = string.Equals(judgement.FailureCode, NgFailureCodes.AoiNg, StringComparison.OrdinalIgnoreCase)
                    ? judgement.AoiNgPoints
                    : (string.IsNullOrEmpty(name) ? "AOI=" + judgement.AoiNgPoints : name + ";AOI=" + judgement.AoiNgPoints);
            }
            return SaveCheckClassification(wocode, partnoid, sn, stageTag, code, judgement.Risk, name);
        }

        /// <summary>
        /// 入口拦截（复测次数用尽 / 历史 NG2 锁定）后的统一处置，顺序不可调换：
        /// ① 先落占位判定（FAILURE_CODE=RETEST_LIMIT, RISK_LEVEL=NG2）；
        /// ② 再写完成信号 = 1（1 = 流程正常结束，PLC 才会放行到 CHECK1；写 2 会被 PLC 当异常直接分流，CHECK1 不执行）；
        /// ③ 返回，不启动仪器。
        /// 占位写入失败时反馈本工位异常 2，避免 CHECK1 将缺失记录误分到可复测皮带。
        /// </summary>
        /// <param name="stationIndex">工位序号（1/2/3），仅用于日志。</param>
        /// <param name="stageTag">耐压1 / 耐压2 / 耐压3。</param>
        /// <param name="sn">产品序列号。</param>
        /// <param name="wocode">工单号。</param>
        /// <param name="partnoid">料号。</param>
        /// <param name="completionAddress">本工位完成信号地址（AddressStart + 7/9/11）。</param>
        /// <param name="completionValue">完成信号值，恒为 1。</param>
        /// <returns>占位判定落库是否成功。</returns>
        private bool PersistRetestLimitAndRelease(int stationIndex, string stageTag, string sn, string wocode,
            string partnoid, int completionAddress, UInt16 completionValue)
        {
            bool saved = sqlite.UpdateFailureClassification(wocode, partnoid, sn,
                NgFailureCodes.RetestLimit,
                NgRiskLevel.ToDbText(RiskLevel.High),
                NgFailureCodes.GetDisplayName(NgFailureCodes.RetestLimit));

            if (!saved && !IsDualYElectricalTestModeActive())
            {
                // 最新行已隔离时保留原主因，CHECK1 可直接读取这条证据。
                sqlite.NgJudgementRow row;
                saved = sqlite.TryLoadNgJudgementRow(wocode, partnoid, sn, out row)
                    && row.RiskLevel == NgRiskLevel.HighProtocol && !string.IsNullOrWhiteSpace(row.FailureCode);
            }
            if (!saved)
            {
                writeLog($"[{stageTag}] SN={sn}，无法确认本轮NG2记录，完成信号写2，请人工隔离并核对报工", true);
            }
            else
            {
                writeLog($"[{stageTag}] 工位={stationIndex}，SN={sn}，复测已拦截，跳过耐压测试", true);
            }

            if (!saved) completionValue = 2;
            bool writeOk = PLC_write(completionAddress.ToString(), completionValue);
            if (!writeOk)
                writeLog($"[{stageTag}] ⚠ 完成信号写入失败 D{completionAddress}={completionValue}，SN={sn}，PLC 可能超时", true);

            return saved;
        }

        /// <summary>
        /// 汇总本轮所有判 NG / NG2 的判定工具，按工具序号升序输出 "工具名NG" 列表，并按点位名去重。
        /// 客户决策 7：点位名格式 {触发指令}-{工具序号}（如 A1-5）；报工格式 A1-5NG。
        /// 工具名为空时用 Command-Index 兜底，避免报工出现裸 "NG"。
        /// 只读工具状态，绝不修改（复用现有 <see cref="IsAoiNgInspectionDetectStatus"/> 的「检出不良」口径）。
        /// </summary>
        /// <returns>点位串（"A1-5NG,A2-3NG"）；无不良工具时返回空字符串。</returns>
        private string BuildAoiNgPointList()
        {
            try
            {
                List<string> points = DataModel.FaraVisionDataModel.Processmodel.Tools
                    .Where(IsJudgingTool)
                    .Where(t => IsAoiNgInspectionDetectStatus(t.ToolStatus))
                    .OrderBy(t => t.Index)
                    .Select(t =>
                    {
                        string name = string.IsNullOrWhiteSpace(t.Name)
                            ? string.Format("{0}-{1}", t.Command, t.Index)
                            : t.Name.Trim();
                        return name + "NG";
                    })
                    // 按点位名去重（忽略大小写），保留 Index 升序下首次出现的位置。
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return points.Count == 0 ? string.Empty : string.Join(",", points.ToArray());
            }
            catch (Exception ex)
            {
                writeLog($"[AOI] 汇总NG点位失败：{ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>三态描述（未测 / 合格 / 不合格），仅用于日志。</summary>
        /// <param name="value">压力结论。</param>
        /// <returns>中文描述。</returns>
        private static string DescribeTriState(bool? value)
        {
            if (!value.HasValue) return "未测";
            return value.Value ? "合格" : "不合格";
        }

        /// <summary>在内存 ProductInfoRecords 中按 SN 查找过程记录；点检与读库失败时使用。</summary>
        /// <param name="sn">产品序列号。</param>
        /// <param name="record">命中的记录；未命中为 null。</param>
        /// <returns>命中返回 true。</returns>
        private bool TryFindProductInfoRecord(string sn, out ProductInfoRecord record)
        {
            record = null;
            if (string.IsNullOrWhiteSpace(sn)) return false;
            foreach (ProductInfoRecord candidate in DataModel.Recordmodel.ProductInfoRecords)
            {
                if (candidate != null && candidate.Productinfo != null &&
                    string.Equals(candidate.Productinfo.SN, sn, StringComparison.Ordinal))
                {
                    record = candidate;
                    return true;
                }
            }
            return false;
        }
    }
}
