using System;
using System.Collections.Generic;
using BusbarCompressionSystem.Utils;

/// <summary>
/// T01 判定内核冒烟测试（架构文档第 11 章 TC-01 ~ TC-25）。
/// 只依赖 4 个零依赖内核文件（NgRiskLevel / NgFailureCodes / NgFailureClassifier / NgStatusRuleTable），
/// 不需要 WPF、不需要 SQLite、不需要先构建主工程 —— 因此可在只有 dotnet SDK 的机器上直接验证。
/// 返回 0 = 全部通过；1 = 有失败（异常信息打到 stderr）。
/// </summary>
internal static class NgClassifierSmoke
{
    private static int _passed;

    /// <summary>断言：false 即抛出，带用例编号与说明。</summary>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    /// <summary>断言判定结果的主项目与风险等级。</summary>
    private static void Expect(NgJudgement judgement, string expectedCode, RiskLevel expectedRisk, string caseId)
    {
        if (expectedCode == null)
        {
            Require(!judgement.HasFailure,
                caseId + " 期望无不良项目，实际=" + judgement);
            Require(judgement.Risk == RiskLevel.None,
                caseId + " 期望 Risk=None，实际=" + judgement.Risk);
        }
        else
        {
            Require(string.Equals(judgement.FailureCode, expectedCode, StringComparison.OrdinalIgnoreCase),
                caseId + " 期望 FailureCode=" + expectedCode + "，实际=" + judgement.FailureCode);
            Require(judgement.Risk == expectedRisk,
                caseId + " 期望 Risk=" + expectedRisk + "，实际=" + judgement.Risk);
        }
        _passed++;
    }

    /// <summary>构造一条"耐压已测且不合格"的输入基座。</summary>
    private static NgJudgementInput TvBase(string tvFailureCode)
    {
        return new NgJudgementInput
        {
            TakePhoto1 = true,
            TvMaxVoltage = 2700,
            TvResult = false,
            TvInfo = "[ACW]" + (tvFailureCode ?? string.Empty),
            TvFailureCode = tvFailureCode,
            TvCommunicationFailure = false,
            PressureResult = null
        };
    }

