using System;
using System.Collections.Generic;
using System.Linq;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>仪器码的有效规则（配置 + 默认值合并后的最终结果）。</summary>
    public sealed class NgStatusRule
    {
        /// <summary>仪器结束码原文（如 BREAKDOWN）。</summary>
        public string Code { get; set; }

        /// <summary>中文描述（如 击穿保护）。</summary>
        public string Display { get; set; }

        /// <summary>风险等级。</summary>
        public RiskLevel Risk { get; set; }

        /// <summary>不良项目代码（如 TV_BREAKDOWN）；合格态为 null。</summary>
        public string FailureCode { get; set; }

        /// <summary>RiskLevel 是否由 XML 显式配置。false = 走了默认值，需要告警。</summary>
        public bool RiskConfigured { get; set; }

        /// <summary>FailureCode 是否由 XML 显式配置。false = 走了派生码 TV_&lt;CODE&gt;。</summary>
        public bool CodeConfigured { get; set; }
    }

    /// <summary>
    /// 仪器结束码规则表。<c>TvStatusTranslator</c> 负责解析 XML，本类负责"配置 + 默认值"的合并与查询。
    /// 内置仪器码按现场基线分级，扩展码可在 XML 明确指定业务项目和等级。
    /// </summary>
    public static class NgStatusRuleTable
    {
        /// <summary>扩展码缺少有效等级且无业务映射时，按高风险隔离并提示维护配置。</summary>
        public const RiskLevel DefaultRisk = RiskLevel.High;

        /// <summary>当前规则表。只在 <see cref="Reload"/> 里整体替换引用，之后只读。</summary>
        private static Dictionary<string, NgStatusRule> _rules =
            new Dictionary<string, NgStatusRule>(StringComparer.OrdinalIgnoreCase);

        /// <summary>已告警过的码，保证同一码只告警一次。</summary>
        private static readonly HashSet<string> _warnedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>整体替换规则表（线程安全的引用替换）。</summary>
        /// <param name="rules">合并后的有效规则集合，允许 null（等价于清空）。</param>
        public static void Reload(IEnumerable<NgStatusRule> rules)
        {
            var map = new Dictionary<string, NgStatusRule>(StringComparer.OrdinalIgnoreCase);
            if (rules != null)
            {
                foreach (NgStatusRule rule in rules)
                {
                    if (rule == null || string.IsNullOrWhiteSpace(rule.Code)) continue;
                    map[rule.Code.Trim()] = rule;
                }
            }
            _rules = map;
        }

        /// <summary>
        /// 兼容仅保存 TVInfo 的工单。先查原码，再按唯一的显示名恢复规则。
        /// 多个仪器码共用显示名时保留未知状态，避免按配置顺序决定产品分流。
        /// </summary>
        /// <param name="text">已去除模式前缀的原码或历史显示名。</param>
        /// <param name="rule">唯一命中的规则，未命中或重名时为空。</param>
        /// <returns>能唯一确定仪器结论时为 true。</returns>
        public static bool TryGetStoredStatus(string text, out NgStatusRule rule)
        {
            rule = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var rules = _rules;
            if (rules.TryGetValue(text, out rule)) return true;
            foreach (var candidate in rules.Values)
            {
                if (!string.Equals(candidate.Display, text, StringComparison.OrdinalIgnoreCase)) continue;
                if (rule != null)
                {
                    rule = null;
                    return false;
                }
                rule = candidate;
            }
            return rule != null;
        }

        /// <summary>按仪器码精确查询规则。</summary>
        /// <param name="instrumentCode">仪器结束码（可带空白，会被 trim）。</param>
        /// <param name="rule">命中的规则；未命中为 null。</param>
        /// <returns>命中返回 true。</returns>
        public static bool TryGet(string instrumentCode, out NgStatusRule rule)
        {
            rule = null;
            string code = (instrumentCode ?? string.Empty).Trim();
            return code.Length > 0 && _rules.TryGetValue(code, out rule);
        }

        /// <summary>当前规则表内的全部码。</summary>
        /// <returns>码集合快照。</returns>
        public static IReadOnlyCollection<string> GetCodes()
        {
            return _rules.Keys.ToArray();
        }

        /// <summary>
        /// 取有效规则。命中返回细则；未命中返回 null（未命中 = 不在可信码表 → 上层判通信异常）。
        /// 命中但未配 RiskLevel 时通过 <paramref name="fallbackWarn"/> 返回一次性告警文案（同码只告警一次）。
        /// </summary>
        /// <param name="instrumentCode">仪器结束码。</param>
        /// <param name="fallbackWarn">缺省配置告警文案；无告警为 null。</param>
        /// <returns>有效规则；未命中为 null。</returns>
        public static NgStatusRule GetEffective(string instrumentCode, out string fallbackWarn)
        {
            fallbackWarn = null;
            NgStatusRule rule;
            if (!TryGet(instrumentCode, out rule)) return null;

            if (!rule.RiskConfigured && rule.Risk != RiskLevel.None)
            {
                lock (_warnedCodes)
                {
                    if (_warnedCodes.Add(rule.Code))
                    {
                        fallbackWarn = string.Format("状态码 {0} 缺少有效 RiskLevel，按 {1} 处理",
                            rule.Code, NgRiskLevel.ToProtocol(rule.Risk));
                    }
                }
            }
            return rule;
        }

        /// <summary>
        /// 把 XML 里读到的 (Code, Display, RiskLevel?, FailureCode?) 合并为有效规则。
        /// 旧版 XML 只有显示名时按原码恢复现场基线。显式等级优先于缺省值。
        /// 已知仪器的分级变更需明确提供 NG2 或 NG3。
        /// </summary>
        /// <param name="code">仪器结束码。</param>
        /// <param name="display">中文描述。</param>
        /// <param name="riskText">XML 中的 RiskLevel 原文，可为 null/空。</param>
        /// <param name="failureCodeText">XML 中的 FailureCode 原文，可为 null/空。</param>
        /// <returns>合并后的有效规则。</returns>
        public static NgStatusRule Merge(string code, string display, string riskText, string failureCodeText)
        {
            string normalizedCode = (code ?? string.Empty).Trim();
            string normalizedFailure = (failureCodeText ?? string.Empty).Trim();

            var rule = new NgStatusRule
            {
                Code = normalizedCode,
                Display = (display ?? string.Empty).Trim(),
                CodeConfigured = normalizedFailure.Length > 0
            };

            if (IsPassCode(normalizedCode))
            {
                rule.Risk = RiskLevel.None;
                rule.RiskConfigured = true;
                return rule;
            }

            string baseline;
            switch (normalizedCode.ToUpperInvariant())
            {
                case "GFI": case "SHORT": baseline = NgFailureCodes.TvShort; break;
                case "UPPER": case "HI-LIMIT": baseline = NgFailureCodes.TvHiLimit; break;
                case "LOWER": case "LO-LIMIT": baseline = NgFailureCodes.TvLoLimit; break;
                case "ERROR": baseline = "TV_AMP_ERROR"; break;
                case "RISELOW": baseline = "TV_RISE_LOW"; break;
                case "ABORT": baseline = NgFailureCodes.TestAbort; break;
                default: baseline = NgFailureCodes.BuildDerivedTvCode(normalizedCode); break;
            }
            rule.FailureCode = rule.CodeConfigured ? normalizedFailure : baseline;
            RiskLevel risk;
            rule.RiskConfigured = NgRiskLevel.TryParseProtocol(riskText, out risk)
                && (risk == RiskLevel.High || risk == RiskLevel.Low);
            if (!rule.RiskConfigured)
            {
                if (baseline == "TV_AMP_ERROR" || baseline == "TV_RISE_LOW") risk = RiskLevel.Low;
                else if (!NgFailureCodes.TryGetRisk(baseline, out risk))
                {
                    if (baseline == "TV_ARC" || baseline == "TV_OV" || !NgFailureCodes.TryGetRisk(rule.FailureCode, out risk))
                        risk = DefaultRisk;
                }
            }
            rule.Risk = risk;
            return rule;
        }

        /// <summary>
        /// 是否为"合格结束态"码。当前只认 PASS（客户基线 xml 中 PASS 的 RiskLevel/FailureCode 均为空）。
        /// </summary>
        /// <param name="code">仪器结束码。</param>
        /// <returns>是合格态码返回 true。</returns>
        private static bool IsPassCode(string code)
        {
            return string.Equals((code ?? string.Empty).Trim(), "PASS", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 构造现场内置规则，旧版 XML 和初次生成配置共用相同的项目与等级。
        /// 供 <c>TvStatusTranslator.Reload</c> 建立"删行不掉码"的底线，也供单测直接用。
        /// </summary>
        /// <param name="defaultMappings">默认 Code/Display 对。</param>
        /// <returns>规则列表。</returns>
        public static IList<NgStatusRule> BuildDefaultRules(IEnumerable<KeyValuePair<string, string>> defaultMappings)
        {
            var list = new List<NgStatusRule>();
            if (defaultMappings == null) return list;
            foreach (KeyValuePair<string, string> kv in defaultMappings)
                list.Add(Merge(kv.Key, kv.Value, null, null));
            return list;
        }
    }
}
