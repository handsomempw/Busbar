using System;
using System.Collections.Generic;
using System.Linq;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// 不良项目代码（FailureCode）唯一码表：代码 → 中文名 → 风险等级的单一事实源。
    /// 零依赖：不引用任何工程内部命名空间，可脱离 WPF/SQLite 单独编译与单测。
    /// 命名规范：<c>模块_原因</c>，全大写 + 下划线，禁止中文入库。
    /// 模块前缀：TV_ 耐压仪器判定、PRE_PHOTO_ 前检拍照、PARAM_ 参数、AOI_ 视觉、RETEST_ 复测流程。
    /// </summary>
    public static class NgFailureCodes
    {
        // 电测、前检及 AOI 业务项目，分流值由下方映射表维护。

        /// <summary>阻值超限。</summary>
        public const string ResOver = "RES_OVER";

        /// <summary>超下限（仪器结束态 LO-LIMIT / LOWER）。</summary>
        public const string TvLoLimit = "TV_LO_LIMIT";

        /// <summary>压力超限（与阻值不良区分）。</summary>
        public const string PressureOver = "PRESSURE_OVER";

        /// <summary>测试中止（人为按停或设备异常中断）。</summary>
        public const string TestAbort = "TEST_ABORT";

        /// <summary>前检拍照不良（原 NG1）。</summary>
        public const string PrePhotoNg = "PRE_PHOTO_NG";

        /// <summary>工单核验未完成，按 NG1 退出本轮，允许恢复后重新扫码。</summary>
        public const string CheckFailed = "CHECK_FAILED";

        /// <summary>参数下发失败（产品尚未测 → 低风险）。</summary>
        public const string ParamDownloadFail = "PARAM_DOWNLOAD_FAIL";

        /// <summary>参数回读失败（产品尚未测 → 低风险）。</summary>
        public const string ParamReadbackFail = "PARAM_READBACK_FAIL";

        /// <summary>未加压可复测-仪器连接失败：Start() 入口连接失败或仪器实例为空，启动指令未发出、未进入加压测试 → NG3 可复测。</summary>
        public const string NoPressureConnectFail = "TV_NO_PRESSURE_CONNECT_FAIL";

        /// <summary>AOI 不良（原 NG4）。</summary>
        public const string AoiNg = "AOI_NG";

        /// <summary>CHECK1 确认 AOI 入口次数用尽，机器人按 NG4 分流，电测合格证据保留。</summary>
        public const string AoiLimit = "AOI_RETEST_LIMIT";

        /// <summary>原校验返回阻值或压力异常，现有字段无法确认具体超限项。</summary>
        public const string CheckData = "CHECK_DATA";

        /// <summary>已有电测行却未通过综合校验，保留 NG2，避免把未证实的原因写成击穿或通信故障。</summary>
        public const string TvCheck = "TV_CHECK";

        // ── NG2 高风险、不可复测（5 项）──

        /// <summary>击穿。</summary>
        public const string TvBreakdown = "TV_BREAKDOWN";

        /// <summary>短路（仪器 SHORT / GFI 共用）。</summary>
        public const string TvShort = "TV_SHORT";

        /// <summary>超上限（仪器 HI-LIMIT / UPPER 共用）。</summary>
        public const string TvHiLimit = "TV_HI_LIMIT";

        /// <summary>通讯异常（产品已测但结果不可信 → 高风险，客户决策 2-b）。</summary>
        public const string CommFail = "COMM_FAIL";

        /// <summary>ACW 交流耐压测试超时未完成（已测但无可信结束态，沿用现 NG2 高风险口径）。</summary>
        public const string TvAcwTimeout = "TV_ACW_TIMEOUT";

        /// <summary>DCW 直流耐压测试超时未完成（已测但无可信结束态，沿用现 NG2 高风险口径）。</summary>
        public const string TvDcwTimeout = "TV_DCW_TIMEOUT";

        /// <summary>复测次数达上限 / 历史 NG2 锁定。</summary>
        public const string RetestLimit = "RETEST_LIMIT";

        /// <summary>
        /// 电测结果落库异常：仪器真测返回了结果，但结果没有落到本轮行（NG2 高风险，独立类别）。
        /// 与 COMM_FAIL（已测但结果不可信）、RETEST_LIMIT（入口/绕站拦截）、NOTESTED（未测）区分。
        /// 不加入 13 项固定统计口径的 PriorityOrder，仅作为独立落库失败码参与分级与锁定。
        /// </summary>
        public const string TvResultLost = "TV_RESULT_LOST";

        // ── 扩展码（不属于 13 项统计口径，不参与风险锁定）──

        /// <summary>点检 SN 配置重复等上位机侧配置错误。</summary>
        public const string ConfigError = "CONFIG_ERROR";

        /// <summary>
        /// 主项目优先级：风险等级降序优先（NG2 永远压 NG3，客户铁律 3），同级按本表顺序取第一个。
        /// 顺序即合同：改动此数组等于改判定规则，必须评审。
        /// </summary>
        public static readonly string[] PriorityOrder =
        {
            RetestLimit,                                            // 次数用尽/历史锁定，最高优先
            TvBreakdown, TvShort, TvHiLimit,                        // 仪器判定类 NG2
            CommFail,                                               // 通讯类 NG2
            TvAcwTimeout, TvDcwTimeout,                             // 测试超时类 NG2（与现网 COMM_FAIL 同级，不改变原有码之间的相对顺序）
            ParamDownloadFail, ParamReadbackFail,                   // 未测类 NG3（客户决策 2-b：产品还没测）
            NoPressureConnectFail,                                  // 未加压连接失败 NG3（不进 NG2 高风险优先级组）
            TvLoLimit, PressureOver, ResOver, AoiNg, TestAbort,
            ConfigError, PrePhotoNg, CheckFailed, AoiLimit, CheckData, TvCheck
        };

        /// <summary>代码 → 中文名。初始化后只读。</summary>
        private static readonly Dictionary<string, string> DisplayNames =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { ResOver, "阻值超限" },
                { TvLoLimit, "超下限" },
                { PressureOver, "压力超限" },
                { TestAbort, "测试中止" },
                { PrePhotoNg, "前检拍照不良" },
                { CheckFailed, "数据库核验失败" },
                { ParamDownloadFail, "参数下发失败" },
                { ParamReadbackFail, "参数回读失败" },
                { NoPressureConnectFail, "未加压可复测-仪器连接失败" },
                { AoiNg, "AOI不良" },
                { AoiLimit, "AOI复测次数达上限" },
                { CheckData, "阻值或压力数据异常" },
                { TvCheck, "耐压测试不合格" },
                { TvBreakdown, "击穿" },
                { TvShort, "短路" },
                { TvHiLimit, "超上限" },
                { CommFail, "通讯异常" },
                { TvAcwTimeout, "交流耐压测试超时" },
                { TvDcwTimeout, "直流耐压测试超时" },
                { RetestLimit, "复测次数达上限" },
                { TvResultLost, "电测结果落库异常" },
                { ConfigError, "配置错误" }
            };

        /// <summary>代码 → 风险等级。初始化后只读。</summary>
        private static readonly Dictionary<string, RiskLevel> Risks =
            new Dictionary<string, RiskLevel>(StringComparer.OrdinalIgnoreCase)
            {
                { ResOver, RiskLevel.Low },
                { TvLoLimit, RiskLevel.Low },
                { PressureOver, RiskLevel.Low },
                { TestAbort, RiskLevel.Low },
                { PrePhotoNg, RiskLevel.Photo },
                { CheckFailed, RiskLevel.Photo },
                { ParamDownloadFail, RiskLevel.Low },
                { ParamReadbackFail, RiskLevel.Low },
                { NoPressureConnectFail, RiskLevel.Low },
                { AoiNg, RiskLevel.Aoi },
                { AoiLimit, RiskLevel.Aoi },
                { CheckData, RiskLevel.Low },
                { TvCheck, RiskLevel.High },
                { TvBreakdown, RiskLevel.High },
                { TvShort, RiskLevel.High },
                { TvHiLimit, RiskLevel.High },
                { CommFail, RiskLevel.High },
                { TvAcwTimeout, RiskLevel.High },
                { TvDcwTimeout, RiskLevel.High },
                { RetestLimit, RiskLevel.High },
                { TvResultLost, RiskLevel.High },                        // 真测过但结果落库异常：NG2 高风险锁定
                { ConfigError, RiskLevel.None }                          // 配置错误不参与风险锁定（PRD 9.4）
            };

        /// <summary>查询代码对应的风险等级（不抛异常、不猜默认值）。</summary>
        /// <param name="failureCode">不良项目代码。</param>
        /// <param name="risk">命中的风险等级；未命中为 None。</param>
        /// <returns>码表命中返回 true。</returns>
        public static bool TryGetRisk(string failureCode, out RiskLevel risk)
        {
            risk = RiskLevel.None;
            return !string.IsNullOrWhiteSpace(failureCode) && Risks.TryGetValue(failureCode.Trim(), out risk);
        }

        /// <summary>查询代码对应的中文名。</summary>
        /// <param name="failureCode">不良项目代码。</param>
        /// <param name="displayName">命中的中文名；未命中为 null。</param>
        /// <returns>码表命中返回 true。</returns>
        public static bool TryGetDisplayName(string failureCode, out string displayName)
        {
            displayName = null;
            return !string.IsNullOrWhiteSpace(failureCode) && DisplayNames.TryGetValue(failureCode.Trim(), out displayName);
        }

        /// <summary>未知码按高风险处理（防御性：宁可拦错，不可放错）。</summary>
        /// <param name="failureCode">不良项目代码。</param>
        /// <returns>风险等级；未知码返回 <see cref="RiskLevel.High"/>。</returns>
        public static RiskLevel GetRisk(string failureCode)
        {
            RiskLevel risk;
            if (TryGetRisk(failureCode, out risk)) return risk;
            return RiskLevel.High;
        }

        /// <summary>取中文名；未知码原样返回（去空白）。</summary>
        /// <param name="failureCode">不良项目代码。</param>
        /// <returns>中文名或原代码。</returns>
        public static string GetDisplayName(string failureCode)
        {
            string name;
            if (TryGetDisplayName(failureCode, out name)) return name;
            return string.IsNullOrWhiteSpace(failureCode) ? string.Empty : failureCode.Trim();
        }

        /// <summary>该代码是否在码表内（含 CONFIG_ERROR）。</summary>
        /// <param name="failureCode">不良项目代码。</param>
        /// <returns>在码表内返回 true。</returns>
        public static bool IsKnown(string failureCode)
        {
            return !string.IsNullOrWhiteSpace(failureCode) && Risks.ContainsKey(failureCode.Trim());
        }

        /// <summary>
        /// 仪器结束码 → 派生的 FailureCode（仅在 耐压状态映射.xml 未配 FailureCode 时使用）。
        /// 例："LO-LIMIT" → "TV_LO_LIMIT"，"RISELOW" → "TV_RISELOW"。
        /// 这是"配置缺省兜底"，不属于 13 项固定口径，日志会标记 CodeConfigured=false。
        /// </summary>
        /// <param name="instrumentCode">仪器原始结束码。</param>
        /// <returns>派生代码；入参为空时返回空字符串。</returns>
        public static string BuildDerivedTvCode(string instrumentCode)
        {
            string code = (instrumentCode ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length == 0) return string.Empty;
            return "TV_" + code.Replace('-', '_').Replace(' ', '_');
        }

        /// <summary>全量代码列表（按优先级顺序）。</summary>
        /// <returns>代码列表副本，调用方可自由修改。</returns>
        public static IList<string> GetAll()
        {
            return PriorityOrder.ToList();
        }
    }
}
