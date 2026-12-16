using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusbarCompressionSystem.Utils;

/// <summary>
/// 「耐压状态映射.xml 的 RiskLevel 是否真的生效」专项冒烟（外部评审稿问题 A 的验收，6+ 条）。
///
/// 为什么单独一个用例集：这一条链路是「XML → TvStatusTranslator.TryResolveRiskLevel → NgFailureClassifier」，
/// 只要任何一环没接上，现场就表现为「明码配了 NG3，产品却被判 NG2 锁死」（ERROR / RISELOW 两只码已实测踩中）。
///
/// 编译方式：4 个判定内核 + TvStatusTranslator.cs + 本文件，全部零依赖，不需要主工程与 WPF。
/// 参数：args[0] = 临时目录；args[1] = 固定测试映射或指定基线 XML 的完整路径。
/// </summary>
internal static class NgXmlRiskLevelSmoke
{
    private static int _passed;
    private static string _tempDir;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    /// <summary>写一份临时 xml 并加载到运行时映射表。</summary>
    private static void LoadXml(string fileName, params string[] mapLines)
    {
        string path = Path.Combine(_tempDir, fileName);
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<StatusMappings>");
        foreach (string line in mapLines) sb.AppendLine("  " + line);
        sb.AppendLine("</StatusMappings>");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

        string error;
        Require(TvStatusTranslator.LoadFromXml(path, out error), "加载 xml 失败：" + path + "，" + error);
    }

    /// <summary>历史 TVInfo 经生产判定入口解析，兼容原码和中文显示名。</summary>
    private static NgJudgement Judge(string tvInfo)
    {
        var input = new NgJudgementInput { TakePhoto1 = true, TvMaxVoltage = 2700, TvInfo = tvInfo };
        TvStatusTranslator.ApplyTerminalEvidence(ref input, null);
        return NgFailureClassifier.Classify(input);
    }

    /// <summary>断言「TVInfo → 期望等级 + 期望代码」。</summary>
    private static void Expect(string caseId, string tvInfo, string expectedCode, RiskLevel expectedRisk)
    {
        NgJudgement j = Judge(tvInfo);
        Require(string.Equals(j.FailureCode, expectedCode, StringComparison.OrdinalIgnoreCase),
            caseId + " 期望 FailureCode=" + expectedCode + "，实际=" + j.FailureCode);
        Require(j.Risk == expectedRisk,
            caseId + " 期望 Risk=" + expectedRisk + "，实际=" + j.Risk + "（FailureCode=" + j.FailureCode + "）");
        _passed++;
    }