    /// <summary>TC-01 ~ TC-19：分类器判定语义。</summary>
    private static void TestClassify()
    {
        // TC-01 通信异常 → COMM_FAIL / NG2（客户决策 2-b 反转）
        NgJudgementInput input = TvBase(null);
        input.TvInfo = "[ACW]通信异常：Fetch? 重试用尽";
        input.TvCommunicationFailure = true;
        Expect(NgFailureClassifier.Classify(input), NgFailureCodes.CommFail, RiskLevel.High, "TC-01");

        // TC-02 击穿
        Expect(NgFailureClassifier.Classify(TvBase(NgFailureCodes.TvBreakdown)), NgFailureCodes.TvBreakdown, RiskLevel.High, "TC-02");

        // TC-03 短路
        Expect(NgFailureClassifier.Classify(TvBase(NgFailureCodes.TvShort)), NgFailureCodes.TvShort, RiskLevel.High, "TC-03");

        // TC-04 超上限
        Expect(NgFailureClassifier.Classify(TvBase(NgFailureCodes.TvHiLimit)), NgFailureCodes.TvHiLimit, RiskLevel.High, "TC-04");

        // TC-05 超下限从"耐压不合格 NG2"改判为 NG3（关键语义变化）
        Expect(NgFailureClassifier.Classify(TvBase(NgFailureCodes.TvLoLimit)), NgFailureCodes.TvLoLimit, RiskLevel.Low, "TC-05");

        // TC-06 未形成有效耐压（PLC 跳过耐压）→ 不产生 TV 码
        var skip = new NgJudgementInput { TakePhoto1 = true, TvMaxVoltage = -1, TvResult = false, TvInfo = string.Empty };
        Expect(NgFailureClassifier.Classify(skip), null, RiskLevel.None, "TC-06");

        // TC-07 TvMaxVoltage=0 同上
        var skipZero = new NgJudgementInput { TakePhoto1 = true, TvMaxVoltage = 0, TvResult = false, TvInfo = "[ACW]SHORT" };
        Expect(NgFailureClassifier.Classify(skipZero), null, RiskLevel.None, "TC-07");

        // TC-08 阻值超限 → RES_OVER / NG3
        var res = new NgJudgementInput { TakePhoto1 = true, Res = 51f, ResMax = 50f, TvMaxVoltage = 2700, TvResult = true };
        Expect(NgFailureClassifier.Classify(res), NgFailureCodes.ResOver, RiskLevel.Low, "TC-08");

        // TC-09 压力不合格（耐压有效且合格）→ PRESSURE_OVER / NG3
        var pressure = new NgJudgementInput { TakePhoto1 = true, TvMaxVoltage = 2700, TvResult = true, PressureResult = false };
        Expect(NgFailureClassifier.Classify(pressure), NgFailureCodes.PressureOver, RiskLevel.Low, "TC-09");

        // TC-10 前检拍照不良（原 NG1）→ PRE_PHOTO_NG / NG1
        var photo = new NgJudgementInput { TakePhoto1 = false, TvMaxVoltage = 2700, TvResult = true, PressureResult = true };
        Expect(NgFailureClassifier.Classify(photo), NgFailureCodes.PrePhotoNg, RiskLevel.Photo, "TC-10");

        // TC-11 AOI 不良（原 NG4）→ AOI_NG / NG4
        var aoi = new NgJudgementInput
        {
            TakePhoto1 = true, TvMaxVoltage = 2700, TvResult = true, PressureResult = true,
            AoiNg = true, AoiNgPoints = "A1-5NG"
        };
        Expect(NgFailureClassifier.Classify(aoi), NgFailureCodes.AoiNg, RiskLevel.Aoi, "TC-11");

        // TC-12 铁律 3：NG2 优先于 NG3（阻值超限 + 击穿 → 击穿）
        NgJudgementInput both = TvBase(NgFailureCodes.TvBreakdown);
        both.Res = 51f;
        both.ResMax = 50f;
        Expect(NgFailureClassifier.Classify(both), NgFailureCodes.TvBreakdown, RiskLevel.High, "TC-12");

        // TC-13 落库码最高优先
        var persisted = new NgJudgementInput
        {
            PersistedFailureCode = NgFailureCodes.RetestLimit,
            TakePhoto1 = true, TvMaxVoltage = 2700, TvResult = true, PressureResult = true
        };
        Expect(NgFailureClassifier.Classify(persisted), NgFailureCodes.RetestLimit, RiskLevel.High, "TC-13");

        // TC-14 同级择优：TV_LO_LIMIT 先于 PRESSURE_OVER（PriorityOrder 靠前，仪器判定优先于加压结论）
        NgJudgementInput tie = TvBase(NgFailureCodes.TvLoLimit);
        tie.PressureResult = false;
        Expect(NgFailureClassifier.Classify(tie), NgFailureCodes.TvLoLimit, RiskLevel.Low, "TC-14");

        // TC-15 顺序 3：通信异常优先于压力 NG3（否则客户决策 2-b 形同虚设）
        NgJudgementInput commVsPressure = TvBase(null);
        commVsPressure.TvCommunicationFailure = true;
        commVsPressure.PressureResult = false;
        Expect(NgFailureClassifier.Classify(commVsPressure), NgFailureCodes.CommFail, RiskLevel.High, "TC-15");

        // TC-16 aoiOnly：不产生 TV/压力码 → 合格
        var aoiOnly = new NgJudgementInput { TakePhoto1 = true, TvMaxVoltage = -1, PressureResult = null };
        Expect(NgFailureClassifier.Classify(aoiOnly), null, RiskLevel.None, "TC-16");

        // TC-17 tvOnly：调用方强制 TakePhoto1=true，只信耐压结论
        var tvOnly = new NgJudgementInput
        {
            TakePhoto1 = true, TvMaxVoltage = 2750, TvResult = false,
            TvInfo = "[DCW]HI-LIMIT", TvFailureCode = NgFailureCodes.TvHiLimit
        };
        Expect(NgFailureClassifier.Classify(tvOnly), NgFailureCodes.TvHiLimit, RiskLevel.High, "TC-17");

        // TC-18 IR： "[IR] NG" 不在 12 码表内 → 上层按"未知码"归 COMM_FAIL / NG2。
        //       零依赖冒烟用规则表断言（完整链路在 T04 的 TvStatusTranslator.ResolveFailureCode 上验证）。
        NgStatusRule irRule;
        Require(!NgStatusRuleTable.TryGet("[IR] NG", out irRule),
            "TC-18 IR 码不应出现在耐压状态码表中（当前设计靠未知码兜底）");
        Require(NgFailureCodes.GetRisk(NgFailureCodes.CommFail) == RiskLevel.High,
            "TC-18 未知码兜底必须是 COMM_FAIL / NG2");
        _passed++;

        // TC-19 点检：按仪器结束态细分（不再统一"耐压不合格"）。SHORT → TV_SHORT / NG2
        NgStatusRule shortRule = NgStatusRuleTable.Merge("SHORT", "短路保护", "NG2", "TV_SHORT");
        var inspection = new NgJudgementInput { PersistedFailureCode = shortRule.FailureCode, TvMaxVoltage = 0 };
        Expect(NgFailureClassifier.Classify(inspection), NgFailureCodes.TvShort, RiskLevel.High, "TC-19");
    }

