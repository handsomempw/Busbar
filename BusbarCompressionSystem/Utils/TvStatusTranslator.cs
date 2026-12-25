using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// 耐压测试状态翻译器。
    /// 将 AT9620 返回的英文结束态 Code 转为中文 Display；运行时映射表的 Key 同时作为上位机/仪器侧
    /// 「可信结束态」码表，与过程态（Ramp Up 等）无关。
    /// </summary>
    public static class TvStatusTranslator
    {
        private static readonly Dictionary<string, string> DefaultMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "PASS", "测试合格" },
            { "SHORT", "短路保护" },
            { "ARC", "电弧保护" },
            { "GFI", "触电短路" },
            { "BREAKDOWN", "击穿保护" },
            { "ERROR", "功放板错误" },
            { "OV", "过压保护" },
            { "UPPER", "超出上限" },
            { "HI-LIMIT", "超上限" },
            { "LO-LIMIT", "超下限" },
            { "LOWER", "低于下限" },
            { "RISELOW", "缓升上限报警" }
        };

        private static Dictionary<string, string> _runtimeMappings = new Dictionary<string, string>(DefaultMappings, StringComparer.OrdinalIgnoreCase);

        static TvStatusTranslator()
        {
            Reload(null);
        }

        /// <summary>
        /// 将同一条工单或点检记录的耐压证据交给 CHECK。优先使用采信原码，避免中文重名或改名改变分流。
        /// 历史记录和测前异常沿用 TVInfo。原码已退出码表时按通信异常处理，供现场核查配置。
        /// </summary>
        /// <param name="input">含显示文本、仪器合格标志和电压的本轮判定输入。</param>
        /// <param name="terminalStatus">本轮 ACW/DCW 采信原码，旧库、测前失败及通信异常为空。</param>
        public static void ApplyTerminalEvidence(ref NgJudgementInput input, string terminalStatus)
        {
            input.HasTerminalStatus = !string.IsNullOrWhiteSpace(terminalStatus);
            input.TvConfiguredRisk = null;
            input.TvFailureName = null;
            if (input.HasTerminalStatus)
            {
                NgStatusRule rule;
                input.TvCommunicationFailure = !NgStatusRuleTable.TryGet(terminalStatus, out rule);
                input.TvFailureCode = rule == null ? NgFailureCodes.CommFail : rule.FailureCode;
                input.TvFailureName = rule?.Display;
                if (rule != null && rule.Risk != RiskLevel.None) input.TvConfiguredRisk = rule.Risk;
                return;
            }

            input.TvCommunicationFailure = IsCommunicationFailure(input.TvInfo);
            input.TvFailureCode = ResolveFailureCode(input.TvInfo);
            NgStatusRule stored;
            string text = RemoveTestModePrefix(input.TvInfo)?.Trim();
            if (!string.IsNullOrEmpty(text) && NgStatusRuleTable.TryGetStoredStatus(text, out stored)
                && string.Equals(input.TvFailureCode, stored.FailureCode, StringComparison.OrdinalIgnoreCase))
            {
                input.TvFailureName = stored.Display;
                if (stored.Risk != RiskLevel.None) input.TvConfiguredRisk = stored.Risk;
            }
        }

        public static IReadOnlyDictionary<string, string> Defaults => DefaultMappings;

        /// <summary>
        /// 用配置项重建运行时映射。默认码表始终作为底线保留；同名 Code 覆盖显示名和显式业务属性，
        /// 新增 Code 同时进入翻译表与可信结束态码表（供 AT9620 监控收工与落库判定共用）。
        /// 同时刷新 <see cref="NgStatusRuleTable"/>（仪器码 → FailureCode/风险等级）。
        /// </summary>
        /// <param name="mappings">
        /// 来自 <c>耐压状态映射.xml</c> 的 Code/Display/RiskLevel/FailureCode；允许为 null，此时仅恢复默认映射。
        /// </param>
        public static void Reload(IEnumerable<TvStatusMapping> mappings)
        {
            var map = new Dictionary<string, string>(DefaultMappings, StringComparer.OrdinalIgnoreCase);
            var rules = new List<NgStatusRule>();

            // 保留内置结束码，兼容仅提供中文显示名的历史 XML。
            foreach (KeyValuePair<string, string> kv in DefaultMappings)
                rules.Add(NgStatusRuleTable.Merge(kv.Key, kv.Value, null, null));

            // 2) 配置文件覆盖/新增
            if (mappings != null)
            {
                var overridden = new Dictionary<string, NgStatusRule>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in mappings.Where(m => !string.IsNullOrWhiteSpace(m?.Code) && !string.IsNullOrWhiteSpace(m.Display)))
                {
                    string code = item.Code.Trim();
                    map[code] = item.Display.Trim();
                    overridden[code] = NgStatusRuleTable.Merge(code, item.Display, item.RiskLevel, item.FailureCode);
                }

                // 用配置规则替换同名基线规则
                for (int i = 0; i < rules.Count; i++)
                {
                    NgStatusRule hit;
                    if (overridden.TryGetValue(rules[i].Code, out hit)) rules[i] = hit;
                }

                // 配置里的新增码
                foreach (var pair in overridden)
                    if (!rules.Exists(r => string.Equals(r.Code, pair.Key, StringComparison.OrdinalIgnoreCase)))
                        rules.Add(pair.Value);
            }

            _runtimeMappings = map;
            NgStatusRuleTable.Reload(rules);
        }

        /// <summary>
        /// 当前运行时映射表中的全部状态原文 Code。
        /// 主程序加载映射后交给 <see cref="AT9620.AT9620.ConfigureKnownTerminalStatuses"/>，
        /// 使仪器 Fetch 收工白名单与界面翻译同源。
        /// </summary>
        /// <returns>可信结束态 Code 集合（含默认码与配置新增码）；顺序不保证。</returns>
        public static IReadOnlyCollection<string> GetTrustedTerminalCodes()
        {
            return _runtimeMappings.Keys.ToArray();
        }

        /// <summary>
        /// 测试模式前缀常量
        /// </summary>
        public const string ACW_PREFIX = "[ACW]";
        public const string DCW_PREFIX = "[DCW]";

        /// <summary>
        /// 耐压仪给出「已测但结果不可信」的固定状态（如结束态 3 次不一致、Fetch 重试用尽）。
        /// 语义（客户决策 2-b）：产品<b>已经测过</b>，只是结果不可信 → <b>NG2 高风险、永久不可复测</b>。
        /// 注意与 <see cref="ParameterDownloadFailureStatus"/> / <see cref="ParameterReadbackFailureStatus"/> 区分：
        /// 那两个是"产品尚未测试" → NG3 可复测。判断顺序见 <see cref="ResolveFailureCode"/>。
        /// </summary>
        public const string CommunicationFailureStatus = "通信异常";

        /// <summary>
        /// AT9620 测试超时专用状态标记（不带 [ACW]/[DCW] 前缀）。
        /// 属于上位机诊断结论，不是仪器可信结束态，严禁加入 <see cref="DefaultMappings"/> 或耐压状态映射 XML。
        /// 标准线按模式前缀分别映射为 <see cref="NgFailureCodes.TvAcwTimeout"/> / <see cref="NgFailureCodes.TvDcwTimeout"/>。
        /// </summary>
        public const string TestTimeoutStatus = "测试超时未完成";

        /// <summary>判断 TVInfo 是否为 ACW/DCW 测试超时标记（可带模式前缀）。</summary>
        public static bool IsTestTimeoutEvidence(string status)
        {
            string text = RemoveTestModePrefix(status)?.Trim() ?? string.Empty;
            return string.Equals(text, TestTimeoutStatus, StringComparison.Ordinal);
        }

        /// <summary>
        /// 参数下发失败时写入 SQLite 的固定状态标记。
        /// 与 <see cref="CommunicationFailureStatus"/> 严格区分：参数下发失败时产品<b>尚未测试</b> → 低风险可复测（NG3），
        /// 而通讯异常时产品<b>已测但结果不可信</b> → 高风险不可复测（NG2）。二者绝不能共用同一个 marker。
        /// </summary>
        public const string ParameterDownloadFailureStatus = "参数下发失败";

        /// <summary>
        /// 参数回读失败时写入 SQLite 的固定状态标记（同属"产品尚未测试"→ NG3）。
        /// </summary>
        public const string ParameterReadbackFailureStatus = "参数回读失败";

        /// <summary>
        /// Start() 入口连接失败 / 仪器实例为空的专用 TVInfo 标记（不带 ACW/DCW 前缀）。
        /// 启动指令未发出、代码可证未加压，标准线归 NG3 可复测，与 <see cref="CommunicationFailureStatus"/> 明确区分。
        /// </summary>
        public const string NoPressureConnectFailureStatus = "未加压可复测-仪器连接失败";

        /// <summary>判断 TVInfo 是否为「未加压可复测-仪器连接失败」标记（可带模式前缀）。</summary>
        public static bool IsNoPressureConnectFailureEvidence(string status)
        {
            string text = RemoveTestModePrefix(status)?.Trim() ?? string.Empty;
            return string.Equals(text, NoPressureConnectFailureStatus, StringComparison.Ordinal);
        }

        /// <summary>A 类（绕开耐压、本轮无电测）的 TVInfo 归档标记前缀，不是仪器状态。</summary>
        public const string NotTestedMarkerPrefix = "[NOTESTED]";

        /// <summary>B 类（耐压入口复测拦截、本轮无电测）的 TVInfo 归档标记前缀，不是仪器状态。</summary>
        public const string RetestLimitNotTestedMarkerPrefix = "[RETEST_LIMIT]";

        /// <summary>「仪器真测过但结果落库异常」的 TVInfo 归档标记前缀，属于高风险证据（NG2）。</summary>
        public const string TvResultLostMarkerPrefix = "[TV_RESULT_LOST]";

        /// <summary>判断 TVInfo 是否为「电测结果落库异常」高风险证据标记。</summary>
        public static bool IsTvResultLostEvidence(string status)
        {
            string text = status?.Trim() ?? string.Empty;
            return text.StartsWith(TvResultLostMarkerPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断 TVInfo 是否为「本轮无电测证据」归档标记。
        /// 这类标记仅用于 MES/本地归档分类，不携带仪器结束态，不能被兜底判成 COMM_FAIL 通信异常。
        /// </summary>
        /// <param name="status">SQLite 或内存中的 TVInfo 文本。</param>
        /// <returns>命中未电测标记时返回 true。</returns>
        public static bool IsNotTestedEvidence(string status)
        {
            string text = status?.Trim() ?? string.Empty;
            return text.StartsWith(NotTestedMarkerPrefix, StringComparison.OrdinalIgnoreCase)
                || text.StartsWith(RetestLimitNotTestedMarkerPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断状态是否代表耐压真实通讯异常（产品已测但结果不可信 → 高风险）。
        /// ACW/DCW 模式前缀允许存在；普通仪器结束态不命中该规则。
        /// <b>参数下发/回读失败不是通讯异常</b>：它们使用独立标记（见 <see cref="ParameterDownloadFailureStatus"/>），
        /// 不会被本方法命中；若有人把参数失败写成「通信异常：参数下发失败」，就会被误判为 NG2。
        /// </summary>
        /// <param name="status">SQLite 或内存中的耐压状态文本，可带 ACW/DCW 模式前缀。</param>
        /// <returns>状态表示"已测但结果不可信"时返回 true。</returns>
        public static bool IsCommunicationFailure(string status)
        {
            if (IsNotTestedEvidence(status) || IsTvResultLostEvidence(status)
                || IsTestTimeoutEvidence(status) || IsNoPressureConnectFailureEvidence(status)) return false;
            string text = RemoveTestModePrefix(status)?.Trim() ?? string.Empty;
            return text.StartsWith(CommunicationFailureStatus, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断耐压状态是否属于当前映射表中的可信结束码。
        /// 与 AT9620 监控收工白名单同源：命中则按仪器结论落库/翻译；未命中则上层可记为通信异常。
        /// </summary>
        /// <param name="status">SQLite 或内存中的耐压状态文本，可带 ACW/DCW 模式前缀。</param>
        /// <returns>去除模式前缀后的状态属于运行时映射 Code 时返回 true。</returns>
        public static bool IsTrustedTerminalStatus(string status)
        {
            string text = RemoveTestModePrefix(status)?.Trim() ?? string.Empty;
            return !string.IsNullOrEmpty(text) && _runtimeMappings.ContainsKey(text);
        }

        public static string Translate(string rawStatus)
        {
            if (string.IsNullOrWhiteSpace(rawStatus))
            {
                return rawStatus;
            }

            return _runtimeMappings.TryGetValue(rawStatus.Trim(), out var display)
                ? display
                : rawStatus;
        }

        /// <summary>
        /// 带测试模式前缀的翻译方法
        /// 先提取前缀（如[ACW]或[DCW]），翻译状态码后再拼接前缀
        /// </summary>
        /// <param name="rawStatus">原始状态（可能带前缀）</param>
        /// <returns>翻译后的状态（保留前缀）</returns>
        public static string TranslateWithPrefix(string rawStatus)
        {
            if (string.IsNullOrWhiteSpace(rawStatus))
            {
                return rawStatus;
            }

            string prefix = string.Empty;
            string statusCode = rawStatus.Trim();

            // 提取前缀
            if (statusCode.StartsWith(ACW_PREFIX))
            {
                prefix = ACW_PREFIX;
                statusCode = statusCode.Substring(ACW_PREFIX.Length);
            }
            else if (statusCode.StartsWith(DCW_PREFIX))
            {
                prefix = DCW_PREFIX;
                statusCode = statusCode.Substring(DCW_PREFIX.Length);
            }

            // 翻译状态码
            string translated = Translate(statusCode);

            // 拼接前缀和翻译结果
            return prefix + translated;
        }

        /// <summary>
        /// 为状态添加测试模式前缀
        /// </summary>
        /// <param name="status">原始状态</param>
        /// <param name="isACW">是否为ACW模式（false则为DCW）</param>
        /// <returns>带前缀的状态</returns>
        public static string AddTestModePrefix(string status, bool isACW)
        {
            if (string.IsNullOrWhiteSpace(status))
            {
                return status;
            }

            // 如果已有前缀则不重复添加
            if (status.StartsWith(ACW_PREFIX) || status.StartsWith(DCW_PREFIX))
            {
                return status;
            }

            return (isACW ? ACW_PREFIX : DCW_PREFIX) + status;
        }

        /// <summary>
        /// 从状态中提取测试模式
        /// </summary>
        /// <param name="status">带前缀的状态</param>
        /// <returns>"ACW"、"DCW"或空字符串（无前缀）</returns>
        public static string ExtractTestMode(string status)
        {
            if (string.IsNullOrWhiteSpace(status))
            {
                return string.Empty;
            }

            if (status.StartsWith(ACW_PREFIX))
            {
                return "ACW";
            }
            else if (status.StartsWith(DCW_PREFIX))
            {
                return "DCW";
            }

            return string.Empty;
        }

        /// <summary>
        /// 从状态中移除测试模式前缀，获取纯状态码
        /// </summary>
        /// <param name="status">带前缀的状态</param>
        /// <returns>不带前缀的状态</returns>
        public static string RemoveTestModePrefix(string status)
        {
            if (string.IsNullOrWhiteSpace(status))
            {
                return status;
            }

            if (status.StartsWith(ACW_PREFIX))
            {
                return status.Substring(ACW_PREFIX.Length);
            }
            else if (status.StartsWith(DCW_PREFIX))
            {
                return status.Substring(DCW_PREFIX.Length);
            }

            return status;
        }

        /// <summary>
        /// TVInfo（可带 [ACW]/[DCW] 前缀）→ 风险等级，并告知该等级是否为 <c>耐压状态映射.xml</c> 显式配置。
        /// <para>
        /// risk 为有效等级，configured 标识显式配置或合格态。缺少有效配置时仍按仪器基线分级。
        /// </para>
        /// 语义：
        /// <list type="bullet">
        /// <item>空文本 → 返回 false（无结论，configured=false）；</item>
        /// <item>通信异常 / 不在可信码表 → 返回 true 且 risk=High，configured=false（交固定码表兜底，仍为 NG2）；</item>
        /// <item>命中码表 → 返回 true，risk=规则等级，configured=该码是否显式配了 RiskLevel。</item>
        /// </list>
        /// </summary>
        /// <param name="tvInfo">落库/内存中的耐压状态原文，可带 [ACW]/[DCW] 前缀。</param>
        /// <param name="risk">解析出的风险等级。</param>
        /// <param name="configured">该等级是否来自 xml 的显式 RiskLevel 配置。</param>
        /// <returns>给出了可用等级时返回 true。</returns>
        public static bool TryResolveRiskLevel(string tvInfo, out RiskLevel risk, out bool configured)
        {
            risk = RiskLevel.None;
            configured = false;

            if (IsNotTestedEvidence(tvInfo)) return false;
            if (IsTvResultLostEvidence(tvInfo))
            {
                risk = RiskLevel.High;
                configured = true;
                return true;
            }
            if (IsTestTimeoutEvidence(tvInfo))
            {
                risk = RiskLevel.High;
                configured = true;
                return true;
            }
            if (IsNoPressureConnectFailureEvidence(tvInfo))
            {
                risk = RiskLevel.Low;
                configured = true;
                return true;
            }

            string text = RemoveTestModePrefix(tvInfo)?.Trim() ?? string.Empty;
            if (text.Length == 0) return false;

            // 通信异常与未知码：给出"高风险"这个安全值，但标记为"非显式配置"，不允许覆盖固定码表
            if (IsCommunicationFailure(tvInfo))
            {
                risk = RiskLevel.High;
                return true;
            }

            NgStatusRule rule;
            if (!NgStatusRuleTable.TryGetStoredStatus(text, out rule))
            {
                risk = RiskLevel.High;          // 不在可信码表 → 通信异常口径
                return true;
            }

            risk = rule.Risk;
            configured = rule.RiskConfigured;
            return true;
        }

        /// <summary>
        /// TVInfo → FailureCode。PASS/空文本 → null；参数下发/回读失败 → PARAM_*；通信异常/未知码 → COMM_FAIL。
        /// 例："[ACW]BREAKDOWN" → TV_BREAKDOWN；"[IR] NG" 不在码表 → COMM_FAIL（IR 只有两点制，无法细分）。
        /// <para>
        /// <b>判断顺序有意义：</b>"参数下发失败 / 参数回读失败"必须在 <see cref="IsCommunicationFailure"/> 之前匹配。
        /// 二者同属"没有形成有效耐压结果"，但客户口径相反（参数类=产品未测→NG3；通讯类=产品已测→NG2），
        /// 顺序写反会把可重测产品判成永久报废。
        /// </para>
        /// 兼容旧库历史行：历史行写的是"[ACW]通信异常：参数下发失败"（带通讯前缀），仍会按通讯异常判 NG2 —— 不回溯历史数据。
        /// </summary>
        /// <param name="tvInfo">落库/内存中的耐压状态原文。</param>
        /// <returns>不良项目代码；合格返回 null。</returns>
        public static string ResolveFailureCode(string tvInfo)
        {
            if (IsNotTestedEvidence(tvInfo)) return null;
            if (IsTvResultLostEvidence(tvInfo)) return NgFailureCodes.TvResultLost;
            string text = RemoveTestModePrefix(tvInfo)?.Trim() ?? string.Empty;
            if (text.Length == 0) return null;

            // ① 参数类失败优先（产品尚未测试）
            if (text.StartsWith(ParameterReadbackFailureStatus, StringComparison.OrdinalIgnoreCase))
                return NgFailureCodes.ParamReadbackFail;
            if (text.StartsWith(ParameterDownloadFailureStatus, StringComparison.OrdinalIgnoreCase))
                return NgFailureCodes.ParamDownloadFail;
            if (IsNoPressureConnectFailureEvidence(tvInfo))
                return NgFailureCodes.NoPressureConnectFail;

            // ①-b ACW/DCW 测试超时未完成（已测但无可信结束态；按行模式前缀分开记码，等级保持 NG2）
            if (IsTestTimeoutEvidence(tvInfo))
            {
                return string.Equals(ExtractTestMode(tvInfo), "ACW", StringComparison.OrdinalIgnoreCase)
                    ? NgFailureCodes.TvAcwTimeout
                    : NgFailureCodes.TvDcwTimeout;
            }

            // ② 真通讯异常 / 未知码（产品已测或结果不可信）
            if (IsCommunicationFailure(tvInfo)) return NgFailureCodes.CommFail;

            NgStatusRule rule;
            if (!NgStatusRuleTable.TryGetStoredStatus(text, out rule)) return NgFailureCodes.CommFail;
            if (rule.Risk == RiskLevel.None) return null;      // PASS
            return rule.FailureCode;
        }

        /// <summary>
        /// 从独立 XML 加载状态映射。
        /// 文件中每个 Map 的 Code 既是显示翻译键，也是可信结束态码；现场增加仪器新结束码时须同时写 Code 与 Display。
        /// 文件格式：
        /// &lt;StatusMappings&gt;
        ///   &lt;Map Code="PASS" Display="测试合格" /&gt;
        ///   &lt;Map Code="SHORT" Display="短路保护" /&gt;
        /// &lt;/StatusMappings&gt;
        /// </summary>
        /// <param name="xmlFilePath">配置目录下「耐压状态映射.xml」的完整路径。</param>
        /// <param name="errorMessage">加载失败时返回原因，成功时可包含缺省等级与实际采用等级的提示。</param>
        /// <returns>成功解析并 Reload 时返回 true；文件缺失或 XML 异常时返回 false。</returns>
        public static bool LoadFromXml(string xmlFilePath, out string errorMessage)
        {
            errorMessage = string.Empty;

            try
            {
                if (!File.Exists(xmlFilePath))
                {
                    errorMessage = $"配置文件不存在: {xmlFilePath}";
                    return false;
                }

                var xdoc = XDocument.Load(xmlFilePath);
                var mappings = xdoc.Root
                    .Elements("Map")
                    .Where(e => e.Attribute("Code") != null && e.Attribute("Display") != null)
                    .Select(e => new TvStatusMapping
                    {
                        Code = e.Attribute("Code").Value,
                        Display = e.Attribute("Display").Value,
                        // 两个可选属性；老 xml 没有这两行时返回 null，仍按原逻辑工作（向后兼容）
                        RiskLevel = e.Attribute("RiskLevel") != null ? e.Attribute("RiskLevel").Value : null,
                        FailureCode = e.Attribute("FailureCode") != null ? e.Attribute("FailureCode").Value : null
                    })
                    .ToList();

                Reload(mappings);

                // 把缺省配置的风险一次性输出给调用方日志（不做启动自检，只做运行期提示）
                var warns = new List<string>();
                foreach (TvStatusMapping m in mappings)
                {
                    string warn;
                    NgStatusRuleTable.GetEffective(m.Code, out warn);
                    if (!string.IsNullOrEmpty(warn)) warns.Add(warn);
                }
                if (warns.Count > 0)
                    errorMessage = string.Join("；", warns.ToArray());   // 成功返回 true，但 errorMessage 带告警，调用方照样打印

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"加载配置文件失败: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 保存默认映射到XML配置文件
        /// </summary>
        /// <param name="xmlFilePath">XML配置文件路径</param>
        /// <param name="errorMessage">保存失败时的错误信息</param>
        /// <returns>是否成功保存</returns>
        public static bool SaveDefaultXml(string xmlFilePath, out string errorMessage)
        {
            errorMessage = string.Empty;

            try
            {
                var dir = Path.GetDirectoryName(xmlFilePath);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var xdoc = new XDocument(
                    new XDeclaration("1.0", "utf-8", null),
                    new XComment(" 耐压测试状态映射配置 "),
                    new XComment(" 格式: <Map Code=\"状态代码\" Display=\"中文描述\" RiskLevel=NG2 或 NG3 FailureCode=\"不良项目代码\" /> "),
                    new XComment(" Code 同时作为仪器可信结束态白名单；新增现场结束码（如 HI-LIMIT、LO-LIMIT）须写入 Code "),
                    new XComment(" RiskLevel 可选。NG2=高风险不可复测；NG3=低风险可复测；缺省或非法值按内置仪器规则，未知扩展项无业务映射时按 NG2 "),
                    new XComment(" FailureCode 可选。缺省采用内置项目，扩展码派生 TV_<CODE>；PASS 固定合格 "),
                    new XComment(" 修改后需重启软件生效；同名 Code 覆盖中文，默认码表不会因删行而消失 "),
                    new XElement("StatusMappings",
                        NgStatusRuleTable.BuildDefaultRules(DefaultMappings).Select(kv =>
                            new XElement("Map",
                                new XAttribute("Code", kv.Code),
                                new XAttribute("Display", kv.Display),
                                new XAttribute("RiskLevel", NgRiskLevel.ToDbText(kv.Risk) ?? string.Empty),
                                new XAttribute("FailureCode", kv.FailureCode ?? string.Empty)
                            )
                        )
                    )
                );

                using (var writer = new StreamWriter(xmlFilePath, false, Encoding.UTF8))
                {
                    xdoc.Save(writer);
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"保存配置文件失败: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// 耐压测试状态映射配置项
    /// </summary>
    public class TvStatusMapping
    {
        /// <summary>仪器结束码原文，同时作为可信结束态白名单。</summary>
        public string Code { get; set; }

        /// <summary>中文描述。</summary>
        public string Display { get; set; }

        /// <summary>可选。NG2 / NG3；空表示该结束态不是不良（如 PASS），或未配置（沿用仪器基线）。</summary>
        public string RiskLevel { get; set; }

        /// <summary>可选。不良项目代码；空表示使用派生码 TV_&lt;CODE&gt;。</summary>
        public string FailureCode { get; set; }
    }
}