    /// <summary>A-1 ~ A-2：现场基线 xml 里 ERROR / RISELOW 必须判 NG3（修复前实测为 NG2）。</summary>
    private static void TestBaselineXml(string baselineXmlPath)
    {
        string error;
        Require(TvStatusTranslator.LoadFromXml(baselineXmlPath, out error), "加载现场基线 xml 失败：" + baselineXmlPath + "，" + error);

        // 旧库保存的是翻译后的状态，按实际写库格式再判一次。
        Expect("D1-LO", TvStatusTranslator.AddTestModePrefix(TvStatusTranslator.Translate("LO-LIMIT"), true), "TV_LO_LIMIT", RiskLevel.Low);
        Expect("D1-SHORT", "[DCW]短路保护", "TV_SHORT", RiskLevel.High);
        Expect("D1-ERROR", "[ACW]功放板错误", "TV_AMP_ERROR", RiskLevel.Low);

        // A-1 功放板错误：xml NG3 / TV_AMP_ERROR，固定码表未收录 → 必须靠配置覆盖成 NG3
        Expect("A-1", "[ACW]ERROR", "TV_AMP_ERROR", RiskLevel.Low);

        // A-0【反向对照】同一份输入但**不带** TvConfiguredRisk（= 修复前的接线）→ 必然是 NG2。
        // 这条专门守"哪天有人把 JudgeCurrentProduct 里那几行删掉，单测还绿"的场景：
        // 若这里不再是 High，说明用例根本没触碰到配置覆盖机制，A-1 的成功就不可信。
        var withoutOverride = new NgJudgementInput
        {
            TakePhoto1 = true,
            TvMaxVoltage = 2700,
            TvResult = false,
            TvInfo = "[ACW]ERROR",
            TvFailureCode = TvStatusTranslator.ResolveFailureCode("[ACW]ERROR")
        };
        NgJudgement beforeFix = NgFailureClassifier.Classify(withoutOverride);
        Require(beforeFix.Risk == RiskLevel.High,
            "A-0 不带配置等级时必须复现修复前的高风险行为（证明 A-1 确实靠覆盖生效），实际=" + beforeFix);
        _passed++;

        // A-2 缓升上限报警：xml NG3 / TV_RISE_LOW
        Expect("A-2", "[ACW]RISELOW", "TV_RISE_LOW", RiskLevel.Low);

        // 基线里本来就对的四只码，防回归
        Expect("A-base1", "[ACW]BREAKDOWN", "TV_BREAKDOWN", RiskLevel.High);
        Expect("A-base2", "[ACW]SHORT", "TV_SHORT", RiskLevel.High);
        Expect("A-base3", "[ACW]GFI", "TV_SHORT", RiskLevel.High);
        Expect("A-base4", "[ACW]LO-LIMIT", "TV_LO_LIMIT", RiskLevel.Low);
        Expect("A-base5", "[ACW]UPPER", "TV_HI_LIMIT", RiskLevel.High);
        Expect("A-base6", "[ACW]ARC", "TV_ARC", RiskLevel.High);
        Expect("A-base7", "[ACW]OV", "TV_OV", RiskLevel.High);

        // PASS 必须仍是合格（不能被 RiskLevel 属性污染）
        NgJudgement pass = Judge("[ACW]PASS");
        Require(!pass.HasFailure && pass.Risk == RiskLevel.None, "基线 PASS 必须判合格，实际=" + pass);
        _passed++;

        // 通讯异常仍为 NG2（与配置无关，走固定码表）
        Expect("A-comm", "[ACW]通信异常：Fetch? 重试用尽", NgFailureCodes.CommFail, RiskLevel.High);
    }