    /// <summary>TC-20 ~ TC-25：码表完整性与翻译边界。</summary>
    private static void TestTables()
    {
        var mixed = TvBase("CUSTOM");
        mixed.TakePhoto1 = false;
        mixed.TvConfiguredRisk = RiskLevel.Low;
        Expect(NgFailureClassifier.Classify(mixed), NgFailureCodes.PrePhotoNg, RiskLevel.Photo, "前检失败");
        mixed.PersistedFailureCode = NgFailureCodes.PrePhotoNg;
        mixed.PersistedRisk = RiskLevel.Low;
        mixed.TvCommunicationFailure = true;
        Expect(NgFailureClassifier.Classify(mixed), NgFailureCodes.PrePhotoNg, RiskLevel.Photo, "前检失败复判");
        mixed.TvCommunicationFailure = false;
        mixed.PersistedFailureCode = "CUSTOM";
        mixed.PersistedRisk = RiskLevel.High;
        Expect(NgFailureClassifier.Classify(mixed), "CUSTOM", RiskLevel.High, "D8-复判");
        // TC-20 码表每项都必须有风险等级，覆盖五值分流
        IList<string> all = NgFailureCodes.GetAll();
        Require(all.Count == 21 && all.Contains("CHECK_FAILED"), "TC-20 含工单核验异常、ACW/DCW 测试超时与未加压连接失败码的码表应为 21 项，实际=" + all.Count);
        foreach (string code in all)
        {
            RiskLevel risk;
            Require(NgFailureCodes.TryGetRisk(code, out risk), "TC-20 码表缺风险等级：" + code);
            Require(risk == RiskLevel.High || risk == RiskLevel.Low || risk == RiskLevel.None || risk == RiskLevel.Photo || risk == RiskLevel.Aoi,
                "TC-20 风险等级非法：" + code + "=" + risk);
            string name;
            Require(NgFailureCodes.TryGetDisplayName(code, out name), "TC-20 码表缺中文名：" + code);
        }
        _passed++;

        // TC-21 整数码对齐
        Require(NgRiskLevel.ToCheckCode(RiskLevel.High) == 2, "TC-21 High 必须映射到整数码 2");
        Require(NgRiskLevel.ToCheckCode(RiskLevel.Low) == 3, "TC-21 Low 必须映射到整数码 3");
        Require(NgRiskLevel.ToCheckCode(RiskLevel.None) == 0, "TC-21 None 必须映射到整数码 0");
        Require(NgRiskLevel.FromCheckCode(4) == RiskLevel.Aoi, "TC-21 AOI 归 NG4");
        Require(NgRiskLevel.FromCheckCode(2) == RiskLevel.High, "TC-21 整数码 2 必须归高风险");
        Require(NgRiskLevel.FromCheckCode(3) == RiskLevel.Low, "TC-21 整数码 3 必须归低风险");
        Require(NgRiskLevel.ToDbText(RiskLevel.None) == null, "TC-21 合格行落库文本必须为 NULL");
        RiskLevel parsed;
        Require(NgRiskLevel.TryParseProtocol("ng2", out parsed) && parsed == RiskLevel.High, "TC-21 协议解析应大小写不敏感");
        Require(NgRiskLevel.TryParseProtocol("NG1", out parsed) && parsed == RiskLevel.Photo, "TC-21 NG1 前检");
        _passed++;

        // TC-22 MES errorDesc 格式 B + 合格兼容
        var breakdown = new NgJudgement
        {
            FailureCode = NgFailureCodes.TvBreakdown,
            FailureName = "击穿",
            Risk = RiskLevel.High
        };
        Require(breakdown.MesErrorDesc == "NG2|TV_BREAKDOWN|击穿",
            "TC-22 errorDesc 应为 NG2|TV_BREAKDOWN|击穿，实际=" + breakdown.MesErrorDesc);
        var ok = new NgJudgement { Risk = RiskLevel.None, Reason = "全部合格" };
        Require(ok.MesErrorDesc == "合格", "TC-22 合格品的 errorDesc 必须是'合格'（MES isOk 依赖）");
        Require(ok.ProtocolString == "OK", "TC-22 合格品回包必须是 OK");

        // TC-22b AOI 首个点位
        var aoi = new NgJudgement
        {
            FailureCode = NgFailureCodes.AoiNg,
            FailureName = "A1-5NG,A2-3NG",
            Risk = RiskLevel.Aoi,
            AoiNgPoints = "A1-5NG,A2-3NG"
        };
        Require(aoi.PrimaryAoiPoint == "A1-5NG", "TC-22 AOI 首个点位应为 A1-5NG");
        Require(aoi.ProtocolString == "NG4", "TC-22 AOI 不良回包必须是 NG4");
        _passed++;

        // TC-23 择优边界与确定性
        Require(NgFailureClassifier.SelectPrimary(null) == null, "TC-23 空集合应返回 null");
        Require(NgFailureClassifier.SelectPrimary(new List<string>()) == null, "TC-23 空列表应返回 null");
        Require(NgFailureClassifier.SelectPrimary(new List<string> { NgFailureCodes.AoiNg, NgFailureCodes.ResOver })
                == NgFailureCodes.ResOver, "TC-23 同级应按 PriorityOrder 取 RES_OVER");
        _passed++;

        // TC-24 配置默认值策略
        NgStatusRule pass = NgStatusRuleTable.Merge("PASS", "测试合格", null, null);
        Require(pass.Risk == RiskLevel.None, "TC-24 PASS 未配属性时必须是合格态");
        Require(pass.FailureCode == null, "TC-24 PASS 不应派生 FailureCode");
        Require(pass.RiskConfigured, "TC-24 PASS 应视为已确定（合格态）");

        NgStatusRule unknown = NgStatusRuleTable.Merge("XYZ", "未知码", null, null);
        Require(unknown.Risk == NgStatusRuleTable.DefaultRisk, "TC-24 未配置码必须走默认风险等级");
        Require(unknown.Risk == RiskLevel.High, "TC-24 未归类扩展码应隔离");
        Require(unknown.FailureCode == "TV_XYZ", "TC-24 未配置码必须派生 TV_XYZ，实际=" + unknown.FailureCode);
        Require(!unknown.RiskConfigured && !unknown.CodeConfigured, "TC-24 未配置项应标记为未配置");
        _passed++;

        // TC-25 显式配置解析
        NgStatusRule breakdownRule = NgStatusRuleTable.Merge("BREAKDOWN", "击穿保护", "NG2", "TV_BREAKDOWN");
        Require(breakdownRule.Risk == RiskLevel.High && breakdownRule.RiskConfigured && breakdownRule.CodeConfigured,
            "TC-25 显式配置的 BREAKDOWN 应 RiskConfigured/CodeConfigured 均为 true");
        Require(breakdownRule.FailureCode == NgFailureCodes.TvBreakdown, "TC-25 BREAKDOWN 的 FailureCode 应为 TV_BREAKDOWN");

        // TC-25b Reload + GetEffective + 一次性告警
        var rules = new List<NgStatusRule>
        {
            NgStatusRuleTable.Merge("PASS", "测试合格", null, null),
            NgStatusRuleTable.Merge("SHORT", "短路保护", "NG2", "TV_SHORT"),
            NgStatusRuleTable.Merge("XYZ", "未知码", null, null)
        };
        NgStatusRuleTable.Reload(rules);
        Require(NgStatusRuleTable.GetCodes().Count == 3, "TC-25 Reload 后码表应为 3 项");
        string warn;
        Require(NgStatusRuleTable.GetEffective("XYZ", out warn) != null && !string.IsNullOrEmpty(warn),
            "TC-25 未配置等级的码应返回一次性告警");
        NgStatusRuleTable.GetEffective("XYZ", out warn);
        Require(string.IsNullOrEmpty(warn), "TC-25 同一码的告警只能出一次");
        Require(NgStatusRuleTable.GetEffective("NOT-EXIST", out warn) == null, "TC-25 不在码表应返回 null");
        _passed++;
    }

