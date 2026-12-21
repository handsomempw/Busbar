using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using BusbarCompressionSystem.Utils;
using SQLITEDATABASE;

internal static class NgFlowSmoke
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    // 每个场景独立建账，脚本输入是仪器原始回包。预期值由业务规则给出。
    private static void Replay(string sn, string[] frames, string expectedRaw, string expectedText,
        string expectedCode, string protocol, bool second = false, float voltage = 2700)
    {
        Check(sqlite.CREATENEWLINE("FLOW", "P", sn, "1", "SIM", DateTime.Now), sn + " 建账");
        Check(sqlite.UpdateTakePhoto1("FLOW", "P", sn, true) && sqlite.HasPassedPrecheck("FLOW","P",sn), sn + " 前检");
        Check(sqlite.UpdatePressure("FLOW", "P", sn, 100, 120, 80, true), sn + " 压力");
        var diagnostics = new List<string>();
        var script = frames.Select(f => f == null ? null : NgTerminalConfirmSmoke.Fetch(f, voltage, 1)).ToList();
        var result = NgTerminalConfirmSmoke.RunInstrument(script, diagnostics, sn, false);
        var info = TvArchive.BuildTvInfo(result, false);
        Check(result.TerminalStatus == expectedRaw && result.Success == (expectedRaw == "PASS")
            && info == "[DCW]" + expectedText, sn + " raw=" + result.TerminalStatus + ", info=" + info + ", error=" + result.Error);
        if (frames.Contains(null) || frames.Contains("UNKNOWN"))
            Check(diagnostics.Any(d => d.Contains(sn) && d.Contains("采信首次")), sn + " 缺少带 SN 的采信警告");

        if (second)
            Check(sqlite.UpdateTV("FLOW", "P", sn, 1, 2700, true, 1, "[ACW]测试合格", "M1", terminalStatus: "PASS"), sn + " 首测");
        bool saved = second
            ? sqlite.InsertTV_SecondTest("FLOW", "P", sn, "1", "SIM", 1, voltage, result.Success, 1, info, "M2", terminalStatus: result.TerminalStatus)
            : sqlite.UpdateTV("FLOW", "P", sn, 1, voltage, result.Success, 1, info, "M1", terminalStatus: result.TerminalStatus);
        Check(saved, sn + " 耐压保存");
        sqlite.NgJudgementRow row;
        Check(sqlite.TryLoadNgJudgementRow("FLOW", "P", sn, out row) && row.TerminalStatus == expectedRaw &&
            row.TvInfo == info && row.TvResult == result.Success && row.TakePhoto1 && row.PressureResult == true, sn + " 回读");
        var input = new NgJudgementInput { TakePhoto1 = row.TakePhoto1, PressureResult = row.PressureResult,
            Res = row.Res, ResMax = 50, TvMaxVoltage = row.TvMaxVoltage, TvResult = row.TvResult, TvInfo = row.TvInfo };
        TvStatusTranslator.ApplyTerminalEvidence(ref input, row.TerminalStatus);
        var j = NgFailureClassifier.Classify(input);
        Check(j.FailureCode == expectedCode && j.ProtocolString == protocol &&
            (expectedCode == null ? j.MesErrorDesc == "合格" : j.MesErrorDesc.StartsWith(protocol + "|" + expectedCode + "|")),
            sn + " 判级 " + j);
        if (sn == "SECOND")
            Check(j.MesErrorDesc == "NG3|TV_AMP_ERROR|功放板错误", "双测中文文案 " + j.MesErrorDesc);
        Check(sqlite.UpdateFailureClassification("FLOW", "P", sn, j.FailureCode, NgRiskLevel.ToDbText(j.Risk), j.FailureName)
            && sqlite.TryLoadNgJudgementRow("FLOW", "P", sn, out row) && row.FailureCode == expectedCode
            && row.RiskLevel == (protocol == "OK" ? null : protocol)
            && sqlite.HasRiskLevelNg2("FLOW", "P", sn) == (protocol == "NG2"), sn + " 归档/复测");
        Console.WriteLine("PASS " + sn + " " + info + " => " + j.MesErrorDesc);
    }

    private static void CheckStationRoutes()
    {
        foreach (string sn in new[] { "PHOTO", "ZERO", "NOPRESSURE", "AOIFULL", "AOING", "GOOD" })
        {
            Check(sqlite.CREATENEWLINE("ROUTE","P",sn,"1","SIM",DateTime.Now), sn + " 建账");
            Check(sqlite.UpdateTakePhoto1("ROUTE","P",sn,sn!="PHOTO"), sn + " 前检");
            int count;
            if (sqlite.HasPassedPrecheck("ROUTE","P",sn))
            {
                Check(sqlite.CheckAndCountEntry("ROUTE","P",sn,"ELECTRICAL",1,out count)==sqlite.EntryDecision.Allowed, sn + " 计数");
                Check(sqlite.UpdateTV("ROUTE","P",sn,1,sn=="ZERO"?0:2700,true,1,"[ACW]测试合格","SIM",terminalStatus:"PASS"),sn + " 电测");
            }
            if (sn!="NOPRESSURE")
                Check(sqlite.UpdatePressure("ROUTE","P",sn,100,110,90,true),sn + " 压力");
            int code = sqlite.Check1("ROUTE","P",sn,50,expectedElectricalModes:new[]{"ACW"});
            bool check2 = sn=="AOING";
            if (check2)
            {
                Check(code==0 && sqlite.UpdateTakePhoto2("ROUTE","P",sn,false),sn + " AOI前提");
                code = sqlite.Check2("ROUTE","P",sn,50);
            }
            sqlite.NgJudgementRow row;
            Check(sqlite.TryLoadNgJudgementRow("ROUTE","P",sn,out row),sn + " 回读");
            var input = new NgJudgementInput { TakePhoto1=row.TakePhoto1, Res=row.Res, ResMax=50,
                TvInfo=row.TvInfo,TvMaxVoltage=row.TvMaxVoltage,TvResult=row.TvResult,PressureResult=row.PressureResult,
                AoiNg=check2,AoiNgPoints=check2?"A1-5NG":null };
            TvStatusTranslator.ApplyTerminalEvidence(ref input,row.TerminalStatus);
            var result = NgFailureClassifier.ReconcileCheck(NgFailureClassifier.Classify(input),code,sn!="PHOTO");
            if (sn=="AOIFULL")
            {
                Check(code==0 && !result.HasFailure, "AOI 前电测应合格");
                Check(sqlite.CheckAndCountEntry("ROUTE","P",sn,"AOI",1,out count)==sqlite.EntryDecision.Allowed, "AOI 首次进入");
                result = NgStationRouting.ResolveAoiEntry(sqlite.CheckAndCountEntry("ROUTE","P",sn,"AOI",1,out count));
                Check(count==1 && result.FailureCode=="AOI_RETEST_LIMIT" && row.TvResult, "AOI 超限不改电测");
            }
            if (sn=="PHOTO")
            {
                Check(code==1 && row.TerminalStatus==null && string.IsNullOrEmpty(row.TvInfo)
                    && !sqlite.HasPassedPrecheck("ROUTE","P",sn) && NgStationRouting.ShouldUploadProcess(result.ProtocolString,false), "前检失败仍尝试上传过程数据，本轮边界由上传层保证");
                Check(sqlite.ReadString("SELECT COUNT(*) FROM RetestEntryCounter WHERE SN='PHOTO'",sqlite.CheckDataBase("ROUTE","P",sn))=="0","拍照失败免计数");
            }
            string expected = sn=="PHOTO"?"NG1":sn=="ZERO"?"NG2":sn=="NOPRESSURE"?"NG3":sn=="GOOD"?"OK":"NG4";
            Check(result.ProtocolString==expected && (expected=="OK" || result.MesErrorDesc.StartsWith(expected+"|")),sn+" "+result);
            Check(sqlite.UpdateFailureClassification("ROUTE","P",sn,result.FailureCode,NgRiskLevel.ToDbText(result.Risk),result.FailureName)
                && sqlite.TryLoadNgJudgementRow("ROUTE","P",sn,out row) && row.RiskLevel==(expected=="OK"?null:expected)
                && sqlite.HasRiskLevelNg2("ROUTE","P",sn)==(expected=="NG2"),sn+" 归档与锁定");
            Console.WriteLine("PASS " + sn + " check=" + code + " => " + result.MesErrorDesc);
        }
    }

    private static void CheckEntryFailures()
    {
        var beforeStart = NgTerminalConfirmSmoke.RunInstrument(new[] { "PASS" }, new List<string>(), "READBACK", false, true);
        var input = new NgJudgementInput { TakePhoto1 = true, TvInfo = TvArchive.BuildTvInfo(beforeStart, false) };
        TvStatusTranslator.ApplyTerminalEvidence(ref input, beforeStart.TerminalStatus);
        var failure = NgFailureClassifier.ReconcileCheck(NgFailureClassifier.Classify(input), 2, true);
        Check(beforeStart.PreStartReadbackFailed && !beforeStart.Success && failure.ProtocolString == "NG3"
            && failure.FailureCode == "PARAM_READBACK_FAIL" && TvArchive.BuildTvInfo(beforeStart,false,false) == "[DCW]通信异常",
            "测前回读异常 " + failure);

        int count;
        Check(sqlite.CheckAndCountEntry("ABSENT","P","NOFILE","AOI",1,out count) == sqlite.EntryDecision.Unavailable
            && !sqlite.UpdateFailureClassification("ABSENT","P","NOFILE","CHECK_FAILED","NG1","数据库核验失败")
            && !File.Exists(Path.Combine("数据库","ABSENT.db")), "缺库时禁止用空库替换历史");
        string cs = sqlite.CheckDataBase("ROUTE","P","GOOD");
        sqlite.excute_sql("CREATE TRIGGER fail_count BEFORE INSERT ON RetestEntryCounter BEGIN SELECT RAISE(ABORT,'counter failure'); END;",cs);
        foreach (var scope in new[] { "AOI", "ELECTRICAL" })
        {
            bool aoi = scope == "AOI";
            string sn = aoi ? "GOOD" : "NOENTRY";
            if (!aoi) Check(sqlite.CREATENEWLINE("ROUTE","P",sn,"1","SIM",DateTime.Now)
                && sqlite.UpdateTakePhoto1("ROUTE","P",sn,true), "电测核验前建账");
            var entry = sqlite.CheckAndCountEntry("ROUTE","P",sn,scope,1,out count);
            Check(entry == sqlite.EntryDecision.Unavailable, scope + " 故障注入");
            var j = NgStationRouting.ResolveAoiEntry(entry);
            Check(j.MesErrorDesc == "NG1|CHECK_FAILED|数据库核验失败"
                && NgStationRouting.ShouldUploadProcess(j.ProtocolString,aoi), scope + " 核验失败仍尝试上传过程数据 " + j);
            sqlite.NgJudgementRow row;
            Check(sqlite.UpdateFailureClassification("ROUTE","P",sn,j.FailureCode,j.ProtocolString,j.FailureName)
                && sqlite.TryLoadNgJudgementRow("ROUTE","P",sn,out row) && row.RiskLevel == "NG1"
                && row.FailureCode == "CHECK_FAILED" && row.TvResult == aoi
                && !sqlite.HasPassedPrecheck("ROUTE","P",sn) && !sqlite.HasRiskLevelNg2("ROUTE","P",sn)
                && sqlite.ReadString("SELECT COUNT(*) FROM RetestEntryCounter WHERE SN='"+sn+"' AND PROCESS_SCOPE='"+scope+"'",cs)=="0",
                scope + " 核验失败保留实测结果、免计数、跳后续测试");
            Check(NgFailureClassifier.ReconcileCheck(j,1,false).FailureCode == "CHECK_FAILED", "核验失败被覆盖");
        }
        sqlite.excute_sql("DROP TRIGGER fail_count",cs);
        Check(sqlite.CREATENEWLINE("ROUTE","P","NOENTRY","1","SIM",DateTime.Now)
            && sqlite.UpdateTakePhoto1("ROUTE","P","NOENTRY",true) && sqlite.HasPassedPrecheck("ROUTE","P","NOENTRY")
            && sqlite.CheckAndCountEntry("ROUTE","P","NOENTRY","ELECTRICAL",1,out count)==sqlite.EntryDecision.Allowed && count==1,
            "工单库恢复后重扫能测");
        Console.WriteLine("PASS pre-start readback, NG1 entry rollback and rescan");
    }

    private static int Main(string[] args)
    {
        try
        {
            Environment.CurrentDirectory = args[0];
            Directory.CreateDirectory("数据库");
            File.Copy(args[2], Path.Combine("数据库", "default.db"));
            string error;
            Check(TvStatusTranslator.LoadFromXml(args[1], out error), error);
            AT9620.AT9620.ConfigureKnownTerminalStatuses(TvStatusTranslator.GetTrustedTerminalCodes());
            Replay("LOW", new[]{"LO-LIMIT","LO-LIMIT","LO-LIMIT"}, "LO-LIMIT", "超下限", "TV_LO_LIMIT", "NG3");
            Replay("SHORT", new[]{"SHORT","SHORT","SHORT"}, "SHORT", "短路保护", "TV_SHORT", "NG2", voltage: 0);
            Replay("SECOND", new[]{"ERROR","ERROR","ERROR"}, "ERROR", "功放板错误", "TV_AMP_ERROR", "NG3", true);
            Replay("CONFLICT1", new[]{"SHORT","PASS"}, null, "通信异常", "COMM_FAIL", "NG2");
            Replay("CONFLICT2", new[]{"PASS","SHORT"}, null, "通信异常", "COMM_FAIL", "NG2");
            Replay("MISSING", new[]{"BREAKDOWN",null}, "BREAKDOWN", "击穿保护", "TV_BREAKDOWN", "NG2");
            CheckStationRoutes();
            CheckEntryFailures();
            Replay("UNKNOWN", new[]{"PASS","UNKNOWN"}, "PASS", "测试合格", null, "OK");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