    /// <summary>A-3 ~ A-7：配置真的能改结果 / 旧版 xml 不能反向降级。</summary>
    private static void TestConfigAndLegacy()
    {
        // A-3 把 BREAKDOWN 显式改成 NG3 → 必须变 NG3（证明"可配置"这件事真的生效）
        LoadXml("breakdown_ng3.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" RiskLevel=\"\" FailureCode=\"\" />",
            "<Map Code=\"BREAKDOWN\" Display=\"击穿保护\" RiskLevel=\"NG3\" FailureCode=\"TV_BREAKDOWN\" />");
        Expect("A-3", "[ACW]BREAKDOWN", "TV_BREAKDOWN", RiskLevel.Low);

        // A-4 把 LO-LIMIT 显式改成 NG2 → 必须变 NG2
        LoadXml("lolimit_ng2.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" RiskLevel=\"\" FailureCode=\"\" />",
            "<Map Code=\"LO-LIMIT\" Display=\"超下限\" RiskLevel=\"NG2\" FailureCode=\"TV_LO_LIMIT\" />");
        Expect("A-4", "[ACW]LO-LIMIT", "TV_LO_LIMIT", RiskLevel.High);

        // A-5【最重要：防回归】旧版 xml（12 码全无属性）→ SHORT 必须仍是 NG2，
        //     不能被 NgStatusRuleTable 的"默认低风险"降级成 NG3 放走短路件
        LoadXml("legacy_flavor.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" />",
            "<Map Code=\"SHORT\" Display=\"短路保护\" />",
            "<Map Code=\"BREAKDOWN\" Display=\"击穿保护\" />",
            "<Map Code=\"LO-LIMIT\" Display=\"超下限\" />",
            "<Map Code=\"ERROR\" Display=\"功放板错误\" />");
        Expect("A-5", "[ACW]SHORT", "TV_SHORT", RiskLevel.High);
        Expect("A-5b", "[ACW]BREAKDOWN", "TV_BREAKDOWN", RiskLevel.High);
        Expect("A-5c", "[ACW]LO-LIMIT", "TV_LO_LIMIT", RiskLevel.Low);
        Expect("A-5d", "[ACW]ERROR", "TV_AMP_ERROR", RiskLevel.Low);
        Expect("D8-GFI", "[ACW]GFI", "TV_SHORT", RiskLevel.High);
        Expect("D8-LOWER", "[DCW]LOWER", "TV_LO_LIMIT", RiskLevel.Low);
        Expect("D8-UPPER", "[ACW]UPPER", "TV_HI_LIMIT", RiskLevel.High);
        Expect("D8-RISELOW", "[ACW]RISELOW", "TV_RISE_LOW", RiskLevel.Low);
        LoadXml("invalid.xml", "<Map Code='SHORT' Display='短路' RiskLevel='错' FailureCode='MY_SHORT' />",
            "<Map Code='LOWER' Display='下限' RiskLevel='错' />", "<Map Code='ABORT' Display='中止' />");
        Expect("D8-short", "短路", "MY_SHORT", RiskLevel.High);
        Expect("D8-low", "下限", "TV_LO_LIMIT", RiskLevel.Low);
        Expect("D8-abort", "中止", "TEST_ABORT", RiskLevel.Low);
        string path = Path.Combine(_tempDir, "generated.xml");
        string err;
        Require(TvStatusTranslator.SaveDefaultXml(path, out err) && TvStatusTranslator.LoadFromXml(path, out err), err);
        Expect("D8-roundtrip", "[DCW]功放板错误", "TV_AMP_ERROR", RiskLevel.Low);

        // 同名旧记录缺少判别依据，原码齐全的记录保持各自的风险等级。
        LoadXml("duplicate.xml",
            "<Map Code=\"X1\" Display=\"同名\" RiskLevel=\"NG3\" FailureCode=\"TV_X1\" />",
            "<Map Code=\"X2\" Display=\"同名\" RiskLevel=\"NG2\" FailureCode=\"TV_X2\" />");
        Expect("D1-ambiguous", "[DCW]同名", NgFailureCodes.CommFail, RiskLevel.High);
        var known = new NgJudgementInput { TakePhoto1 = true, TvInfo = "[DCW]同名", TvMaxVoltage = 2700 };
        TvStatusTranslator.ApplyTerminalEvidence(ref known, "X1");
        Require(NgFailureClassifier.Classify(known).MesErrorDesc == "NG3|TV_X1|同名", "重名时以采信原码判级");
        _passed++;

        // A-6 xml 自定义码 TV_ARC + RiskLevel="NG3" → NG3
        LoadXml("arc_ng3.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" RiskLevel=\"\" FailureCode=\"\" />",
            "<Map Code=\"ARC\" Display=\"电弧保护\" RiskLevel=\"NG3\" FailureCode=\"TV_ARC\" />");
        Expect("A-6", "[ACW]ARC", "TV_ARC", RiskLevel.Low);

        // A-7 缺 RiskLevel 且固定码表未收录 → 仍 High（防御性）
        LoadXml("no_risk.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" RiskLevel=\"\" FailureCode=\"\" />",
            "<Map Code=\"NEWCODE\" Display=\"现场新码\" />");
        Expect("A-7", "[ACW]NEWCODE", "TV_NEWCODE", RiskLevel.High);

        // A-8 多项目择优也必须听配置：SHORT 被配成 NG3 时，与阻值超限并列不能因为"未收录=高风险"而压过它
        LoadXml("short_ng3.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" RiskLevel=\"\" FailureCode=\"\" />",
            "<Map Code=\"SHORT\" Display=\"短路保护\" RiskLevel=\"NG3\" FailureCode=\"TV_SHORT\" />");
        var multi = new NgJudgementInput
        {
            TakePhoto1 = true,
            TvMaxVoltage = 2700,
            TvResult = false,
            TvInfo = "[ACW]SHORT",
            TvFailureCode = TvStatusTranslator.ResolveFailureCode("[ACW]SHORT"),
            TvConfiguredRisk = RiskLevel.Low,
            Res = 51f,
            ResMax = 50f
        };
        NgJudgement mixed = NgFailureClassifier.Classify(multi);
        Require(mixed.Risk == RiskLevel.Low,
            "A-8 配置成 NG3 的 SHORT 与 RES_OVER 并列时必须仍判 NG3（证明择优用了配置等级），实际=" + mixed);

        // A-9 三值一致性：TryResolveRiskLevel 的 configured 语义（显式配 / 未配 / 未知码）
        RiskLevel r1; bool c1;
        Require(TvStatusTranslator.TryResolveRiskLevel("[ACW]SHORT", out r1, out c1) && c1 && r1 == RiskLevel.Low,
            "A-9 显式配置的 SHORT 应 configured=true/NG3");
        RiskLevel r2; bool c2;
        Require(TvStatusTranslator.TryResolveRiskLevel("[ACW]UNKNOWNXYZ", out r2, out c2) && !c2 && r2 == RiskLevel.High,
            "A-9 未知码应 configured=false/High");
        RiskLevel r3; bool c3;
        Require(!TvStatusTranslator.TryResolveRiskLevel("   ", out r3, out c3) && !c3,
            "A-9 空文本应返回 false（无结论）");
        _passed++;
    }

