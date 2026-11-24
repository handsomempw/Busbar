using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Serialization;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// MES 电测工艺参数字段映射配置。配置名称按现场优先级排列，未命中时继续使用软件内置字段名。
    /// </summary>
    [XmlRoot("电测工艺参数字段映射")]
    public class ElectricalParameterMappingConfiguration
    {
        /// <summary>供现场维护人员查看的匹配顺序及配置生效方式；该文字不参与工艺匹配。</summary>
        [XmlElement("维护说明")]
        public string Description { get; set; } = "Key为程序业务字段，请保留；名称按顺序优先匹配，可添加现场MES字段名称。未命中时使用内置名称。ContainsAll为包含匹配，条件和Exclude排除词以|分隔。修改后重启软件生效。";

        /// <summary>MES 参数字段映射列表；每个 Key 对应一个稳定的程序业务字段。</summary>
        [XmlElement("字段")]
        public List<ElectricalParameterFieldMapping> Fields { get; set; } = new List<ElectricalParameterFieldMapping>();

        /// <summary>
        /// 创建包含当前 MES 字段名的初始配置。该配置同时作为缺项回退值，确保已发布工艺继续按原字段读取。
        /// </summary>
        /// <returns>包含 ACW、DCW、IR、测试模式和测试次数字段的默认映射配置。</returns>
        public static ElectricalParameterMappingConfiguration CreateDefault()
        {
            return new ElectricalParameterMappingConfiguration
            {
                Fields = new List<ElectricalParameterFieldMapping>
                {
                    Exact("TestMode", "测试模式"),
                    Exact("ACW.Voltage", "测试电压"),
                    Exact("ACW.RiseTime", "上升时间"),
                    Exact("ACW.TestTime", "测试时间"),
                    Exact("ACW.FallTime", "下降时间"),
                    Exact("ACW.CurrentHigh", "测试电流"),
                    Exact("ACW.CurrentLow", "充电电流下限"),
                    Exact("ACW.Frequency", "测试频率"),
                    Exact("ACW.PressureMax", "极壳压力上限"),
                    Exact("ACW.PressureMin", "极壳压力下限"),
                    Exact("ACW.Pressure", "极壳压力"),
                    Exact("DCW.Voltage", "直流测试电压"),
                    Exact("DCW.RiseTime", "直流上升时间"),
                    Exact("DCW.TestTime", "直流测试时间"),
                    Exact("DCW.FallTime", "直流下降时间"),
                    Exact("DCW.CurrentHigh", "直流测试电流"),
                    Exact("DCW.CurrentLow", "直流充电电流下限"),
                    Exact("DCW.Pressure", "直流极壳压力"),
                    Exact("DCW.PressureMax", "直流极壳压力上限"),
                    Exact("DCW.PressureMin", "直流极壳压力下限"),
                    ExactAndContains("IR.Voltage", new[] { "IR测试电压" }, new[] { "IR", "测试电压" }, "下限", "上限"),
                    ExactAndContains("IR.TestTime", new[] { "IR测试时间" }, new[] { "IR", "测试时间" }),
                    ExactAndContains("IR.ResistanceLow", new[] { "IR下限", "IR电阻下限" }, new[] { "IR", "电阻", "下限" }, "电压"),
                    ExactAndContains("IR.ResistanceHigh", new[] { "IR上限", "IR电阻上限" }, new[] { "IR", "电阻", "上限" }, "电压"),
                    ExactAndContains("IR.VoltageLow", new[] { "IR测试电压下限" }, new[] { "IR", "电压下限" }),
                    ExactAndContains("IR.VoltageHigh", new[] { "IR测试电压上限" }, new[] { "IR", "电压上限" }),
                    Exact("RetestCount", "测试次数")
                }
            };
        }

        private static ElectricalParameterFieldMapping Exact(string key, params string[] names)
        {
            return new ElectricalParameterFieldMapping
            {
                Key = key,
                Names = names.Select(name => new ElectricalParameterNameMapping { Value = name }).ToList()
            };
        }

        private static ElectricalParameterFieldMapping ExactAndContains(string key, string[] names, string[] terms, params string[] excludes)
        {
            ElectricalParameterFieldMapping field = Exact(key, names);
            field.Names.Add(new ElectricalParameterNameMapping
            {
                Match = "ContainsAll",
                Value = string.Join("|", terms),
                Exclude = string.Join("|", excludes)
            });
            return field;
        }
    }

    /// <summary>一个业务字段对应的现场 MES 字段候选项，按 XML 中的顺序优先匹配。</summary>
    public class ElectricalParameterFieldMapping
    {
        /// <summary>程序稳定业务键，例如 ACW.PressureMax 或 IR.Voltage。</summary>
        [XmlAttribute("Key")]
        public string Key { get; set; }

        /// <summary>按现场优先级排列的 MES 名称、包含条件及排除条件。</summary>
        [XmlElement("名称")]
        public List<ElectricalParameterNameMapping> Names { get; set; } = new List<ElectricalParameterNameMapping>();
    }

    /// <summary>MES 参数名称规则；默认 Exact，ContainsAll 用于保留 IR 参数既有版本兼容匹配。</summary>
    public class ElectricalParameterNameMapping
    {
        /// <summary>Exact 或 ContainsAll；省略时按完整字段名匹配。</summary>
        [XmlAttribute("Match")]
        public string Match { get; set; }

        /// <summary>ContainsAll 规则中的排除词，以竖线分隔。</summary>
        [XmlAttribute("Exclude")]
        public string Exclude { get; set; }

        /// <summary>MES 完整字段名，或 ContainsAll 规则中以竖线分隔的必含词。</summary>
        [XmlText]
        public string Value { get; set; }
    }

    /// <summary>
    /// 将 MES 返回的参数名称解析为稳定业务字段。XML 候选优先，内置候选兜底；同字段多名命中时保留优先级最高的 MES 字段。
    /// </summary>
    public static class ElectricalParameterMapper
    {
        private sealed class MatchRule
        {
            public string Mode { get; set; }
            public string[] Terms { get; set; }
            public string[] Excludes { get; set; }
        }

        private static readonly Dictionary<string, List<MatchRule>> DefaultRules = BuildRules(
            ElectricalParameterMappingConfiguration.CreateDefault(), null);

        private static Dictionary<string, List<MatchRule>> _configuredRules = new Dictionary<string, List<MatchRule>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 应用启动时载入的现场配置。未提供的业务键继续使用内置名称，避免配置文件删减导致既有 MES 工艺无法读取。
        /// </summary>
        /// <param name="configuration">从电测工艺参数字段映射 XML 反序列化的配置对象。</param>
        /// <param name="log">主程序日志入口，用于报告空映射、未知匹配方式和配置重复项。</param>
        public static void Reload(ElectricalParameterMappingConfiguration configuration, Action<string> log)
        {
            Dictionary<string, List<MatchRule>> configuredRules = BuildRules(configuration, log);
            foreach (string key in configuredRules.Keys.Where(key => !DefaultRules.ContainsKey(key)))
            {
                log?.Invoke($"[参数字段映射] 未知业务 Key={key}，请核对 XML 字段键");
            }
            _configuredRules = configuredRules;
        }

        /// <summary>
        /// 按业务键从 MES 返回项中选择优先级最高的字段名，并报告同一业务键的多字段命中。
        /// 参数值本身不在此转换，单位和数值校验继续由现有工艺下发流程负责。
        /// </summary>
        /// <typeparam name="T">MES 参数记录类型。</typeparam>
        /// <param name="parameters">MES 返回的原始工艺参数。</param>
        /// <param name="key">软件内部稳定业务键。</param>
        /// <param name="nameSelector">从 MES 参数记录提取 ParameterName 的函数。</param>
        /// <param name="log">日志入口，用于指出多名称命中或重复参数记录。</param>
        /// <returns>匹配到的全部同名参数记录；没有候选命中时返回空集合。</returns>
        public static List<T> FindMatches<T>(
            IEnumerable<T> parameters,
            string key,
            Func<T, string> nameSelector,
            Action<string> log) where T : class
        {
            if (parameters == null || nameSelector == null || string.IsNullOrWhiteSpace(key))
            {
                return new List<T>();
            }

            List<T> records = parameters.Where(item => item != null).ToList();
            List<MatchRule> rules = new List<MatchRule>();
            List<MatchRule> configured;
            if (_configuredRules.TryGetValue(key, out configured))
            {
                rules.AddRange(configured);
            }

            List<MatchRule> defaults;
            if (DefaultRules.TryGetValue(key, out defaults))
            {
                rules.AddRange(defaults);
            }

            var matchedNames = new List<string>();
            foreach (MatchRule rule in rules)
            {
                foreach (T record in records)
                {
                    string name = nameSelector(record)?.Trim();
                    if (!string.IsNullOrWhiteSpace(name) && Matches(rule, name)
                        && !matchedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        matchedNames.Add(name);
                    }
                }
            }

            if (matchedNames.Count == 0)
            {
                return new List<T>();
            }

            if (matchedNames.Count > 1)
            {
                log?.Invoke($"[参数字段映射] 业务字段 {key} 同时命中多个 MES 字段 [{string.Join(", ", matchedNames)}]，采用优先级最高的“{matchedNames[0]}”");
            }

            List<T> matches = records
                .Where(record => string.Equals(nameSelector(record)?.Trim(), matchedNames[0], StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count > 1)
            {
                log?.Invoke($"[参数字段映射] MES 字段“{matchedNames[0]}”返回 {matches.Count} 条记录，按首条记录继续处理");
            }

            return matches;
        }

        private static Dictionary<string, List<MatchRule>> BuildRules(
            ElectricalParameterMappingConfiguration configuration,
            Action<string> log)
        {
            var result = new Dictionary<string, List<MatchRule>>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<ElectricalParameterFieldMapping> fields = configuration == null || configuration.Fields == null
                ? Enumerable.Empty<ElectricalParameterFieldMapping>()
                : configuration.Fields;
            foreach (ElectricalParameterFieldMapping field in fields)
            {
                if (field == null || string.IsNullOrWhiteSpace(field.Key))
                {
                    log?.Invoke("[参数字段映射] 忽略缺少 Key 的映射项");
                    continue;
                }

                List<MatchRule> rules;
                if (!result.TryGetValue(field.Key.Trim(), out rules))
                {
                    rules = new List<MatchRule>();
                    result[field.Key.Trim()] = rules;
                }
                else
                {
                    log?.Invoke($"[参数字段映射] Key={field.Key.Trim()} 出现多次，候选名称按 XML 顺序合并");
                }

                foreach (ElectricalParameterNameMapping name in field.Names ?? new List<ElectricalParameterNameMapping>())
                {
                    if (name == null || string.IsNullOrWhiteSpace(name.Value))
                    {
                        continue;
                    }

                    string mode = string.IsNullOrWhiteSpace(name.Match) ? "Exact" : name.Match.Trim();
                    if (!string.Equals(mode, "Exact", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(mode, "ContainsAll", StringComparison.OrdinalIgnoreCase))
                    {
                        log?.Invoke($"[参数字段映射] Key={field.Key.Trim()} 忽略未知 Match={mode}");
                        continue;
                    }

                    string[] terms = SplitTerms(name.Value);
                    if (terms.Length == 0 || (string.Equals(mode, "ContainsAll", StringComparison.OrdinalIgnoreCase) && terms.Length < 2))
                    {
                        log?.Invoke($"[参数字段映射] Key={field.Key.Trim()} 的名称规则无效：{name.Value}");
                        continue;
                    }

                    rules.Add(new MatchRule
                    {
                        Mode = mode,
                        Terms = terms,
                        Excludes = SplitTerms(name.Exclude)
                    });
                }
            }

            return result;
        }

        private static string[] SplitTerms(string value)
        {
            return (value ?? string.Empty)
                .Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(term => term.Trim())
                .Where(term => term.Length > 0)
                .ToArray();
        }

        private static bool Matches(MatchRule rule, string name)
        {
            if (string.Equals(rule.Mode, "Exact", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(name, rule.Terms[0], StringComparison.OrdinalIgnoreCase);
            }

            return rule.Terms.All(term => name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                && !rule.Excludes.Any(term => name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}