    /// <summary>TC-26 ACW/DCW 测试超时新码：零电压仍进候选、NG2 不变、真通信异常仍 COMM_FAIL。</summary>
    private static void TestTimeoutClassification()
    {
        foreach (var pair in new[] {
            new { TvInfo = "[ACW]" + TvStatusTranslator.TestTimeoutStatus, Code = NgFailureCodes.TvAcwTimeout },
            new { TvInfo = "[DCW]" + TvStatusTranslator.TestTimeoutStatus, Code = NgFailureCodes.TvDcwTimeout } })
        {
            string code = pair.Code;
            var input = new NgJudgementInput
            {
                TakePhoto1 = true,
                TvInfo = pair.TvInfo,
                TvMaxVoltage = 0,
                TvResult = false,
                HasTerminalStatus = false
            };
            TvStatusTranslator.ApplyTerminalEvidence(ref input, null);
            Require(!input.TvCommunicationFailure, "TC-26 " + code + " 不应归通信异常");
            Require(input.TvFailureCode == code, "TC-26 " + code + " 应保留本轮超时码");
            NgJudgement result = NgFailureClassifier.Classify(input);
            Expect(result, code, RiskLevel.High, "TC-26 " + code + " 零电压超时");
            Require(result.MesErrorDesc.StartsWith("NG2|" + code + "|", StringComparison.Ordinal),
                "TC-26 " + code + " 报工文案应含具体超时码，实际=" + result.MesErrorDesc);
            Require(result.ProtocolString == "NG2", "TC-26 " + code + " 等级保持 NG2");
        }
        var comm = new NgJudgementInput
        {
            TakePhoto1 = true,
            TvInfo = "[ACW]通信异常",
            TvMaxVoltage = 0,
            TvResult = false
        };
        TvStatusTranslator.ApplyTerminalEvidence(ref comm, null);
        Expect(NgFailureClassifier.Classify(comm), NgFailureCodes.CommFail, RiskLevel.High, "TC-26 真通信异常仍 COMM_FAIL");
        _passed++;
    }