    /// <summary>A-10 PASS 的两个属性为空时不得被当成"未配置低风险"而误判不良。</summary>
    private static void TestPassIsClean()
    {
        LoadXml("pass_only.xml",
            "<Map Code=\"PASS\" Display=\"测试合格\" RiskLevel=\"\" FailureCode=\"\" />");
        RiskLevel risk; bool configured;
        TvStatusTranslator.TryResolveRiskLevel("[ACW]PASS", out risk, out configured);
        Require(risk == RiskLevel.None && configured,
            "A-10 PASS 应解析为 None 且 configured=true（合格态是显式结论，不是缺省值）");
        Require(TvStatusTranslator.ResolveFailureCode("[ACW]PASS") == null, "A-10 PASS 不得产生 FailureCode");
        NgJudgement j = Judge("[ACW]PASS");
        Require(!j.HasFailure && j.Risk == RiskLevel.None, "A-10 PASS 必须判合格，实际=" + j);
        _passed++;
    }

    /// <summary>
    /// D1-1 ~ D1-4：参数下发/回读失败必须判 NG3（客户决策 2-b：产品尚未测试），
    /// 且不能被真通讯异常（NG2）带偏。
    /// </summary>
    private static void TestParameterFailure()
    {
        // D1-1 参数下发失败：TVMAXVOLTAGE=0（仪器根本没启动）+ 压力合格 → NG3 / PARAM_DOWNLOAD_FAIL
        const string downloadInfo = "[ACW]参数下发失败";
        Require(!TvStatusTranslator.IsCommunicationFailure(downloadInfo),
            "D1-1 参数下发失败不得被识别为通讯异常（否则会被判 NG2 永久锁死）");
        Require(TvStatusTranslator.ResolveFailureCode(downloadInfo) == NgFailureCodes.ParamDownloadFail,
            "D1-1 应解析为 PARAM_DOWNLOAD_FAIL");

        var download = new NgJudgementInput
        {
            TakePhoto1 = true,
            Res = 45f,
            ResMax = 50f,
            TvMaxVoltage = 0f,          // 参数失败 → 仪器未启动，电压恒为 0
            TvResult = false,
            TvInfo = downloadInfo,
            TvCommunicationFailure = TvStatusTranslator.IsCommunicationFailure(downloadInfo),
            TvFailureCode = TvStatusTranslator.ResolveFailureCode(downloadInfo),
            PressureResult = true
        };
        NgJudgement j1 = NgFailureClassifier.Classify(download);
        Require(j1.FailureCode == NgFailureCodes.ParamDownloadFail, "D1-1 FailureCode 应为 PARAM_DOWNLOAD_FAIL，实际=" + j1.FailureCode);
        Require(j1.Risk == RiskLevel.Low, "D1-1 应判 NG3 低风险，实际=" + j1.Risk);
        Require(j1.ProtocolString == NgRiskLevel.LowProtocol, "D1-1 机器人回包应为 NG3，实际=" + j1.ProtocolString);
        Require(j1.MesErrorDesc == "NG3|PARAM_DOWNLOAD_FAIL|参数下发失败",
            "D1-1 MES errorDesc 应为 NG3|PARAM_DOWNLOAD_FAIL|参数下发失败，实际=" + j1.MesErrorDesc);
        _passed++;

        // D1-1b 参数下发失败 + 压力也不合格 → 仍为 NG3（同级时参数码优先级更高，不得升级成 NG2）
        download.PressureResult = false;
        NgJudgement j1b = NgFailureClassifier.Classify(download);
        Require(j1b.Risk == RiskLevel.Low, "D1-1b 参数失败叠加压力不合格必须仍判 NG3，实际=" + j1b);
        _passed++;

        // D1-2 参数回读失败 → NG3 / PARAM_READBACK_FAIL
        const string readbackInfo = "[DCW]参数回读失败";
        Require(!TvStatusTranslator.IsCommunicationFailure(readbackInfo), "D1-2 参数回读失败不得被识别为通讯异常");
        Require(TvStatusTranslator.ResolveFailureCode(readbackInfo) == NgFailureCodes.ParamReadbackFail,
            "D1-2 应解析为 PARAM_READBACK_FAIL");
        var readback = new NgJudgementInput
        {
            TakePhoto1 = true,
            Res = 45f,
            ResMax = 50f,
            TvMaxVoltage = 0f,
            TvResult = false,
            TvInfo = readbackInfo,
            TvCommunicationFailure = TvStatusTranslator.IsCommunicationFailure(readbackInfo),
            TvFailureCode = TvStatusTranslator.ResolveFailureCode(readbackInfo),
            PressureResult = true
        };
        NgJudgement j2 = NgFailureClassifier.Classify(readback);
        Require(j2.FailureCode == NgFailureCodes.ParamReadbackFail && j2.Risk == RiskLevel.Low,
            "D1-2 应为 PARAM_READBACK_FAIL/NG3，实际=" + j2);
        Require(j2.MesErrorDesc == "NG3|PARAM_READBACK_FAIL|参数回读失败",
            "D1-2 MES errorDesc 不符，实际=" + j2.MesErrorDesc);
        _passed++;

        // D1-3【回归】真通讯异常仍是 NG2 / COMM_FAIL，绝不能被 D1 的口径带偏
        const string commInfo = "[ACW]通信异常：Fetch? 重试用尽";
        Require(TvStatusTranslator.IsCommunicationFailure(commInfo), "D1-3 真通讯异常必须仍被识别");
        Require(TvStatusTranslator.ResolveFailureCode(commInfo) == NgFailureCodes.CommFail, "D1-3 应为 COMM_FAIL");
        var comm = new NgJudgementInput
        {
            TakePhoto1 = true,
            Res = 45f,
            ResMax = 50f,
            TvMaxVoltage = 2700f,
            TvResult = false,
            TvInfo = commInfo,
            TvCommunicationFailure = TvStatusTranslator.IsCommunicationFailure(commInfo),
            TvFailureCode = TvStatusTranslator.ResolveFailureCode(commInfo),
            PressureResult = true
        };
        NgJudgement j3 = NgFailureClassifier.Classify(comm);
        Require(j3.FailureCode == NgFailureCodes.CommFail && j3.Risk == RiskLevel.High,
            "D1-3 通讯异常必须仍为 COMM_FAIL/NG2，实际=" + j3);
        Require(j3.ProtocolString == NgRiskLevel.HighProtocol, "D1-3 机器人回包必须仍为 NG2");
        _passed++;

        // D1-4【历史数据不回溯】旧库里的 "[ACW]通信异常：参数下发失败"，仍按通讯异常判 NG2。
        // 这里刻意断言"仍是 NG2"，是为了防止有人为了统一口径去改写历史行；如需追溯，只能靠 MES 报工时间点界定。
        const string legacyInfo = "[ACW]通信异常：参数下发失败";
        Require(TvStatusTranslator.IsCommunicationFailure(legacyInfo),
            "D1-4 历史行仍带通讯前缀，必须保持原有判定（不回溯）");
        Require(TvStatusTranslator.ResolveFailureCode(legacyInfo) == NgFailureCodes.CommFail,
            "D1-4 历史行仍解析为 COMM_FAIL");
        _passed++;
    }

    private static int Main(string[] args)
    {
        try
        {
            Require(args != null && args.Length >= 2, "参数不足：需要 <临时目录> <现场基线xml路径>");
            _tempDir = args[0];
            Directory.CreateDirectory(_tempDir);

            TestBaselineXml(args[1]);
            TestConfigAndLegacy();
            TestPassIsClean();
            TestParameterFailure();

            Console.WriteLine("PASS: NG xml-risk-level smoke " + _passed + " assertions (XML / legacy display / parameters)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
