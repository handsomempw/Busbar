using System;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// 风险等级（协议维度）。
    /// 成员名刻意不用 NG2/NG3，避免与 AOI 工具状态枚举里的 NG2 成员视觉混淆；
    /// 数值与现有整数码对齐：<c>High = 2</c>（原 NG2 分支）、<c>Low = 3</c>（原 NG3 分支）。
    /// </summary>
    public enum RiskLevel
    {
        /// <summary>合格。</summary>
        None = 0,

        /// <summary>高风险，永久不可复测 → 协议字符串 "NG2"。</summary>
        High = 2,

        /// <summary>低风险，可复测 → 协议字符串 "NG3"。</summary>
        Low = 3,

        /// <summary>前检留底或工单核验失败，本轮由 NG1 通道退出。</summary>
        Photo = 1,

        /// <summary>AOI 不良或 AOI 次数用尽，按视觉工序分流。</summary>
        Aoi = 4
    }

    /// <summary>
    /// 风险等级与机器人协议字符串、Check 整数码的翻译中心。
    /// 全工程只允许在这里出现 "NG2"/"NG3" 协议字面量（其它位置一律引用本类常量）。
    /// 零依赖：不引用任何工程内部命名空间，可脱离 WPF/SQLite 单独编译与单测。
    /// </summary>
    public static class NgRiskLevel
    {
        /// <summary>前检或工单核验失败的机器人分流值。</summary>
        public const string PhotoProtocol = "NG1";

        /// <summary>AOI 不良及超限的机器人分流值。</summary>
        public const string AoiProtocol = "NG4";

        /// <summary>高风险协议字符串。</summary>
        public const string HighProtocol = "NG2";

        /// <summary>低风险协议字符串。</summary>
        public const string LowProtocol = "NG3";

        /// <summary>合格协议字符串。</summary>
        public const string OkProtocol = "OK";

        /// <summary>风险等级 → 机器人协议字符串（OK / NG1 / NG2 / NG3 / NG4）。</summary>
        /// <param name="level">风险等级。</param>
        /// <returns>协议字符串，按工序和风险分流。</returns>
        public static string ToProtocol(RiskLevel level)
        {
            if (level == RiskLevel.Photo) return PhotoProtocol;
            if (level == RiskLevel.Aoi) return AoiProtocol;
            if (level == RiskLevel.High) return HighProtocol;
            if (level == RiskLevel.Low) return LowProtocol;
            return OkProtocol;
        }

        /// <summary>
        /// 风险等级 → 落库文本。合格返回 null，便于 SQL 里 <c>RISK_LEVEL IS NULL</c> 筛合格行。
        /// </summary>
        /// <param name="level">风险等级。</param>
        /// <returns>NG1 至 NG4，合格时为空。</returns>
        public static string ToDbText(RiskLevel level)
        {
            return level == RiskLevel.None ? null : ToProtocol(level);
        }

        /// <summary>协议字符串 → 风险等级。接受 NG1 至 NG4（大小写不敏感）。</summary>
        /// <param name="text">协议字符串或落库文本。</param>
        /// <param name="level">解析结果；失败时为 <see cref="RiskLevel.None"/>。</param>
        /// <returns>解析成功返回 true。</returns>
        public static bool TryParseProtocol(string text, out RiskLevel level)
        {
            level = RiskLevel.None;
            string normalized = (text ?? string.Empty).Trim();
            if (string.Equals(normalized, PhotoProtocol, StringComparison.OrdinalIgnoreCase)) { level = RiskLevel.Photo; return true; }
            if (string.Equals(normalized, AoiProtocol, StringComparison.OrdinalIgnoreCase)) { level = RiskLevel.Aoi; return true; }
            if (string.Equals(normalized, HighProtocol, StringComparison.OrdinalIgnoreCase))
            {
                level = RiskLevel.High;
                return true;
            }
            if (string.Equals(normalized, LowProtocol, StringComparison.OrdinalIgnoreCase))
            {
                level = RiskLevel.Low;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 风险等级 → Check1/Check2 整数码。
        /// 与现有 switch 完全兼容：2 = 原有 NG2 分支，3 = 原有 NG3 分支，0 = 合格。
        /// </summary>
        /// <param name="level">风险等级。</param>
        /// <returns>整数码。</returns>
        public static int ToCheckCode(RiskLevel level)
        {
            return (int)level;
        }

        /// <summary>
        /// 整数码 → 风险等级。1=前检或工单核验异常、2=高风险、3=低风险、4=AOI。
        /// </summary>
        /// <param name="checkCode">Check1/Check2 的整数返回码。</param>
        /// <returns>风险等级。</returns>
        public static RiskLevel FromCheckCode(int checkCode)
        {
            if (checkCode == 2) return RiskLevel.High;
            if (checkCode == 3) return RiskLevel.Low;
            if (checkCode == 1) return RiskLevel.Photo;
            if (checkCode == 4) return RiskLevel.Aoi;
            return RiskLevel.None;
        }

        /// <summary>风险等级 → 中文说明（日志/界面用）。</summary>
        /// <param name="level">风险等级。</param>
        /// <returns>中文文本。</returns>
        public static string ToChineseText(RiskLevel level)
        {
            if (level == RiskLevel.Photo) return "NG1 前检或工单核验异常";
            if (level == RiskLevel.Aoi) return "NG4 AOI不良";
            if (level == RiskLevel.High) return "NG2 高风险(不可复测)";
            if (level == RiskLevel.Low) return "NG3 低风险(可复测)";
            return "合格";
        }

        /// <summary>是否为高风险（NG2）。语义糖，便于阅读判定分支。</summary>
        /// <param name="level">风险等级。</param>
        /// <returns>高风险返回 true。</returns>
        public static bool IsHigh(RiskLevel level)
        {
            return level == RiskLevel.High;
        }
    }
}
