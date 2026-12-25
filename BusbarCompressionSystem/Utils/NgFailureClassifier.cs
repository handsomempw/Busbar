using System;
using System.Collections.Generic;
using System.Linq;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// 判定输入。刻意用 struct + 公开字段：无分配、可整份比对、单元测试直接构造。
    /// 零依赖：由调用方算好 <see cref="TvCommunicationFailure"/> 与 <see cref="TvFailureCode"/> 再传入。
    /// </summary>
    public struct NgJudgementInput
    {
        /// <summary>落库中已有的 FAILURE_CODE（最高优先，用于"复测次数达上限"这类前置判定）。</summary>
        public string PersistedFailureCode;

        /// <summary>
        /// <see cref="PersistedFailureCode"/> 配套的风险等级。
        /// 来源有两个，语义完全一致："这个码对应几级，权威方已经说过了"：
        ///   ① 正常路径：<c>BusbarCompressionData.RISK_LEVEL</c> 列（落库结论，避免二次 CHECK 时用固定码表重新推导导致等级漂移）；
        ///   ② 点检路径：<c>耐压状态映射.xml</c> 里该仪器码显式配置的 <c>RiskLevel</c>（点检不读库，但同样不能靠固定码表猜）。
        /// 为空 = 未知，退回固定码表。
        /// </summary>
        public RiskLevel? PersistedRisk;

        /// <summary>
        /// 仪器码的有效风险等级，仅应用于同一 TvFailureCode。已归档的同项目等级优先。
        /// </summary>
        public RiskLevel? TvConfiguredRisk;

        /// <summary>本次为入口拦截（<c>RecordRetestEntry</c> 返回 false）。</summary>
        public bool RetestLimit;

        /// <summary>前检拍照是否合格。</summary>
        public bool TakePhoto1;

        /// <summary>阻值实测值。</summary>
        public float Res;

        /// <summary>阻值上限；&lt;=0 表示本工位不参与判定。</summary>
        public float ResMax;

        /// <summary>耐压峰值（V）。缺少采信原码时沿用历史正电压门槛。</summary>
        public float TvMaxVoltage;

        /// <summary>耐压仪器判定结果。</summary>
        public bool TvResult;

        /// <summary>带模式前缀的显示文本，用于旧库兼容与追溯。</summary>
        public string TvInfo;

        /// <summary>通信异常标记，含无法识别的采信原码。</summary>
        public bool TvCommunicationFailure;

        /// <summary>仪器原码或兼容显示名对应的业务不良代码，正常 PASS 为空。</summary>
        public string TvFailureCode;

        /// <summary>XML 自定义项目的显示名，仅在主因命中对应仪器码且无标准业务名称时用于报工。</summary>
        public string TvFailureName;

        /// <summary>本轮已有仪器确认的结束码。即使电压采样为零，也保留明确的失败原因。</summary>
        public bool HasTerminalStatus;

        /// <summary>null = 本轮压力未测；false = 压力不合格。</summary>
        public bool? PressureResult;

        /// <summary>AOI 是否判定不良。</summary>
        public bool AoiNg;

        /// <summary>AOI 不良点位串（"A1-5NG,A2-3NG"）。</summary>
        public string AoiNgPoints;
    }

    /// <summary>判定结果。出口唯一消费对象（机器人回包 / MES 文案 / 落库三处同源）。</summary>
    public sealed class NgJudgement
    {
        /// <summary>不良项目代码；合格为 null。</summary>
        public string FailureCode { get; set; }

        /// <summary>不良项目中文名；合格为 null。</summary>
        public string FailureName { get; set; }

        /// <summary>风险等级。</summary>
        public RiskLevel Risk { get; set; }

        /// <summary>人可读的归类理由，写日志/追踪用。</summary>
        public string Reason { get; set; }

        /// <summary>AOI 不良点位全量串（"A1-5NG,A2-3NG"），非 AOI 不良为 null。</summary>
        public string AoiNgPoints { get; set; }

        /// <summary>是否判出不良项目。</summary>
        public bool HasFailure
        {
            get { return !string.IsNullOrEmpty(FailureCode); }
        }

        /// <summary>机器人回包：OK / NG1 / NG2 / NG3 / NG4。</summary>
        public string ProtocolString
        {
            get { return NgRiskLevel.ToProtocol(Risk); }
        }

        /// <summary>与现有 Check1/Check2 整数码对齐（2 = NG2 分支，3 = NG3 分支，0 = OK）。</summary>
        public int CheckCode
        {
            get { return NgRiskLevel.ToCheckCode(Risk); }
        }

        /// <summary>
        /// AOI 点位串中的首个点位，仅供旧查询/日志兼容；MES 报文已改用 <see cref="AoiNgPoints"/> 全量串。
        /// </summary>
        public string PrimaryAoiPoint
        {
            get
            {
                if (string.IsNullOrWhiteSpace(AoiNgPoints)) return null;
                return AoiNgPoints.Split(',')[0].Trim();
            }
        }

        /// <summary>
        /// MES errorDesc（客户决策 2：格式 B "等级|代码|中文名"）。
        /// 合格仍返回"合格"，兼容 <c>MES_ORACLE_DATABASE.cs:640</c> 的 isOk 判定。
        /// </summary>
        public string MesErrorDesc
        {
            get
            {
                if (!HasFailure) return "合格";
                return NgRiskLevel.ToProtocol(Risk) + "|" + FailureCode + "|" + FailureName;
            }
        }

        /// <summary>追踪日志文本。</summary>
        /// <returns>"CODE(中文/协议/理由)" 或 "OK(理由)"。</returns>
        public override string ToString()
        {
            return HasFailure
                ? string.Format("{0}({1}/{2}/{3})", FailureCode, FailureName, ProtocolString, Reason)
                : "OK(" + Reason + ")";
        }
    }

    /// <summary>
    /// 判定唯一入口（纯函数，零依赖）。
    /// 契约：
    ///  1) FAILURE_CODE 非空即直接采信，不再看拍照/阻值/耐压/压力（客户 v2 决策 4 的"最高优先级"）；
    ///  2) 入口拦截 → RETEST_LIMIT；
    ///  3) 通信异常（TvCommunicationFailure）优先于压力/阻值等 NG3 项目（客户决策 2-b：产品已测但结果不可信）；
    ///  4) 多项目并存时按"风险降序 + PriorityOrder"取主项目（铁律 3：NG2 优先）；
    ///  5) 无任何项目 → Risk = None。
    /// </summary>
    public static class NgFailureClassifier
    {
        /// <summary>判定唯一入口。</summary>
        /// <param name="input">本轮全部判定依据。</param>
        /// <returns>判定结果，绝不为 null。</returns>
        public static NgJudgement Classify(NgJudgementInput input)
        {
            // ① 落库码最高优先
            if (!string.IsNullOrWhiteSpace(input.PersistedFailureCode))
            {
                NgJudgement persisted = Build(input.PersistedFailureCode,
                    "落库FAILURE_CODE优先（不再走TV/压力判定）", null,
                    EffectiveRisk(input, input.PersistedFailureCode));
                persisted.AoiNgPoints = input.AoiNgPoints;
                return WithTvName(persisted, input);
            }

            // ② 入口拦截
            if (input.RetestLimit)
                return Build(NgFailureCodes.RetestLimit, "入口拦截（复测次数用尽/历史NG2锁定）", null);

            var codes = new List<string>();

            // 前检失败在电测启动之前结束本轮，压力、阻值以及仪器默认值都不构成该件电测结论。
            if (!input.TakePhoto1) return Build(NgFailureCodes.PrePhotoNg, "拍照留底不良", null);

            if (input.ResMax > 0 && input.Res > input.ResMax) codes.Add(NgFailureCodes.ResOver);

            // 测前参数失败没有电压，快速短路也可能在首次有效电压采样前结束。两者均有明确的业务依据。
            if (input.TvCommunicationFailure)
            {
                codes.Add(NgFailureCodes.CommFail);
            }
            else if (!string.IsNullOrEmpty(input.TvFailureCode)
                     && (((input.HasTerminalStatus || input.TvMaxVoltage > 0) && !input.TvResult)
                         || IsParameterFailureCode(input.TvFailureCode)
                         || IsTestTimeoutCode(input.TvFailureCode)
                         || string.Equals(input.TvFailureCode, NgFailureCodes.NoPressureConnectFail, StringComparison.OrdinalIgnoreCase)))
            {
                codes.Add(input.TvFailureCode);
            }

            if (input.PressureResult.HasValue && !input.PressureResult.Value)
                codes.Add(NgFailureCodes.PressureOver);

            if (input.AoiNg) codes.Add(NgFailureCodes.AoiNg);

            if (codes.Count == 0)
                return new NgJudgement { Risk = RiskLevel.None, Reason = "全部判定项目合格" };

            string primary = SelectPrimary(codes, input);
            NgJudgement result = Build(primary, codes.Count == 1 ? NgFailureCodes.GetDisplayName(primary) : "多项异常：" + string.Join(",", codes), codes,
                EffectiveRisk(input, primary));
            result.AoiNgPoints = input.AoiNgPoints;
            return WithTvName(result, input);
        }

        /// <summary>标准项目沿用统一质量术语，自定义项目保留 XML 中供操作员识别的中文描述。</summary>
        /// <param name="result">已按风险和优先级确定主因的结论。</param>
        /// <param name="input">本轮仪器码对应的业务项目及显示名。</param>
        /// <returns>补全 MES 名称的判定，分流等级保持原值。</returns>
        private static NgJudgement WithTvName(NgJudgement result, NgJudgementInput input)
        {
            if (!string.IsNullOrWhiteSpace(input.TvFailureName)
                && string.Equals(result.FailureCode, input.TvFailureCode, StringComparison.OrdinalIgnoreCase)
                && !NgFailureCodes.IsKnown(result.FailureCode))
                result.FailureName = input.TvFailureName;
            return result;
        }

        /// <summary>从多个候选码中选主项目：先 NG2 压 NG3，再按 <see cref="NgFailureCodes.PriorityOrder"/>。</summary>
        /// <param name="codes">候选码集合，可为 null/空。</param>
        /// <returns>主项目码；无候选返回 null。</returns>
        public static string SelectPrimary(IList<string> codes)
        {
            return SelectPrimary(codes, default(NgJudgementInput));
        }

        /// <summary>
        /// 从多个候选码中选主项目（带配置覆盖）。
        /// 权重必须与最终产出的等级同源：若某个候选码在 xml 里被显式配置成 NG3（如 <c>TV_AMP_ERROR</c>），
        /// 就不能让固定码表把它当"未收录 → 高风险"来参与择优，否则会选错主项目、进而判错等级。
        /// </summary>
        /// <param name="codes">候选码集合。</param>
        /// <param name="input">本轮输入，用于取显式配置的风险覆盖。</param>
        /// <returns>主项目码；无候选返回 null。</returns>
        public static string SelectPrimary(IList<string> codes, NgJudgementInput input)
        {
            if (codes == null || codes.Count == 0) return null;

            string best = null;
            int bestRisk = -1;
            int bestOrder = int.MaxValue;
            foreach (string code in codes)
            {
                if (string.IsNullOrWhiteSpace(code)) continue;
                RiskLevel risk = EffectiveRisk(input, code);
                int riskWeight = risk == RiskLevel.High ? 3 : (risk == RiskLevel.Low ? 2 : 1);
                int order = IndexOf(code);
                if (riskWeight > bestRisk || (riskWeight == bestRisk && order < bestOrder))
                {
                    best = code;
                    bestRisk = riskWeight;
                    bestOrder = order;
                }
            }
            return best;
        }

        /// <summary>
        /// 单个码的有效风险等级。优先级（高→低）：
        ///   ① 同一项目已有归档等级，复判保留该轮结论；
        ///   ② 首判使用本轮仪器映射的有效等级；
        ///   ③ 代码内固定码表（<see cref="NgFailureCodes"/>）；
        ///   ④ 都没有 → 高风险（防御性：宁可拦错，不可放错）。
        /// 刻意要求"码必须对得上"：配置只对它所描述的那一个码生效，不会污染其它候选码。
        /// </summary>
        /// <param name="input">本轮输入。</param>
        /// <param name="code">待取等级的码。</param>
        /// <returns>有效风险等级。</returns>
        private static RiskLevel EffectiveRisk(NgJudgementInput input, string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return RiskLevel.None;
            string normalized = code.Trim();

            if (input.PersistedRisk == RiskLevel.High && string.Equals(normalized, input.PersistedFailureCode, StringComparison.OrdinalIgnoreCase))
                return RiskLevel.High;
            if (normalized == NgFailureCodes.PrePhotoNg || normalized == NgFailureCodes.CheckFailed) return RiskLevel.Photo;
            if (normalized == NgFailureCodes.AoiNg || normalized == NgFailureCodes.AoiLimit) return RiskLevel.Aoi;
            if (input.PersistedRisk.HasValue
                && !string.IsNullOrWhiteSpace(input.PersistedFailureCode)
                && string.Equals(normalized, input.PersistedFailureCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return input.PersistedRisk.Value;
            }

            if (input.TvConfiguredRisk.HasValue
                && !string.IsNullOrWhiteSpace(input.TvFailureCode)
                && string.Equals(normalized, input.TvFailureCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return input.TvConfiguredRisk.Value;
            }

            RiskLevel risk;
            if (NgFailureCodes.TryGetRisk(normalized, out risk)) return risk;
            return RiskLevel.High;
        }

        /// <summary>
        /// CHECK1 和 CHECK2 保留原校验对缺项、零电压和多模式的保护。
        /// 已有具体主因时沿用分类器，未测和通信故障仍由原完整性判断处理。
        /// </summary>
        /// <param name="judgement">本轮按仪器、前检和工艺字段得出的结论。</param>
        /// <param name="checkCode">本轮 SQLite 综合校验整数码。</param>
        /// <param name="trusted">本轮已形成所需过程行，或属于独立 AOI 模式。</param>
        /// <returns>供回包、报工和本地归档共同使用的结论。</returns>
        public static NgJudgement ReconcileCheck(NgJudgement judgement, int checkCode, bool trusted)
        {
            // TODO(D3): 按 tests/NG-operations.md 将模式完整性和原整数码合入一次工单快照判定。
            if (checkCode == 1 && !judgement.HasFailure)
                return WithAoiPoints(
                    Classify(new NgJudgementInput { PersistedFailureCode = NgFailureCodes.CheckFailed }), judgement);
            if (!trusted || checkCode == 0) return judgement;
            if (!judgement.HasFailure || (judgement.Risk == RiskLevel.Aoi && (checkCode == 2 || checkCode == 3)
                && judgement.FailureCode != NgFailureCodes.AoiLimit))
                return WithAoiPoints(
                    ClassifyFromCheckCode(checkCode, "CHECK", "综合校验未通过"), judgement);
            return judgement;
        }

        /// <summary>
        /// 综合校验替换判定后继续携带原判定的 AOI 全量点位。
        /// AOI 不良叠加压力为空等混合场景会被整数码覆盖主因，若不保留点位，MES 文案和本地 FAILURE_NAME 都会丢点位。
        /// </summary>
        private static NgJudgement WithAoiPoints(NgJudgement replaced, NgJudgement source)
        {
            if (replaced != null && source != null && !string.IsNullOrEmpty(source.AoiNgPoints))
                replaced.AoiNgPoints = source.AoiNgPoints;
            return replaced;
        }

        /// <summary>原校验有不良而分类器缺少主因时保留原分流，避免归档为空。</summary>
        /// <param name="checkCode">Check1/Check2 整数码。</param>
        /// <param name="stageTag">阶段标签，仅用于理由文案。</param>
        /// <param name="reason">补充理由。</param>
        /// <returns>判定结果。</returns>
        public static NgJudgement ClassifyFromCheckCode(int checkCode, string stageTag, string reason)
        {
            RiskLevel risk = NgRiskLevel.FromCheckCode(checkCode);
            if (risk == RiskLevel.None)
                return new NgJudgement { Risk = RiskLevel.None, Reason = reason ?? "合格" };

            string code = checkCode == 1 ? NgFailureCodes.PrePhotoNg
                        : checkCode == 2 ? NgFailureCodes.TvCheck
                        : checkCode == 4 ? NgFailureCodes.AoiNg
                        : NgFailureCodes.CheckData;
            string reasonText = reason ?? ("整数码" + checkCode);
            if (!string.IsNullOrEmpty(stageTag)) reasonText = stageTag + "：" + reasonText;
            return Build(code, reasonText, null);
        }

        /// <summary>
        /// 是否为「参数下发失败 / 参数回读失败」类代码。
        /// 这两项的共同特征：产品<b>尚未测试</b>（客户决策 2-b → NG3 可复测），且此时 TVMAXVOLTAGE 恒为 0，
        /// 因此不能沿用"有有效电压才算耐压不良"的门槛，必须显式放行。
        /// </summary>
        /// <param name="failureCode">候选不良项目代码。</param>
        /// <returns>属于参数类失败返回 true。</returns>
        private static bool IsParameterFailureCode(string failureCode)
        {
            if (string.IsNullOrWhiteSpace(failureCode)) return false;
            string code = failureCode.Trim();
            return string.Equals(code, NgFailureCodes.ParamDownloadFail, StringComparison.OrdinalIgnoreCase)
                || string.Equals(code, NgFailureCodes.ParamReadbackFail, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 是否为 ACW/DCW 测试超时码。超时可能发生在 Ramp Up 早期、峰值电压仍为 0，
        /// 与参数类失败一样不能沿用“有有效电压才算耐压不良”的门槛，否则会掉进 TV_CHECK/CHECK_DATA 兜底桶。
        /// </summary>
        private static bool IsTestTimeoutCode(string failureCode)
        {
            if (string.IsNullOrWhiteSpace(failureCode)) return false;
            string code = failureCode.Trim();
            return string.Equals(code, NgFailureCodes.TvAcwTimeout, StringComparison.OrdinalIgnoreCase)
                || string.Equals(code, NgFailureCodes.TvDcwTimeout, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>在优先级表中查下标；用于电测多项异常的同级比较。</summary>
        private static int IndexOf(string code)
        {
            string[] order = NgFailureCodes.PriorityOrder;
            for (int i = 0; i < order.Length; i++)
                if (string.Equals(order[i], code, StringComparison.OrdinalIgnoreCase)) return i;
            return int.MaxValue - 1;
        }

        /// <summary>
        /// 由代码构造判定结果。
        /// <paramref name="riskOverride"/> 非空时优先使用（来自 xml 显式配置或落库 RISK_LEVEL）；
        /// 为空则走固定码表，未收录仍按高风险。
        /// </summary>
        private static NgJudgement Build(string failureCode, string reason, IList<string> candidates,
            RiskLevel? riskOverride = null)
        {
            string normalized = (failureCode ?? string.Empty).Trim();
            RiskLevel risk;
            if (riskOverride.HasValue)
                risk = riskOverride.Value;
            else if (!NgFailureCodes.TryGetRisk(normalized, out risk))
                risk = RiskLevel.High;   // 未知码防御性按高风险

            string name;
            if (!NgFailureCodes.TryGetDisplayName(normalized, out name)) name = normalized;

            string reasonText = reason;
            if (candidates != null && candidates.Count > 1)
                reasonText += "，候选=" + string.Join("/", candidates.ToArray());
            if (riskOverride.HasValue && !NgFailureCodes.IsKnown(normalized))
                reasonText += "，等级来自配置覆盖";      // 便于现场区分"码表判定"与"配置/落库覆盖"

            return new NgJudgement
            {
                FailureCode = normalized,
                FailureName = name,
                Risk = risk,
                Reason = reasonText
            };
        }
    }
}
