using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using BusbarCompressionSystem.Utils;
using SQLITEDATABASE;

/// <summary>
/// T02 数据库层冒烟测试（架构文档第 11 章 TC-26 ~ TC-33）。
/// 手法沿用 tests\DcStableVoltageSmoke.cs 的 TestDatabases：先造一个"历史"库（无新列），
/// 再由 sqlite.CheckDataBase 触发迁移，然后验证判定读写、锁定查询与跨轮保护。
/// 需要先有可用的 SQLITEDATABASE.dll 与 System.Data.SQLite.dll，见 Run-NgDatabaseSmoke.ps1。
/// </summary>
internal static class NgDatabaseSmoke
{
    private static int _passed;

    /// <summary>断言：false 即抛出，带用例编号与说明。</summary>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Execute(string connection, string sql)
    {
        using (var db = new SQLiteConnection(connection))
        {
            db.Open();
            using (var command = new SQLiteCommand(sql, db)) command.ExecuteNonQuery();
        }
    }

    /// <summary>造一个升级前的表结构（不含 FAILURE_CODE/RISK_LEVEL/FAILURE_NAME/RETEST_SEQ/DCW_STABLE_MAX_VOLTAGE 及本批新增三列）。</summary>
    internal static void CreateLegacyDatabase(string path)
    {
        SQLiteConnection.CreateFile(path);
        Execute("Data Source=" + path, "CREATE TABLE BusbarCompressionData (ID INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "PARTNOID TEXT, WOCODE TEXT, SN TEXT, EQUIPMENTID TEXT, STATIONCODE TEXT, DATETIME TEXT, " +
            "TAKEPHOTO1 INTEGER, RES REAL, TVMAXVOLTAGE REAL, TVMAXCURRENT REAL, TVRESULT INTEGER, " +
            "TVMeterID TEXT, TVInfo TEXT, PRESSURE_MAX INTEGER, PRESSURE_AVERAGE INTEGER, PRESSURE_MIN INTEGER, " +
            "PRESSURE_RESULT INTEGER, TAKEPHOTO2 INTEGER)");
    }