    /// <summary>TC-27 Start() 入口连接失败（未加压）归 NG3 新码；参数回读失败原 NG3 码不变。</summary>
    private static void TestNoPressureConnectFailure()
    {
        foreach (string mode in new[] { "[ACW]", "[DCW]" })
        {
            var input = new NgJudgementInput
            {
                TakePhoto1 = true,
                TvInfo = mode + TvStatusTranslator.NoPressureConnectFailureStatus,
                TvMaxVoltage = 0,
                TvResult = false
            };
            TvStatusTranslator.ApplyTerminalEvidence(ref input, null);
            Require(!input.TvCommunicationFailure, "TC-27 未加压连接失败不应归通信异常");
            Require(input.TvFailureCode == NgFailureCodes.NoPressureConnectFail, "TC-27 应保留未加压连接失败码");
            NgJudgement result = NgFailureClassifier.Classify(input);
            Expect(result, NgFailureCodes.NoPressureConnectFail, RiskLevel.Low, "TC-27 " + mode + " 未加压连接失败");
            Require(result.ProtocolString == "NG3", "TC-27 未加压连接失败回包 must be NG3");
            Require(result.MesErrorDesc == "NG3|TV_NO_PRESSURE_CONNECT_FAIL|未加压可复测-仪器连接失败",
                "TC-27 本地/MES/报工文案不一致，实际=" + result.MesErrorDesc);
        }
        var readback = new NgJudgementInput
        {
            TakePhoto1 = true,
            TvInfo = "[ACW]" + TvStatusTranslator.ParameterReadbackFailureStatus,
            TvMaxVoltage = 0,
            TvResult = false
        };
        TvStatusTranslator.ApplyTerminalEvidence(ref readback, null);
        Expect(NgFailureClassifier.Classify(readback), NgFailureCodes.ParamReadbackFail, RiskLevel.Low,
            "TC-27 参数回读失败原 NG3 码不变");
        _passed++;
    }

    private static int Main(string[] args)
    {
        try
        {
            TestClassify();
            TestTables();
            TestTimeoutClassification();
            TestNoPressureConnectFailure();
            Console.WriteLine("PASS: NG classifier smoke " + _passed + " assertions (TC-01~TC-27)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