    /// <summary>读表列名集合。</summary>
    private static bool HasColumn(string connection, string column)
    {
        DataTable dt = sqlite.Read("PRAGMA table_info(BusbarCompressionData)", connection);
        if (dt == null) return false;
        foreach (DataRow row in dt.Rows)
            if (string.Equals(Convert.ToString(row["name"]), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 按「落库行 → 分类器」真实链路复判一次，等价于下一次 CHECK 的行为。
    /// 关键点：行里若有 RISK_LEVEL，必须带着它进分类器（PersistedRisk），否则固定码表会把
    /// xml 配成 NG3 的码重新推成 NG2（等级漂移）。
    /// </summary>
    private static NgJudgement Rejudge(sqlite.NgJudgementRow row)
    {
        var input = new NgJudgementInput
        {
            PersistedFailureCode = row.FailureCode,
            TakePhoto1 = row.TakePhoto1,
            Res = row.Res,
            TvMaxVoltage = row.TvMaxVoltage,
            TvResult = row.TvResult,
            TvInfo = row.TvInfo,
            PressureResult = row.PressureResult
        };
        RiskLevel storedRisk;
        if (NgRiskLevel.TryParseProtocol(row.RiskLevel, out storedRisk)) input.PersistedRisk = storedRisk;
        return NgFailureClassifier.Classify(input);
    }

    private static void TestSchemaAndClassification(string root)
    {
        Directory.CreateDirectory(root);
        Environment.CurrentDirectory = root;
        string directory = Path.Combine(root, "数据库");
        Directory.CreateDirectory(directory);
        string template = Path.Combine(directory, "default.db");
        CreateLegacyDatabase(template);

        // TC-26 老库自动迁移出 6 个新列，历史行全 NULL
        Execute("Data Source=" + Path.Combine(directory, "MIG.db"), "CREATE TABLE BusbarCompressionData (ID INTEGER PRIMARY KEY AUTOINCREMENT, SN TEXT, TVInfo TEXT, TAKEPHOTO1 INTEGER)");
        Execute("Data Source=" + Path.Combine(directory, "MIG.db"), "INSERT INTO BusbarCompressionData(SN,TVInfo,TAKEPHOTO1) VALUES('HISTORY','[DCW]PASS',1)");
        string migConnection = sqlite.CheckDataBase("MIG", "P", "HISTORY");
        Require(!string.IsNullOrEmpty(migConnection), "TC-26 迁移后连接串不应为空");
        foreach (string column in new[] { "TV_TERMINAL_CODE", "DCW_STABLE_MAX_VOLTAGE", "DCW_STABLE_MAX_CURRENT", "TV_CURRENT_HIGH_LIMIT", "TV_CURRENT_LOW_LIMIT", "FAILURE_CODE", "FAILURE_NAME", "RISK_LEVEL", "RETEST_SEQ", "MES_UPLOADED" })
            Require(HasColumn(migConnection, column), "TC-26 迁移后缺少列：" + column);
        DataTable history = sqlite.Read("SELECT FAILURE_CODE, RISK_LEVEL, FAILURE_NAME, RETEST_SEQ FROM BusbarCompressionData WHERE SN='HISTORY'", migConnection);
        Require(history.Rows.Count == 1 && history.Rows[0].IsNull(0) && history.Rows[0].IsNull(1) && history.Rows[0].IsNull(2) && history.Rows[0].IsNull(3),
            "TC-26 历史行的新列必须全部为 NULL");
        _passed++;

        // TC-27 重复调用不重复 ALTER（缓存生效，且列数不变）
        int before = sqlite.Read("PRAGMA table_info(BusbarCompressionData)", migConnection).Rows.Count;
        Require(!string.IsNullOrEmpty(sqlite.CheckDataBase("MIG", "P", "HISTORY")), "TC-27 第二次迁移不应失败");
        int after = sqlite.Read("PRAGMA table_info(BusbarCompressionData)", migConnection).Rows.Count;
        Require(before == after, "TC-27 重复调用不应新增列，before=" + before + ", after=" + after);
        _passed++;

        // 准备一个标准工单库（含扫码建账行）
        string stdConnection = sqlite.CheckDataBase("STD", "P", "SN001");
        Require(!string.IsNullOrEmpty(stdConnection), "标准工单库创建失败");
        Execute(stdConnection, "INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,TAKEPHOTO1,TVInfo) VALUES('P','STD','SN001',1,'[DCW]PASS')");

        // TC-28 写入判定三列并能读回
        Require(sqlite.UpdateFailureClassification("STD", "P", "SN001", "RETEST_LIMIT", "NG2", "复测次数达上限"),
            "TC-28 UpdateFailureClassification 应成功");
        sqlite.NgJudgementRow row;
        Require(sqlite.TryLoadNgJudgementRow("STD", "P", "SN001", out row) && row != null, "TC-28 应能读到判定行");
        Require(row.FailureCode == "RETEST_LIMIT" && row.RiskLevel == "NG2" && row.FailureName == "复测次数达上限",
            "TC-28 三字段读回不一致：" + row.FailureCode + "/" + row.RiskLevel + "/" + row.FailureName);
        _passed++;

        // 同行禁止清除隔离。另起一行时允许保存合格的空字段。
        Require(!sqlite.UpdateFailureClassification("STD", "P", "SN001", null, null, null), "TC-29 禁止覆盖历史隔离");
        Require(sqlite.CREATENEWLINE("STD","P","CLEAN","1","SIM", DateTime.Now)
            && sqlite.UpdateFailureClassification("STD","P","CLEAN",null,null,null)
            && sqlite.TryLoadNgJudgementRow("STD","P","CLEAN",out row)
            && row.RiskLevel == null && row.FailureCode == null && row.FailureName == null, "TC-29 合格行");
        _passed++;

        // TC-30 无目标行 → INSERT 兜底
        Require(sqlite.UpdateFailureClassification("STD", "P", "SN_NO_ROW", "RETEST_LIMIT", "NG2", "复测次数达上限"),
            "TC-30 UPDATE 影响 0 行时应走 INSERT 兜底");
        Require(sqlite.TryLoadNgJudgementRow("STD", "P", "SN_NO_ROW", out row) && row != null && row.FailureCode == "RETEST_LIMIT",
            "TC-30 INSERT 兜底后应能读到判定行");
        _passed++;

        // TC-31 历史 NG2 锁定查询；NULL 行不计入
        Require(sqlite.HasRiskLevelNg2("STD", "P", "SN_NO_ROW"), "TC-31 存在 NG2 行时应返回 true");
        Require(!sqlite.HasRiskLevelNg2("STD", "P", "CLEAN"), "TC-31 只有 NULL 行时必须返回 false（SQL 三值逻辑）");
        Require(!sqlite.HasRiskLevelNg2("STD", "P", "SN_UNKNOWN"), "TC-31 无记录时应返回 false");
        _passed++;

        // 已归档行收到迟到前检回调时保持隔离。
        Require(!sqlite.UpdateTakePhoto1("STD", "P", "SN001", false), "TC-32 禁止迟到回调改写已判行");
        Require(sqlite.TryLoadNgJudgementRow("STD","P","SN001",out row) && row.TakePhoto1
            && row.RiskLevel == "NG2" && row.FailureCode == "RETEST_LIMIT", "TC-32 原证据应保留");
        _passed++;

        // TC-33 多测模式下写入/读取都锁定"非 IR 行"
        long acwId;
        using (var db = new SQLiteConnection(stdConnection))
        {
            db.Open();
            using (var command = new SQLiteCommand("INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,TAKEPHOTO1,TVInfo) VALUES('P','STD','SN002',1,'[ACW]PASS'); SELECT last_insert_rowid();", db))
                acwId = Convert.ToInt64(command.ExecuteScalar());
        }
        Execute(stdConnection, "INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,TAKEPHOTO1,TVInfo) VALUES('P','STD','SN002',1,'[IR] GD')");
        Require(sqlite.UpdateFailureClassification("STD", "P", "SN002", "AOI_NG", "NG4", "A1-5NG"), "TC-33 多测模式写入失败");
        Require(sqlite.TryLoadNgJudgementRow("STD", "P", "SN002", out row) && row != null && row.Id == acwId,
            "TC-33 判定行必须锁定最新的非 IR 行，actual Id=" + (row == null ? "null" : row.Id.ToString()) + ", expected=" + acwId);
        Require(row.FailureCode == "AOI_NG", "TC-33 非 IR 行应写入 FAILURE_CODE=AOI_NG");
        string irFailure = sqlite.ReadString("SELECT IFNULL(FAILURE_CODE,'') FROM BusbarCompressionData WHERE SN='SN002' AND TVInfo LIKE '[IR]%'", stdConnection);
        Require(string.IsNullOrEmpty(irFailure), "TC-33 IR 行不得被写入 FAILURE_CODE");
        _passed++;

        // ── TC-41 「本轮未测试」落库口径（修复 B 的核心断言，评审稿点名易错点）──
        // 机器人回 NG3 / MES 写"电测未测试"，本地库必须是 RISK_LEVEL=NG3 + FAILURE_CODE=NULL + FAILURE_NAME=电测未测试。
        // 绝对不能把 COMM_FAIL 写进 FAILURE_CODE：那是 High，会在下一次 CHECK 走"落库码优先"把产品锁死。
        Execute(stdConnection, "INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,TAKEPHOTO1,RES,TVInfo) VALUES('P','STD','SN_NOTESTED',1,-1,'')");
        Require(sqlite.UpdateFailureClassification("STD", "P", "SN_NOTESTED", null, "NG3", "电测未测试"),
            "TC-41 未测试落库应成功");
        sqlite.NgJudgementRow noTested;
        Require(sqlite.TryLoadNgJudgementRow("STD", "P", "SN_NOTESTED", out noTested) && noTested != null, "TC-41 应能读到判定行");
        Require(noTested.FailureCode == null, "TC-41 FAILURE_CODE 必须为 NULL，实际=" + (noTested.FailureCode ?? "NULL"));
        Require(noTested.RiskLevel == "NG3", "TC-41 RISK_LEVEL 必须为 NG3，实际=" + (noTested.RiskLevel ?? "NULL"));
        Require(noTested.FailureName == "电测未测试", "TC-41 FAILURE_NAME 必须为'电测未测试'，实际=" + (noTested.FailureName ?? "NULL"));
        // 复判不漂移：FAILURE_CODE 为空 → 分类器第①步不触发 → 仍是合格（NG3 只是"待复测"标注，不制造不良）
        NgJudgement retest = Rejudge(noTested);
        Require(!retest.HasFailure && retest.Risk == RiskLevel.None,
            "TC-41 未测试行复判不得漂移成不良，实际=" + retest);
        _passed++;

        // ── TC-42 「电测通讯异常」落库口径：与回包 NG2 一致的 COMM_FAIL/NG2，复判仍 NG2（不漂移）──
        Execute(stdConnection, "INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,TAKEPHOTO1,RES,TVMAXVOLTAGE,TVRESULT,TVInfo) VALUES('P','STD','SN_COMMFAIL',1,45,2700,1,'[ACW]通信异常：Fetch? 重试用尽')");
        Require(sqlite.UpdateFailureClassification("STD", "P", "SN_COMMFAIL", "COMM_FAIL", "NG2", "通讯异常"),
            "TC-42 通讯异常落库应成功");
        sqlite.NgJudgementRow commFail;
        Require(sqlite.TryLoadNgJudgementRow("STD", "P", "SN_COMMFAIL", out commFail) && commFail != null, "TC-42 应能读到判定行");
        Require(commFail.FailureCode == "COMM_FAIL" && commFail.RiskLevel == "NG2",
            "TC-42 应为 COMM_FAIL/NG2，实际=" + commFail.FailureCode + "/" + commFail.RiskLevel);
        NgJudgement commRetest = Rejudge(commFail);
        Require(commRetest.HasFailure && commRetest.Risk == RiskLevel.High,
            "TC-42 通讯异常行复判必须仍为 NG2，实际=" + commRetest);
        Require(sqlite.HasRiskLevelNg2("STD", "P", "SN_COMMFAIL"), "TC-42 通讯异常必须能被 HasRiskLevelNg2 锁定");
        _passed++;

        // ── TC-43 配置等级落库后复判不漂移：RISK_LEVEL=NG3 的 TV_AMP_ERROR（固定码表未收录）──
        Execute(stdConnection, "INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,TAKEPHOTO1,RES,TVMAXVOLTAGE,TVRESULT,TVInfo) VALUES('P','STD','SN_AMP',1,45,2700,0,'[ACW]ERROR')");
        Require(sqlite.UpdateFailureClassification("STD", "P", "SN_AMP", "TV_AMP_ERROR", "NG3", "功放板错误"),
            "TC-43 落库应成功");
        sqlite.NgJudgementRow ampRow;
        Require(sqlite.TryLoadNgJudgementRow("STD", "P", "SN_AMP", out ampRow) && ampRow != null, "TC-43 应能读到判定行");
        NgJudgement ampRejudge = Rejudge(ampRow);
        Require(ampRejudge.Risk == RiskLevel.Low,
            "TC-43 落库 NG3 的未收录码复判必须仍为 NG3（不得被固定码表翻成 NG2），实际=" + ampRejudge);
        _passed++;
    }

    /// <summary>同站重扫可能复用扫码行。前检完成后，已隔离产品仍须能按 SN 检索到高风险记录。</summary>
    private static void CheckRetestLock()
    {
        var first = new DateTime(2026, 12, 15, 10, 10, 10);
        foreach (int seconds in new[] { 15, 10, 3, 0 })
        {
            string sn = "REPEAT" + seconds;
            Require(sqlite.CREATENEWLINE("REPEAT", "P", sn, "1", "SIM", first)
                && sqlite.UpdateFailureClassification("REPEAT", "P", sn, "TV_SHORT", "NG2", "短路")
                && sqlite.HasRiskLevelNg2("REPEAT", "P", sn), sn + " 初始隔离记录");
            Require(sqlite.CREATENEWLINE("REPEAT", "P", sn, "1", "SIM", first.AddSeconds(seconds))
                && sqlite.UpdateTakePhoto1("REPEAT", "P", sn, true), sn + " 重扫和前检");
            Require(sqlite.HasRiskLevelNg2("REPEAT", "P", sn), "D4 " + seconds + " 秒重扫后历史 NG2 锁定丢失");
            int count;
            Require(sqlite.CheckAndCountEntry("REPEAT","P",sn,"ELECTRICAL",5,out count) == sqlite.EntryDecision.Locked,
                "D4 隔离品应在仪器启动前拦截");
            sqlite.NgJudgementRow latest;
            Require(sqlite.TryLoadNgJudgementRow("REPEAT","P",sn,out latest) && latest.RiskLevel == null
                && latest.TakePhoto1, "D4 新行应独立于历史行");
            _passed++;
            Console.WriteLine("PASS D4 " + seconds + "s");
        }
    }

    private static void CheckContention()
    {
        const string wo = "REPEAT";
        var now = DateTime.Now;
        Require(sqlite.CREATENEWLINE(wo,"P","NORMAL","1","SIM",now)
            && sqlite.CREATENEWLINE(wo,"P","NORMAL","1","SIM",now.AddSeconds(3)), "同站重复请求");
        string cs = sqlite.CheckDataBase(wo,"P","NORMAL");
        Require(sqlite.ReadString("SELECT COUNT(*) FROM BusbarCompressionData WHERE SN='NORMAL'",cs) == "1", "空白行去重");
        int n;
        using (var db = new SQLiteConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            {
                var task = System.Threading.Tasks.Task.Run(() => {
                    int c;
                    return sqlite.CheckAndCountEntry(wo,"P","NORMAL","ELECTRICAL",1,out c) == sqlite.EntryDecision.Allowed && c == 1;
                });
                System.Threading.Thread.Sleep(200);
                tx.Commit();
                Require(task.Wait(8000) && task.Result, "短写锁解除后应只计一次");
            }
            using (var tx = db.BeginTransaction())
            {
                Require(sqlite.CheckAndCountEntry(wo,"P","NORMAL","AOI",1,out n) == sqlite.EntryDecision.Unavailable,
                    "持续锁库需与超限区分");
                tx.Rollback();
            }
        }
        Require(sqlite.CheckAndCountEntry(wo,"P","NORMAL","ELECTRICAL",1,out n) == sqlite.EntryDecision.Limit && n==1, "电测上限");
        Require(sqlite.CheckAndCountEntry(wo,"P","NORMAL","AOI",1,out n) == sqlite.EntryDecision.Allowed && n==1, "解锁后 AOI 独立计数");
        Require(sqlite.ReadString("SELECT COUNT(*) FROM RetestEntryCounter WHERE SN LIKE 'REPEAT%'",cs) == "0", "历史锁定不计数");
        _passed++;
    }

    // 用触发器模拟写入失败，零行和执行异常必须走不同分支；恢复后重试同一行。
    private static void CheckFailedWrite()
    {
        string cs = sqlite.CheckDataBase("FAIL","P","NG");
        Require(sqlite.CREATENEWLINE("FAIL","P","NG","1","SIM",DateTime.Now), "故障注入前建账");
        Execute(cs, "CREATE TRIGGER deny BEFORE UPDATE ON BusbarCompressionData BEGIN SELECT RAISE(ABORT,'simulated failure'); END;");
        Require(!sqlite.UpdateFailureClassification("FAIL","P","NG","TV_SHORT","NG2","短路"), "注入失败应返回 false");
        Require(sqlite.ReadString("SELECT count(*) FROM BusbarCompressionData",cs) == "1", "禁止异常补空壳行");
        int count;
        Require(!Directory.Exists(Path.Combine("数据库","待核验NG2")), "写入失败只保留数据库诊断");
        Execute(cs, "DROP TRIGGER deny");
        Require(sqlite.UpdateFailureClassification("FAIL","P","NG","TV_SHORT","NG2","短路")
            && sqlite.CheckAndCountEntry("FAIL","P","NG","ELECTRICAL",5,out count) == sqlite.EntryDecision.Locked, "库恢复后重试写入并拦截");
        Require(sqlite.CheckAndCountEntry("FAIL","P","OTHER","ELECTRICAL",5,out count) == sqlite.EntryDecision.Allowed, "其他产品继续");
        Require(sqlite.CheckAndCountEntry("ABSENT","P","OTHER","ELECTRICAL",5,out count) == sqlite.EntryDecision.Unavailable, "缺库不可自动放行");
        _passed++;
    }

    private static int Main(string[] args)
    {
        try
        {
            Require(args != null && args.Length >= 1, "缺少临时目录参数");
            TestSchemaAndClassification(args[0]);
            CheckRetestLock();
            CheckContention();
            CheckFailedWrite();
            Console.WriteLine("PASS: NG database smoke " + _passed + " cases (schema / retest / contention)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
