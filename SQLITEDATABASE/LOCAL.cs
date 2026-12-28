using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Data.SQLite;
using System.Security.Policy;
using System.IO;
using System.Reflection.Emit;
using System.Diagnostics; // 添加Stopwatch用于性能计时
using System.Threading; // 添加Thread用于获取线程ID
using System.Globalization; // 使用InvariantCulture格式化浮点数，避免小数点逗号导致SQL解析失败

namespace SQLITEDATABASE
{
    // ============================================================================
    //  !!! 并发模型与三条硬规矩（本地 SQLite 工单库并发兜底，2026-12-28）!!!
    //  流水线多线程（扫码、拍照留底、耐压1/2、CHECK1、CHECK2、PLC 轮询、点检、双Y）
    //  同时读写同一个「数据库\{WOCODE}.db」。SQLite 默认 rollback journal 模式下，
    //  写事务会阻塞读，且上层曾把「查询失败」误当「记录不存在」判 NG1。
    //  本类负责全部工单库 SQL 执行与锁兜底，任何调用方不得绕过本类直接拼连接串。
    //
    //  硬规矩 1：读写一律走本类（连接串唯一构造入口 BuildWorkOrderConnectionString），
    //            禁止各调用点自拼 Data Source / Default Timeout。
    //  硬规矩 2：查到 / 真没记录 / 查询失败（locked/busy）三种结果必须分开；
    //            真没记录立即按原口径走，绝不重试；仅锁/查询失败单次等待设计 2 秒（实际驱动超调约 3 秒封顶）。
    //  硬规矩 3：持进程内串行锁期间，禁止调用 PLC、MES Oracle、界面 Dispatcher
    //            和长时间文件操作；日志只写独立文件（锁序恒为 串行锁 -> dbFileLocker -> 日志锁）。
    //  架构与实测证据：doc/本地数据库并发与架构说明.md
    //  实施与回归证据：doc/需求实施-数据库并发兜底-2026-12-28/
    // ============================================================================
    public partial class sqlite
    {
        private static object perfLogLocker = new object(); //性能日志文件锁
        private static object errorLogLocker = new object(); //数据库异常日志文件锁
        private static object dbFileLocker = new object(); //数据库文件操作锁（仅保护建库/补列，保留）

        #region 并发兜底基础设施（进程内按库串行锁 / 统一连接串 / 锁等待与计数）

        /// <summary>单次直连语句的 busy_timeout（ms）。注意：连接串 Default Timeout 不设置 busy_timeout，必须显式 PRAGMA。</summary>
        private const int DbBusyTimeoutMs = 2000;

        /// <summary>
        /// 锁等待档位（ms）：单次等待设计 2 秒、不多轮重试（主人 2026-12-28 定口径）。
        /// 忙等本身连续等锁释放，多轮重试只会叠加驱动超调；四家复审实测实际约 3.2 秒封顶。
        /// 命令超时粒度为整秒，故与 CommandTimeout 同步为 2 秒；实测 PRAGMA 忙等实际耗时长于设计值（约 3.2 秒），以实测为准。
        /// 双Y落库 InsertDualYTestAttempt 自带重试为已知例外，本批不改，见架构说明。
        /// </summary>
        private static readonly int[] DbLockBusyMs = new int[] { 2000 };

        /// <summary>按工单库文件绝对路径区分的进程内串行锁；不同工单互不阻塞。</summary>
        private static readonly ConcurrentDictionary<string, object> _dbGates =
            new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private static long _dbLockRetrySuccessCount;
        private static long _dbLockExhaustedCount;

        /// <summary>读取累计锁等待成功/等待耗尽次数，供日志与离线测试核对。</summary>
        public static void GetDbLockCounters(out long retrySuccess, out long exhausted)
        {
            retrySuccess = Interlocked.Read(ref _dbLockRetrySuccessCount);
            exhausted = Interlocked.Read(ref _dbLockExhaustedCount);
        }

        /// <summary>
        /// 可重入串行锁租约：Monitor 按线程可重入，覆盖 CREATENEWLINE -> ClearTvResultPendingCommit
        /// 及 Check1/Check2 -> Read 等同线程嵌套调用，不产生自死锁。
        /// </summary>
        private sealed class DbGateLease : IDisposable
        {
            private readonly object _gate;
            private bool _released;

            internal DbGateLease(object gate)
            {
                _gate = gate;
                Monitor.Enter(gate);
            }

            public void Dispose()
            {
                if (_released) return;
                _released = true;
                Monitor.Exit(_gate);
            }
        }

        private static IDisposable EnterDbGate(string dbPath)
        {
            string key = string.IsNullOrWhiteSpace(dbPath) ? "DEFAULT" : Path.GetFullPath(dbPath);
            return new DbGateLease(_dbGates.GetOrAdd(key, _ => new object()));
        }

        private static IDisposable EnterWorkOrderGate(string wocode)
        {
            return EnterDbGate(GetWorkOrderDbPath(wocode));
        }

        private static IDisposable EnterConnectionGate(string connstring)
        {
            return EnterDbGate(GetDbPathFromConnectionString(connstring));
        }

        private static string GetWorkOrderDbPath(string wocode)
        {
            return Path.Combine(Environment.CurrentDirectory, "数据库", $"{wocode}.db");
        }

        private static string GetDbPathFromConnectionString(string connstring)
        {
            try
            {
                var builder = new SQLiteConnectionStringBuilder(connstring);
                if (!string.IsNullOrWhiteSpace(builder.DataSource))
                    return Path.GetFullPath(builder.DataSource);
            }
            catch { }
            return connstring ?? "DEFAULT";
        }

        /// <summary>
        /// 工单库连接串唯一构造入口：所有 SQLite 连接串只允许由此构造，禁止调用点自拼。
        /// 实测连接串 Default Timeout 不设置 busy_timeout，仅保留兼容；真正等待靠 Open 后显式 PRAGMA。
        /// </summary>
        private static string BuildWorkOrderConnectionString(string dbPath, bool readOnly = false, bool failIfMissing = true)
        {
            string fullPath = Path.GetFullPath(dbPath);
            return readOnly
                ? $"Data Source={fullPath};Read Only=True;FailIfMissing=True;Pooling=false;Default Timeout={DbBusyTimeoutMs / 1000}"
                : $"Data Source={fullPath};Pooling=true;FailIfMissing={(failIfMissing ? "true" : "false")};Default Timeout={DbBusyTimeoutMs / 1000}";
        }

        /// <summary>判定读取的三种语义。严禁把 QueryFailed 合并到 NoRows。</summary>
        public enum DbQueryState
        {
            /// <summary>查询成功且至少 1 行。</summary>
            Found = 0,
            /// <summary>查询成功但 0 行：真没记录，立即按既有口径走，不重试。</summary>
            NoRows = 1,
            /// <summary>查询执行失败（含 locked/busy 等待耗尽）：与记录不存在分开记录。</summary>
            QueryFailed = 2
        }

        /// <summary>识别 SQLite locked/busy（含 SQLiteErrorCode.SQLITE_BUSY=5 / SQLITE_LOCKED=6）。</summary>
        private static bool IsSqliteLockException(Exception ex)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                string msg = cur.Message ?? string.Empty;
                if (msg.IndexOf("locked", StringComparison.OrdinalIgnoreCase) >= 0
                    || msg.IndexOf("busy", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                var codeProp = cur.GetType().GetProperty("ErrorCode");
                if (codeProp != null)
                {
                    try
                    {
                        int code = Convert.ToInt32(codeProp.GetValue(cur, null), CultureInfo.InvariantCulture);
                        if (code == 5 || code == 6) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        private sealed class LockRetryResult<T>
        {
            public T Value;
            public bool Success;
            public int RetryCount;
            public string FailureReason;
            public long ElapsedMs;
        }

        private static void WriteLockRetrySuccessLog(string opName, string sn, string wocode,
            long elapsedMs, int retries)
        {
            long ok, exhausted;
            GetDbLockCounters(out ok, out exhausted);
            WriteErrorLog($"[追踪]锁等待成功-{opName}",
                $"操作={opName}, 线程ID={Thread.CurrentThread.ManagedThreadId}, SN={sn ?? string.Empty}, 工单={wocode ?? string.Empty}, " +
                $"耗时={elapsedMs}ms, 累计锁等待成功={ok}, 累计锁等待耗尽={exhausted}",
                sn, wocode);
        }

        private static void WriteLockFailureLog(string opName, string sn, string wocode,
            long elapsedMs, int retries, string reason, bool isLockExhausted)
        {
            long ok, exhausted;
            GetDbLockCounters(out ok, out exhausted);
            string tag = isLockExhausted
                ? $"[数据库异常]锁等待耗尽-{opName}"
                : $"[数据库异常]执行失败-{opName}";
            WriteErrorLog(tag,
                $"操作={opName}, 线程ID={Thread.CurrentThread.ManagedThreadId}, SN={sn ?? string.Empty}, 工单={wocode ?? string.Empty}, " +
                $"耗时={elapsedMs}ms, 累计锁等待成功={ok}, 累计锁等待耗尽={exhausted}, 原因={reason}",
                sn, wocode);
        }

        /// <summary>直连路径锁失败计数：与统一执行器共用耗尽计数与日志标签，每日统计不漏。</summary>
        private static void NoteDirectLockFailure(string opName, string sn, string wocode, Exception ex)
        {
            if (!IsSqliteLockException(ex)) return;
            Interlocked.Increment(ref _dbLockExhaustedCount);
            WriteLockFailureLog(opName, sn, wocode, 0, 0, $"直连路径锁等待耗尽（设计2秒）: {ex.Message}", true);
        }

        /// <summary>
        /// 统一锁等待执行器：单次等待设计 2 秒、不多轮重试，四家复审实测实际约 3.2 秒封顶
        /// （此前多轮重试实际等 5.5~7.1 秒，主人 2026-12-28 定口径压缩到设计 2 秒）。
        /// 重要实测（System.Data.SQLite 1.0.119）：连接串中的 Default Timeout 不会设置 busy_timeout，
        /// 且连接池复用连接会把 busy_timeout 重置为 0，因此每次 Open 后必须显式执行 PRAGMA busy_timeout，
        /// 并把命令 CommandTimeout 同步为同档整秒，两档位保持一致；实测忙等实际约 3.2 秒封顶。
        /// 非锁异常不重试，直接返回 Success=false 并记录原因。
        /// </summary>
        private static LockRetryResult<T> ExecuteWithLockRetry<T>(
            string connstring, string opName, string sn, string wocode,
            Func<SQLiteConnection, int, T> execute)
        {
            var result = new LockRetryResult<T>();
            var sw = Stopwatch.StartNew();
            for (int attempt = 0; attempt < DbLockBusyMs.Length; attempt++)
            {
                int busyMs = DbLockBusyMs[attempt];
                try
                {
                    using (var conn = new SQLiteConnection(connstring))
                    {
                        ApplyBusyTimeout(conn, busyMs);
                        result.Value = execute(conn, busyMs);
                        result.Success = true;
                        result.RetryCount = attempt;
                        sw.Stop();
                        result.ElapsedMs = sw.ElapsedMilliseconds;
                        if (attempt > 0)
                        {
                            Interlocked.Increment(ref _dbLockRetrySuccessCount);
                            WriteLockRetrySuccessLog(opName, sn, wocode, result.ElapsedMs, attempt);
                        }
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    if (!IsSqliteLockException(ex))
                    {
                        sw.Stop();
                        result.RetryCount = attempt;
                        result.ElapsedMs = sw.ElapsedMilliseconds;
                        result.FailureReason = $"非锁异常: {ex.GetType().Name}: {ex.Message}";
                        WriteLockFailureLog(opName, sn, wocode, result.ElapsedMs, attempt, result.FailureReason, false);
                        return result;
                    }

                    if (attempt == DbLockBusyMs.Length - 1)
                    {
                        sw.Stop();
                        result.RetryCount = attempt;
                        result.ElapsedMs = sw.ElapsedMilliseconds;
                        result.FailureReason = $"数据库锁等待耗尽（设计2秒）: {ex.Message}";
                        Interlocked.Increment(ref _dbLockExhaustedCount);
                        WriteLockFailureLog(opName, sn, wocode, result.ElapsedMs, attempt, result.FailureReason, true);
                        return result;
                    }

                    result.RetryCount = attempt + 1;
                }
            }
            return result;
        }

        /// <summary>
        /// 打开连接并显式施加 PRAGMA busy_timeout（默认 2000ms）。
        /// System.Data.SQLite 1.0.119 不会从连接串 Default Timeout 设置 busy_timeout，
        /// 且连接池复用会把 busy_timeout 归零，故每次 Open 后必须单独执行 PRAGMA。
        /// </summary>
        private static void ApplyBusyTimeout(SQLiteConnection conn, int busyTimeoutMs = DbBusyTimeoutMs)
        {
            conn.Open();
            using (var pragma = new SQLiteCommand($"PRAGMA busy_timeout={busyTimeoutMs}", conn))
                pragma.ExecuteNonQuery();
        }

        /// <summary>读取并区分「查到 / 真没记录 / 查询失败」；读库撞锁单次等待设计2秒。</summary>
        private static DbQueryState ReadByState(string sql, string connstring, string opName,
            string sn, string wocode, out DataTable dt)
        {
            dt = null;
            using (EnterConnectionGate(connstring))
            {
                var result = ExecuteWithLockRetry<DataTable>(connstring, opName, sn, wocode, (conn, busyMs) =>
                {
                    using (var oda = new SQLiteDataAdapter(sql, conn))
                    {
                        oda.SelectCommand.CommandTimeout = Math.Max(1, (busyMs + 999) / 1000);
                        var table = new DataTable();
                        oda.Fill(table);
                        return table;
                    }
                });
                if (!result.Success) return DbQueryState.QueryFailed;
                dt = result.Value;
                return dt != null && dt.Rows.Count > 0 ? DbQueryState.Found : DbQueryState.NoRows;
            }
        }

        /// <summary>读取首行首列字符串并区分三态；不重试「真没记录」。</summary>
        private static DbQueryState ReadStringByState(string sql, string connstring, string opName,
            string sn, string wocode, out string value)
        {
            value = null;
            using (EnterConnectionGate(connstring))
            {
                var result = ExecuteWithLockRetry<string>(connstring, opName, sn, wocode, (conn, busyMs) =>
                {
                    using (var cmd = new SQLiteCommand(sql, conn))
                    {
                        cmd.CommandTimeout = Math.Max(1, (busyMs + 999) / 1000);
                        using (var reader = cmd.ExecuteReader())
                        {
                            return reader.Read() ? Convert.ToString(reader.GetValue(0)) : null;
                        }
                    }
                });
                if (!result.Success) return DbQueryState.QueryFailed;
                value = result.Value;
                return value == null ? DbQueryState.NoRows : DbQueryState.Found;
            }
        }

        #endregion

        /// <summary>
        /// UI层注入的日志回调：用于将SQLite相关提示输出到界面（例如调用主程序的 writeLog）。
        /// 说明：SQLITEDATABASE 项目不应直接依赖 UI 项目，通过委托回调保持分层与依赖方向正确。
        /// </summary>
        public static Action<string> UiLog { get; set; }

        /// <summary>
        /// 电测过程数据快照。
        /// 双Y流程结束归档从本地 SQLite 读取 ACW/DCW 行后上传 MES，避免界面异步刷新影响最终过程数据。
        /// </summary>
        public sealed class ElectricalTestProcessRow
        {
            public long Id { get; set; }
            public string TestMode { get; set; }
            public bool TakePhoto1 { get; set; }
            public float Res { get; set; }
            public float TVMaxVoltage { get; set; }
            /// <summary>DCW 保压两秒后的最大采样电压，单位 V；历史记录和无有效采样时为空。</summary>
            public float? DCStableMaxVoltage { get; set; }
            /// <summary>DCW 保压两秒后的最大采样电流原始值（未换算，单位按仪器报文口径待确认）；历史记录和无有效采样时为空。</summary>
            public float? DCStableMaxCurrent { get; set; }
            /// <summary>本行测试模式对应的 MES 设定电流上限，单位 mA；未下发或非 ACW/DCW 行为空。</summary>
            public float? CurrentHighLimit { get; set; }
            /// <summary>本行测试模式对应的 MES 设定电流下限，单位 mA；未下发或非 ACW/DCW 行为空。</summary>
            public float? CurrentLowLimit { get; set; }
            public float TVMaxCurrent { get; set; }
            public string TVMeterID { get; set; }
            public string TVInfo { get; set; }
            public bool TVResult { get; set; }
            public UInt32 PressureMax { get; set; }
            public UInt32 PressureAverage { get; set; }
            public UInt32 PressureMin { get; set; }
            public bool PressureResult { get; set; }
            public bool TakePhoto2 { get; set; }
            /// <summary>标准产线 AOI 字段是否已经写入；用于 MES 区分待检测和已有外观判定。</summary>
            public bool HasTakePhoto2 { get; set; }
        }

        /// <summary>
        /// 本轮扫码行的可空快照。
        /// 与 <see cref="ElectricalTestProcessRow"/> 不同，所有实测/电测字段保留 NULL 语义：
        /// 未测轮次上传 MES 时不能把本地 NULL 误转成 0。
        /// </summary>
        public sealed class NullableAttemptSnapshotRow
        {
            public long Id { get; set; }
            public string StationCode { get; set; }
            public string EquipmentId { get; set; }
            public string PartNoId { get; set; }
            public string WoCode { get; set; }
            public string Sn { get; set; }
            public bool? TakePhoto1 { get; set; }
            public float? Res { get; set; }
            public float? TVMaxVoltage { get; set; }
            public float? DCStableMaxVoltage { get; set; }
            public float? DCStableMaxCurrent { get; set; }
            public float? CurrentHighLimit { get; set; }
            public float? CurrentLowLimit { get; set; }
            public float? TVMaxCurrent { get; set; }
            public string TVMeterID { get; set; }
            public string TVInfo { get; set; }
            public bool? TVResult { get; set; }
            public UInt32? PressureMax { get; set; }
            public UInt32? PressureAverage { get; set; }
            public UInt32? PressureMin { get; set; }
            public bool? PressureResult { get; set; }
            public bool? TakePhoto2 { get; set; }
            public string FailureCode { get; set; }
            public string RiskLevel { get; set; }
            public string FailureName { get; set; }
        }

        /// <summary>
        /// 「已测待落库」持久状态行：仪器真测返回后、结果落库前登记，结果成功落到本轮行后清除。
        /// 可扛程序重启，供 CHECK1 识别「真测过但结果丢失」并兜底判 NG2（TV_RESULT_LOST）。
        /// </summary>
        public sealed class TvResultPendingCommitRow
        {
            public string Sn { get; set; }
            public string WoCode { get; set; }
            public string TestMode { get; set; }
            public long AttemptRowId { get; set; }
            public string RegisteredAt { get; set; }
            public string StationLabel { get; set; }
        }

        /// <summary>
        /// SQLite模块专用错误日志
        /// 独立文件存储，便于问题定位和统计分析
        /// 输出路径：
        /// - 异常：日志\数据库异常\{日期}.txt
        /// - 追踪/信息：日志\数据库追踪\{日期}.txt
        /// </summary>
        public static void WriteErrorLog(string tag, string message, string sn = "", string wocode = "")
        {
            try
            {
                DateTime now = DateTime.Now;

                // 规范化 tag：调用方历史上会传入 “[追踪]xxx”/“[数据库异常]xxx”/“UPDATETV_EXCEPTION”等多种风格，统一成单一格式，便于检索与统计
                string normalizedTag = NormalizeDbLogTag(tag, out string category);
                bool isTrace = IsDbTraceCategory(category);

                // 目录分流：把追踪/信息/数据缺失等从“数据库异常”中剥离，避免异常日志被噪声污染
                string subDir = isTrace ? "数据库追踪" : "数据库异常";
                string filename = $"{Environment.CurrentDirectory}\\日志\\{subDir}\\{now.ToString("yyyyMMdd")}.txt";
                string dir = Path.GetDirectoryName(filename);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                StringBuilder logBuilder = new StringBuilder();
                logBuilder.Append($"[{now.ToString("yyyy-MM-dd HH:mm:ss.fff")}]");
                logBuilder.Append($"[{normalizedTag}]");
                if (!string.IsNullOrEmpty(sn))
                {
                    logBuilder.Append($"[SN:{sn}]");
                }
                if (!string.IsNullOrEmpty(wocode))
                {
                    logBuilder.Append($"[WO:{wocode}]");
                }
                logBuilder.Append($" {message}");

                lock (errorLogLocker)
                {
                    using (StreamWriter sw = new StreamWriter(filename, true, Encoding.UTF8))
                    {
                        sw.WriteLine(logBuilder.ToString());
                        sw.Close();
                    }
                }
            }
            catch
            {
                // 日志写入失败不应影响业务
            }
        }

        /// <summary>
        /// 规范化数据库日志 tag，并提取分类（如“追踪/数据库异常/数据缺失”等）。
        /// 目标：不改变日志整体格式，只把 tag 统一成可检索的稳定形态。
        /// </summary>
        private static string NormalizeDbLogTag(string tag, out string category)
        {
            category = string.Empty;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return "UNSPECIFIED";
            }

            string trimmed = tag.Trim();

            // 提取开头的 “[分类]” 前缀
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                int closeIndex = trimmed.IndexOf(']');
                if (closeIndex > 1)
                {
                    category = trimmed.Substring(1, closeIndex - 1).Trim();
                    string rest = trimmed.Substring(closeIndex + 1).Trim();
                    rest = rest.Replace("[", string.Empty).Replace("]", string.Empty).Trim();

                    if (string.IsNullOrEmpty(rest))
                    {
                        return category;
                    }

                    return $"{category}-{rest}";
                }
            }

            // 没有分类前缀的，清理掉意外的括号后直接返回
            return trimmed.Replace("[", string.Empty).Replace("]", string.Empty);
        }

        /// <summary>
        /// 判断是否属于“数据库追踪”类别（非异常）。
        /// </summary>
        private static bool IsDbTraceCategory(string category)
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                return false;
            }

            // 这些类型在现有代码里用于诊断/业务判定/信息记录，不应混入“数据库异常”目录
            switch (category.Trim())
            {
                case "追踪":
                case "调试信息":
                case "数据库信息":
                case "数据缺失":
                case "数据异常":
                case "业务判定":
                case "双测模式":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 记录压力阈值判定追踪日志（合格与不合格均落盘），路径与阻值追踪相同（日志\数据库追踪\{yyyyMMdd}.txt）。
        /// 判定口径与 UpdatePressure 一致：最大压力不超过上限，最小压力不低于下限。
        /// 本日志只追溯压力落库瞬间的阈值结论，不单独发送机器人回包；最终 OK/NG2/NG3 分流以本阶段综合校验返回码为准。
        /// </summary>
        /// <param name="stageTag">流程阶段标识，如 CHECK1、点检CHECK1、双Y-工位1流程结束。</param>
        /// <param name="pressureMax">最大压力，单位与 PLC/数据库 PRESSURE_MAX 一致。</param>
        /// <param name="pressureMin">最小压力，单位与 PLC/数据库 PRESSURE_MIN 一致。</param>
        /// <param name="pressureAverage">平均压力，单位与 PLC/数据库 PRESSURE_AVERAGE 一致。</param>
        /// <param name="maxLimit">压力上限阈值，来自过程参数 PressureParamter.Max_Pressure。</param>
        /// <param name="minLimit">压力下限阈值，来自过程参数 PressureParamter.Min_Pressure。</param>
        /// <param name="pressureResult">当前压力阈值是否合格；与即将或已经写入的 PRESSURE_RESULT 一致。</param>
        /// <param name="sn">产品 SN，便于按条码检索。</param>
        /// <param name="wocode">批次号，便于按工单检索。</param>
        public static void WritePressureThresholdTrace(
            string stageTag,
            float pressureMax,
            float pressureMin,
            float pressureAverage,
            float maxLimit,
            float minLimit,
            bool pressureResult,
            string sn = "",
            string wocode = "")
        {
            string rangeText =
                $"Max={FormatSqlNumber(pressureMax)}, Min={FormatSqlNumber(pressureMin)}, Avg={FormatSqlNumber(pressureAverage)}，阈值=[{FormatSqlNumber(minLimit)},{FormatSqlNumber(maxLimit)}]";
            string detail;
            string tagSuffix;
            if (pressureResult)
            {
                tagSuffix = "压力阈值判定合格";
                detail =
                    $"压力合格；{rangeText}；已落库PRESSURE_RESULT=1。本条仅记录压力阈值落库结论，不单独发送机器人回包，最终分流以本阶段综合校验返回码为准";
            }
            else
            {
                var reasons = new List<string>();
                if (pressureMax > maxLimit)
                {
                    reasons.Add($"Max={FormatSqlNumber(pressureMax)} > maxLimit={FormatSqlNumber(maxLimit)}");
                }
                if (pressureMin < minLimit)
                {
                    reasons.Add($"Min={FormatSqlNumber(pressureMin)} < minLimit={FormatSqlNumber(minLimit)}");
                }
                if (reasons.Count == 0)
                {
                    reasons.Add($"PRESSURE_RESULT=0，{rangeText}");
                }

                tagSuffix = "压力阈值判定不合格";
                detail =
                    $"压力不合格；{string.Join("; ", reasons)}；已落库PRESSURE_RESULT=0。本条仅记录压力阈值落库结论，不单独发送机器人回包，最终分流以本阶段综合校验返回码为准（耐压未形成有效结果时综合校验会优先按压力回 NG3）";
            }

            WriteErrorLog($"[追踪]{stageTag}-{tagSuffix}", detail, sn, wocode);
        }

        /// <summary>
        /// 添加SQLite操作性能诊断日志方法
        /// 写入性能诊断日志到独立文件
        /// </summary>
        private static void WritePerfLog(string tag, string message, long? elapsedMs = null, string extraInfo = null)
        {
            try
            {
                int threadId = Thread.CurrentThread.ManagedThreadId;
                string threadName = Thread.CurrentThread.Name ?? $"Thread-{threadId}";

                // 检测是否为异常耗时（超过1秒）
                bool isAbnormalTime = elapsedMs.HasValue && elapsedMs.Value > 1000;
                string perfLevel = isAbnormalTime ? "PERF-异常" : "PERF";

                StringBuilder logBuilder = new StringBuilder();
                logBuilder.Append($"[{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")}]");
                logBuilder.Append($"[{threadName}]");
                logBuilder.Append($"[SQLITE_{tag}]");
                logBuilder.Append($"[{perfLevel}]");
                logBuilder.Append($"[LOCAL_DB] {message}");

                if (elapsedMs.HasValue)
                {
                    string timeDisplay = isAbnormalTime ?
                        $"耗时={elapsedMs.Value}ms[异常!!!]" :
                        $"耗时={elapsedMs.Value}ms";
                    logBuilder.Append($" | {timeDisplay}");
                }

                if (!string.IsNullOrEmpty(extraInfo))
                {
                    logBuilder.Append($" | {extraInfo}");
                }

                string logContent = logBuilder.ToString();

                string filename = $"{Environment.CurrentDirectory}\\日志\\性能诊断\\{DateTime.Now.ToString("yyyyMMdd")}_performance.log";
                string dir = Path.GetDirectoryName(filename);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                lock (perfLogLocker)
                {
                    using (StreamWriter sw = new StreamWriter(filename, true, Encoding.UTF8))
                    {
                        sw.WriteLine(logContent);
                        sw.Close();
                    }
                }
            }
            catch
            {
                // 性能日志失败不应影响业务
            }
        }

        /// <summary>
        /// 创建新的产品记录到本地SQLite数据库
        /// 业务逻辑：当产品扫码进站时，初始化该产品的测试记录
        /// 同站同设备 10 秒内仅复用未判定、无耐压结果的最新占位行；已归档行保留原隔离证据。
        /// </summary>
        /// <param name="WOCODE">工单号</param>
        /// <param name="PARTNOID">产品料号</param>
        /// <param name="SN">产品序列号</param>
        /// <param name="STATIONCODE">工站代码</param>
        /// <param name="EQUIPMENTID">设备ID</param>
        /// <param name="dt">操作时间</param>
        /// <returns>创建成功或已存在返回true，失败返回false</returns>
        public static bool CREATENEWLINE(string WOCODE, string PARTNOID, string SN, String STATIONCODE, string EQUIPMENTID, DateTime dt)
        {
            // 进程内按工单库串行；同线程嵌套 ClearTvResultPendingCommit 由 Monitor 可重入支持。
            using (EnterWorkOrderGate(WOCODE))
            {
                Stopwatch swTotal = Stopwatch.StartNew(); // 总执行时间计时器
                try
                {
                    Stopwatch sw1 = Stopwatch.StartNew();
                    string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                    sw1.Stop();
                    WritePerfLog("CHECKDATABASE", "CheckDataBase完成", sw1.ElapsedMilliseconds);

                    if (string.IsNullOrEmpty(_connstr))
                    {
                        WriteErrorLog("[追踪]CREATENEWLINE-连接串为空",
                            "CheckDataBase返回空字符串，无法继续",
                            SN, WOCODE);
                        return false;
                    }

                    // 只有同站最新的未判定占位行允许去重。已判定的行保存历史隔离证据，重扫必须另起一轮。
                    // INSERT ... WHERE NOT EXISTS 是幂等 SQL；锁等待后同一条语句不会产生重复行。
                    const string sql = @"INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,EQUIPMENTID,STATIONCODE,DATETIME)
                        SELECT @part,@wo,@sn,@machine,@station,@stamp
                        WHERE NOT EXISTS (
                            SELECT 1 FROM BusbarCompressionData
                            WHERE ID=(SELECT MAX(ID) FROM BusbarCompressionData WHERE SN=@sn)
                              AND PARTNOID=@part AND WOCODE=@wo AND EQUIPMENTID=@machine AND STATIONCODE=@station
                              AND DATETIME BETWEEN @start AND @stamp
                              AND RISK_LEVEL IS NULL AND FAILURE_CODE IS NULL AND FAILURE_NAME IS NULL
                              AND (TVInfo IS NULL OR TRIM(TVInfo)=''))";
                    var result = ExecuteWithLockRetry(_connstr, "CREATENEWLINE", SN, WOCODE, (connection, busyMs) =>
                    {
                        using (var cmd = new SQLiteCommand(sql, connection))
                        {
                            cmd.CommandTimeout = Math.Max(1, busyMs / 1000);
                            cmd.Parameters.AddWithValue("@part", PARTNOID);
                            cmd.Parameters.AddWithValue("@wo", WOCODE);
                            cmd.Parameters.AddWithValue("@sn", SN);
                            cmd.Parameters.AddWithValue("@machine", EQUIPMENTID);
                            cmd.Parameters.AddWithValue("@station", STATIONCODE);
                            cmd.Parameters.AddWithValue("@stamp", dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                            cmd.Parameters.AddWithValue("@start", dt.AddSeconds(-10).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                            int inserted = cmd.ExecuteNonQuery();
                            // 新扫码建行即进入新一轮；清除上一轮未处理的「已测待落库」状态，防止跨轮误触发。
                            // 该调用与 CREATENEWLINE 同线程同库，串行锁可重入，不会自死锁。
                            if (inserted > 0) ClearTvResultPendingCommit(WOCODE, PARTNOID, SN);
                            return inserted;
                        }
                    });
                    if (result.Success) return true;

                    WriteErrorLog("[数据库异常]CREATENEWLINE-创建记录失败",
                        $"创建新记录失败；操作=CREATENEWLINE, 线程ID={Thread.CurrentThread.ManagedThreadId}, " +
                        $"耗时={swTotal.ElapsedMilliseconds}ms, 本次重试={result.RetryCount}次, 原因={result.FailureReason}",
                        SN, WOCODE);
                    return false;
                }
                catch (Exception ex)
                {
                    WriteErrorLog("[数据库异常]CREATENEWLINE-创建记录失败",
                        $"创建新记录时发生异常: {ex.Message}, 耗时={swTotal.ElapsedMilliseconds}ms",
                        SN, WOCODE);
                }
                return false;
            }
        }

        /// <summary>
        /// 读取本轮最新非 IR 行的前检结论。普通件只有明确回图成功才进入电测；
        /// 已归档的 NG1 或拦截占位同样跳过，防止双测第二项误启动。
        /// </summary>
        /// <param name="wo">PLC 当前工单。</param>
        /// <param name="part">工单料号。</param>
        /// <param name="sn">当前工位产品序列号。</param>
        /// <returns>有效前检通过且本轮允许继续测试时为 true。</returns>
        public static bool HasPassedPrecheck(string wo, string part, string sn)
        {
            if (string.IsNullOrWhiteSpace(wo) || string.IsNullOrWhiteSpace(sn)) return false;
            NgJudgementRow row;
            return TryLoadNgJudgementRow(wo, part, sn, out row) && AllowsElectricalTest(row);
        }

        /// <summary>首项失败后，后续耐压与 IR 触发共用本轮跳过依据。</summary>
        /// <param name="row">本轮最新非 IR 行。</param>
        /// <returns>前检通过且当前行没有拦截或失败证据时为 true。</returns>
        public static bool AllowsElectricalTest(NgJudgementRow row)
        {
            return row != null && row.TakePhoto1
                && (string.IsNullOrWhiteSpace(row.TvInfo) || row.TvResult)
                && row.RiskLevel != "NG1" && row.RiskLevel != "NG2" && row.RiskLevel != "NG4";
        }

        /// <summary>普通产品入口的核验结果。设备异常独立于质量隔离，便于单件复核。</summary>
        public enum EntryDecision
        {
            Allowed, Locked, Limit, Unavailable
        }

        /// <summary>
        /// 在同一写事务内查隔离记录、检查上限并计数。SQLite 短时争用由驱动限时等待，
        /// 已锁定及超限产品均保留原次数，读写异常交给工位按设备异常处理。
        /// </summary>
        /// <param name="WOCODE">扫码工单，隔离范围限该工单库。</param>
        /// <param name="PARTNOID">工单对应的产品料号。</param>
        /// <param name="SN">本轮产品序列号。</param>
        /// <param name="processScope">电测和 AOI 各自计数。</param>
        /// <param name="maxEntryCount">工艺允许的总入口次数，包含首测。</param>
        /// <param name="entryCount">本类别已放行次数，历史隔离或异常时为零。</param>
        /// <returns>只有 Allowed 表示本次计数已提交。</returns>
        public static EntryDecision CheckAndCountEntry(string WOCODE, string PARTNOID, string SN,
            string processScope, int maxEntryCount, out int entryCount)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            entryCount = 0;
            // 已建账工单的入口只允许打开既有库，防止缺失的历史库被空模板替代。
            if (!File.Exists(Path.Combine(Environment.CurrentDirectory, "数据库", WOCODE + ".db")))
            {
                WriteErrorLog("[数据库异常]入口工单库缺失", $"类别={processScope}", SN, WOCODE);
                return EntryDecision.Unavailable;
            }
            string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
            if (string.IsNullOrEmpty(cs)) return EntryDecision.Unavailable;
            string step = "打开工单库并获取事务锁";
            try
            {
                using (var db = new SQLiteConnection(cs))
                {
                    ApplyBusyTimeout(db);
                    using (var tx = db.BeginTransaction())
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        cmd.Transaction = tx;
                        cmd.Parameters.AddWithValue("@sn", SN);
                        step = "查询历史NG2";
                        cmd.CommandText = RiskLookupSql;
                        if (cmd.ExecuteScalar() != null) return EntryDecision.Locked;

                        step = "准备次数表";
                        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS RetestEntryCounter(
                            SN TEXT NOT NULL, PROCESS_SCOPE TEXT NOT NULL, ENTRY_COUNT INTEGER NOT NULL,
                            UPDATED_AT TEXT NOT NULL, PRIMARY KEY(SN, PROCESS_SCOPE))";
                        cmd.ExecuteNonQuery();
                        cmd.Parameters.AddWithValue("@scope", processScope);
                        step = "读取已用次数";
                        cmd.CommandText = "SELECT ENTRY_COUNT FROM RetestEntryCounter WHERE SN=@sn AND PROCESS_SCOPE=@scope";
                        entryCount = Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
                        if (entryCount >= maxEntryCount) return EntryDecision.Limit;

                        step = "登记本轮次数";
                        cmd.CommandText = @"INSERT OR REPLACE INTO RetestEntryCounter(SN,PROCESS_SCOPE,ENTRY_COUNT,UPDATED_AT)
                            VALUES(@sn,@scope,@count,@stamp)";
                        cmd.Parameters.AddWithValue("@count", entryCount + 1);
                        cmd.Parameters.AddWithValue("@stamp", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("入口计数未写入");
                        step = "提交入口计数";
                        tx.Commit();
                        entryCount++;
                        return EntryDecision.Allowed;
                    }
                }
            }
            catch (Exception ex)
            {
                entryCount = 0;
                NoteDirectLockFailure("CheckAndCountEntry", SN, WOCODE, ex);
                WriteErrorLog("[数据库异常]入口核验失败", $"类别={processScope}, 步骤={step}, 异常={ex.Message}", SN, WOCODE);
                return EntryDecision.Unavailable;
            }
            }
        }

        /// <summary>命中首条高风险记录即停止读取，同一工单内所有测试环节共享隔离状态。</summary>
        private const string RiskLookupSql = "SELECT 1 FROM BusbarCompressionData WHERE SN=@sn AND RISK_LEVEL='NG2' LIMIT 1";

        /// <summary>扫码阶段只读查询本工单历史 NG2 的四种结果。</summary>
        public enum HistoricalNg2LookupState
        {
            /// <summary>工单库文件不存在：新工单首扫常态，按无历史 NG2 放行。</summary>
            DatabaseMissing = 0,
            /// <summary>库存在且查询正常完成，未发现历史 NG2。</summary>
            NoHistory = 1,
            /// <summary>库存在且主表命中 RISK_LEVEL='NG2'。</summary>
            Ng2Locked = 2,
            /// <summary>库存在但打开或查询异常（损坏/缺表/缺列/锁超时等），不拦正常生产，日志单独记录原因。</summary>
            QueryError = 3
        }

        /// <summary>
        /// 扫码阶段专用的历史 NG2 只读查询。
        /// 与 <see cref="CheckAndCountEntry"/>（会计数）和 <see cref="HasRiskLevelNg2"/>（会经 CheckDataBase 建空库/迁移）严格隔离：
        /// 不建目录、不复制模板、不调用 PrepareWorkOrderDatabase / EnsureSchemaColumns、不写任何表、不计数。
        /// </summary>
        /// <param name="WOCODE">已通过 MES 工单一致性校验的工单号，用于定位 数据库\{WOCODE}.db。</param>
        /// <param name="SN">MES 解码后的产品 SN。</param>
        /// <param name="errorReason">查询异常时的简短原因；其它状态为空。</param>
        /// <returns>只读查询状态，见 <see cref="HistoricalNg2LookupState"/>。</returns>
        public static HistoricalNg2LookupState QueryHistoricalNg2ReadOnly(string WOCODE, string SN, out string errorReason)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            errorReason = string.Empty;
            string wo = (WOCODE ?? string.Empty).Trim();
            string sn = (SN ?? string.Empty).Trim();
            if (wo.Length == 0 || sn.Length == 0)
            {
                errorReason = "工单号或SN为空";
                return HistoricalNg2LookupState.QueryError;
            }
            if (wo.IndexOfAny(new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0
                || wo.Contains(".."))
            {
                errorReason = "工单号含非法路径字符";
                return HistoricalNg2LookupState.QueryError;
            }

            string dbPath = Path.Combine(Environment.CurrentDirectory, "数据库", wo + ".db");
            if (!File.Exists(dbPath))
            {
                return HistoricalNg2LookupState.DatabaseMissing;
            }

            try
            {
                // Read Only=True + FailIfMissing=True 从连接层禁止写，也不会因并发移走文件而新建空库。
                // Pooling=false 避免旧只读句柄被复用给同路径被替换后的库文件。
                string cs = BuildWorkOrderConnectionString(dbPath, true);
                using (var db = new SQLiteConnection(cs))
                {
                    ApplyBusyTimeout(db);
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        cmd.CommandText = RiskLookupSql;
                        cmd.Parameters.AddWithValue("@sn", sn);
                        return cmd.ExecuteScalar() != null
                            ? HistoricalNg2LookupState.Ng2Locked
                            : HistoricalNg2LookupState.NoHistory;
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("QueryHistoricalNg2ReadOnly", sn, wo, ex);
                errorReason = ex.Message.Replace("\r", " ").Replace("\n", " ").Trim();
                return HistoricalNg2LookupState.QueryError;
            }
            }
        }

        /// <summary>
        /// 更新产品的第一次拍照留底结果
        /// 业务逻辑：在拍照留底工位完成后，记录三个相机的拍照是否全部成功
        /// 仅写同 SN 最新非 IR 且未归档的行。扫码建账负责轮次隔离。
        /// </summary>
        /// <param name="WOCODE">本轮工单库。</param>
        /// <param name="PARTNOID">扫码确认的料号。</param>
        /// <param name="SN">三相机共用的产品序列号。</param>
        /// <returns>成功更新本轮拍照字段时为 true，缺行或迟到回调返回 false。</returns>
        /// <param name="TakePhoto1">拍照是否成功（true=成功，false=超时或失败）</param>
        public static bool UpdateTakePhoto1(string WOCODE, string PARTNOID, string SN, bool TakePhoto1)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                    if (string.IsNullOrEmpty(_connstr))
                    {
                        WriteErrorLog("[追踪]UpdateTakePhoto1-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                        return false;
                    }

                    // 前检回调只补本轮拍照证据，UPDATE 幂等；撞锁单次等待设计2秒。
                    string sql = $@"UPDATE BusbarCompressionData SET TAKEPHOTO1=@photo
                        WHERE ID=(SELECT MAX(ID) FROM BusbarCompressionData WHERE SN=@sn AND {NonIrTvInfoCondition})
                        AND RISK_LEVEL IS NULL AND FAILURE_CODE IS NULL AND FAILURE_NAME IS NULL";
                    var result = ExecuteWithLockRetry(_connstr, "UpdateTakePhoto1", SN, WOCODE, (db, busyMs) =>
                    {
                        using (var command = new SQLiteCommand(sql, db))
                        {
                            command.CommandTimeout = Math.Max(1, (busyMs + 999) / 1000);
                            command.Parameters.AddWithValue("@photo", TakePhoto1 ? 1 : 0);
                            command.Parameters.AddWithValue("@sn", SN);
                            return command.ExecuteNonQuery() == 1;
                        }
                    });
                    if (result.Success) return result.Value;

                    WriteErrorLog("[数据库异常]UpdateTakePhoto1失败",
                        $"操作=UpdateTakePhoto1, 线程ID={Thread.CurrentThread.ManagedThreadId}, 拍照回图={TakePhoto1}, " +
                        $"耗时={sw.ElapsedMilliseconds}ms, 本次重试={result.RetryCount}次, 原因={result.FailureReason}",
                        SN, WOCODE);
                    return false;
                }
                catch (Exception ex)
                {
                    WriteErrorLog("[数据库异常]UpdateTakePhoto1失败", $"异常: {ex.Message}, 耗时={sw.ElapsedMilliseconds}ms", SN, WOCODE);
                }
                return false;
            }
        }

        /// <summary>
        /// 拍照留底写库失败后的「重试写库 + 回读」兜底：区分空（拍照结果未知）、明确 0（拍照不良）、明确 1（拍照合格）。
        /// 仅在 captured 已由相机实际给出结果时调用，绝不凭猜测写入 TAKEPHOTO1。
        /// </summary>
        /// <returns>回读后的三态拍照结果；空表示写库/回读仍未成功，拍照结果未知。</returns>
        public static bool? RetryUpdateTakePhoto1AndVerify(string WOCODE, string PARTNOID, string SN, bool captured)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
                bool written = UpdateTakePhoto1(WOCODE, PARTNOID, SN, captured);
                string connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstr))
                {
                    WriteErrorLog("[数据库异常]TAKEPHOTO1回读失败", "工单库连接串为空，拍照结果未知", SN, WOCODE);
                    return null;
                }
                string sql = $"SELECT TAKEPHOTO1 FROM BusbarCompressionData WHERE ID=(SELECT MAX(ID) FROM BusbarCompressionData WHERE sn='{EscapeSqlLiteral(SN)}' AND {NonIrTvInfoCondition})";
                string raw;
                DbQueryState state = ReadStringByState(sql, connstr, "TAKEPHOTO1回读", SN, WOCODE, out raw);
                if (state == DbQueryState.QueryFailed)
                {
                    WriteErrorLog("[数据库异常]TAKEPHOTO1回读失败", "查询失败（非拍照不良），拍照结果未知", SN, WOCODE);
                    return null;
                }
                if (state == DbQueryState.NoRows || string.IsNullOrWhiteSpace(raw))
                {
                    WriteErrorLog("[数据缺失]TAKEPHOTO1回读为空", $"重试写库结果={written}，TAKEPHOTO1为空，拍照结果未知（非拍照不良）", SN, WOCODE);
                    return null;
                }
                bool? parsed = ParseNullableBool(raw);
                WriteErrorLog("[追踪]TAKEPHOTO1回读完成", $"重试写库结果={written}，TAKEPHOTO1原始值=[{raw}]，三态={(parsed.HasValue ? (parsed.Value ? "拍照合格" : "拍照不良") : "拍照结果未知")}", SN, WOCODE);
                return parsed;
            }
        }

        /// <summary>
        /// 普通耐压记录的数据库筛选边界。
        /// IR 结果复用 TVMAXVOLTAGE/TVMAXCURRENT 物理列保存绝缘电阻和漏电流；所有 ACW/DCW 压力、CHECK 基础判定
        /// 和耐压更新都必须排除 [IR] 行，避免把绝缘电阻当作耐压最大电压或最大电流处理。
        /// </summary>
        private const string NonIrTvInfoCondition = "(TVInfo IS NULL OR TVInfo NOT LIKE '[IR]%')";

        /// <summary>
        /// 耐压首测占位行筛选边界。
        /// 拍照留底后创建的占位记录通常尚未写入 TVInfo，ACW/DCW 第一次测试只能占用这类空白非 IR 行；
        /// 如果同 SN 已存在另一种耐压模式行，应由双测插入逻辑新增独立行，而不是覆盖已有模式。
        /// </summary>
        private const string BlankNonIrTvInfoCondition = "((TVInfo IS NULL OR trim(TVInfo) = '') AND (TVInfo IS NULL OR TVInfo NOT LIKE '[IR]%') "
            + "AND RISK_LEVEL IS NULL AND FAILURE_CODE IS NULL AND FAILURE_NAME IS NULL)";

        /// <summary>
        /// 从 TVInfo 前缀识别电测业务类型。
        /// 返回值只用于数据库行定位；不改变 TVInfo 的原始保存内容，也不参与 UI 文案显示。
        /// </summary>
        /// <param name="tvInfo">调用方准备写入本地库的 TVInfo，通常带 [ACW]、[DCW] 或 [IR] 前缀。</param>
        /// <returns>识别到的前缀；无法识别时返回空字符串，保持无前缀耐压记录按非 IR 最新行兼容。</returns>
        private static string GetTvModePrefix(string tvInfo)
        {
            string text = tvInfo ?? string.Empty;
            if (text.StartsWith("[ACW]", StringComparison.OrdinalIgnoreCase)) return "[ACW]";
            if (text.StartsWith("[DCW]", StringComparison.OrdinalIgnoreCase)) return "[DCW]";
            if (text.StartsWith("[IR]", StringComparison.OrdinalIgnoreCase)) return "[IR]";
            return string.Empty;
        }

        /// <summary>将采信原码写成可空 SQL 值，空值与旧工单兼容，避免用最后一帧补写矛盾结果。</summary>
        /// <param name="status">仪器结束码，测前失败或通信异常时为空。</param>
        /// <returns>转义后的原码字面量或 SQL NULL。</returns>
        private static string TerminalStatusSql(string status)
        {
            return string.IsNullOrWhiteSpace(status) ? "NULL" : $"'{EscapeSqlLiteral(status.Trim())}'";
        }

        /// <summary>
        /// 构造耐压字段更新片段，统一处理小数点格式和字符串单引号。
        /// 该片段只用于本地 SQLite 电测结果写入，避免中文系统小数逗号或仪表文本中的单引号破坏 SQL。
        /// </summary>
        private static string BuildTvUpdateSet(float RES, float MaxVoltage, bool TVResult, float MaxCurrent, string TVInfo, string TVMeterID, float? dcStableMaxVoltage, string terminalStatus,
            float? dcStableMaxCurrent = null, float? currentHighLimit = null, float? currentLowLimit = null)
        {
            return $"RES={FormatSqlNumber(RES)},TVMAXVOLTAGE={FormatSqlNumber(MaxVoltage)},DCW_STABLE_MAX_VOLTAGE={(dcStableMaxVoltage.HasValue ? FormatSqlNumber(dcStableMaxVoltage.Value) : "NULL")},"
                + $"DCW_STABLE_MAX_CURRENT={FormatNullableNumber(dcStableMaxCurrent)},TV_CURRENT_HIGH_LIMIT={FormatNullableNumber(currentHighLimit)},TV_CURRENT_LOW_LIMIT={FormatNullableNumber(currentLowLimit)},"
                + $"TVMAXCURRENT={FormatSqlNumber(MaxCurrent)},TVRESULT={(TVResult ? 1 : 0)},TVMeterID='{EscapeSqlLiteral(TVMeterID)}',TVInfo='{EscapeSqlLiteral(TVInfo)}',TV_TERMINAL_CODE={TerminalStatusSql(terminalStatus)}";
        }

        /// <summary>可空数值转 SQLite 字面量；未下发/不适用一律写 NULL，不写 0。</summary>
        private static string FormatNullableNumber(float? value)
        {
            return value.HasValue ? FormatSqlNumber(value.Value) : "NULL";
        }

        /// <summary>
        /// 按 SQLite 可解析的小数点格式输出测试数值。
        /// </summary>
        private static string FormatSqlNumber(float value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>读取保压电压，保留历史记录和未采样记录的空值语义。</summary>
        /// <param name="value">SQLite 电压列原始值，单位 V。</param>
        /// <returns>可解析的电压；空值或非法值返回 null。</returns>
        private static float? ParseNullableVoltage(object value)
        {
            float parsed;
            return value != null && value != DBNull.Value &&
                float.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                ? parsed : (float?)null;
        }

        /// <summary>
        /// 转义写入 SQLite 文本字段的单引号。
        /// </summary>
        private static string EscapeSqlLiteral(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        /// <summary>可空布尔解析：DB NULL、空串或非法值一律返回 null，不回退成 false/0。</summary>
        private static bool? ParseNullableBool(object value)
        {
            string raw = value == null || value == DBNull.Value ? null : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(raw)) return null;
            if (raw == "1") return true;
            if (raw == "0") return false;
            bool parsed;
            return bool.TryParse(raw, out parsed) ? (bool?)parsed : null;
        }

        /// <summary>可空单精度解析：DB NULL、空串或非法值一律返回 null，不回退成 0。</summary>
        private static float? ParseNullableFloat(object value)
        {
            string raw = value == null || value == DBNull.Value ? null : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(raw)) return null;
            float parsed;
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ||
                float.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
            {
                return parsed;
            }
            return null;
        }

        /// <summary>可空 UInt32 解析：DB NULL、空串或非法值一律返回 null，不回退成 0。</summary>
        private static UInt32? ParseNullableUInt32(object value)
        {
            string raw = value == null || value == DBNull.Value ? null : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(raw)) return null;
            UInt32 integerValue;
            if (UInt32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out integerValue) ||
                UInt32.TryParse(raw, NumberStyles.Integer, CultureInfo.CurrentCulture, out integerValue))
            {
                return integerValue;
            }
            decimal number;
            if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
                && !decimal.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out number))
            {
                return null;
            }
            if (number < 0) return null;
            if (number >= UInt32.MaxValue) return UInt32.MaxValue;
            return Convert.ToUInt32(number);
        }

        private static float ParseDbFloat(object value)
        {
            float result;
            string raw = value?.ToString();
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out result) ||
                float.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out result))
            {
                return result;
            }

            return 0;
        }

        private static UInt32 ParseDbUInt32(object value)
        {
            UInt32 integerValue;
            string raw = value?.ToString();
            if (UInt32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out integerValue)
                || UInt32.TryParse(raw, NumberStyles.Integer, CultureInfo.CurrentCulture, out integerValue))
            {
                return integerValue;
            }

            decimal number;
            if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
                && !decimal.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out number))
            {
                return 0;
            }

            if (number <= 0) return 0;
            if (number >= UInt32.MaxValue) return UInt32.MaxValue;
            return Convert.ToUInt32(number);
        }

        /// <summary>
        /// 查询本地过程表中符合条件的最新记录 ID。
        /// 用于电测写库和 CHECK 诊断链路确认“本轮写入行”和“本轮判定行”是否一致；只返回 ID，不改变任何业务数据。
        /// </summary>
        /// <param name="connstring">当前工单 SQLite 数据库连接串。</param>
        /// <param name="whereClause">已由调用方限定好 SN、测试类型和 IR 隔离边界的查询条件。</param>
        /// <returns>找到记录时返回数据库 ID；未找到或无法解析时返回 -1。</returns>
        private static long GetLatestBusbarRecordId(string connstring, string whereClause)
        {
            DataTable dt = Read($"SELECT ID FROM BusbarCompressionData WHERE {whereClause} ORDER BY ID DESC LIMIT 1", connstring);
            if (dt == null || dt.Rows.Count == 0)
            {
                return -1;
            }

            long rowId;
            return long.TryParse(dt.Rows[0]["ID"]?.ToString(), out rowId) ? rowId : -1;
        }


        /// <summary>
        /// 更新产品的非 IR 电测压力数据。
        /// 压力在当前产线流程中属于普通 ACW/DCW 电测判定；IR 记录虽然复用同一张本地表，
        /// 但不参与 D1600 压力回写，避免最新 IR 行覆盖耐压工位的压力追溯结果。
        /// </summary>
        /// <param name="PressureResult">压力测试是否合格</param>
        public static bool UpdatePressure(string WOCODE, string PARTNOID, string SN, float AveragePressure, float MaxPressure, float MinPressure, bool PressureResult)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]UpdatePressure-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                string sql = $"UPDATE BusbarCompressionData SET PRESSURE_RESULT ={(PressureResult ? 1 : 0)},PRESSURE_MAX={FormatSqlNumber(MaxPressure)},PRESSURE_AVERAGE={FormatSqlNumber(AveragePressure)},PRESSURE_MIN={FormatSqlNumber(MinPressure)} WHERE id=(SELECT max(id) from BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                int c = excute_sql(sql, _connstr);
                return c > 0;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]UpdatePressure失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }

        /// <summary>
        /// 双Y流程结束压力快照写入。
        /// D1020/D1021 触发后，PLC 提供本工位最终压力快照；该快照同步到同 SN 的 ACW/DCW 电测行，保证两条 MES 过程数据使用同一轮流程结束压力。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码，用于保持数据库接口一致。</param>
        /// <param name="SN">当前工位从 D825/D850 读取到的产品 SN。</param>
        /// <param name="AveragePressure">PLC 压力平均值，单位沿用现场 PLC 标定。</param>
        /// <param name="MaxPressure">PLC 压力最大值，单位沿用现场 PLC 标定。</param>
        /// <param name="MinPressure">PLC 压力最小值，单位沿用现场 PLC 标定。</param>
        /// <param name="PressureResult">按当前参数上下限得到的压力判定。</param>
        /// <returns>至少一条电测行或兼容占位行写入成功时返回 true。</returns>
        public static bool UpdatePressureForElectricalRows(string WOCODE, string PARTNOID, string SN, float AveragePressure, float MaxPressure, float MinPressure, bool PressureResult)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]UpdatePressureForElectricalRows-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                string escapedSn = EscapeSqlLiteral(SN);
                string updateSet = $"PRESSURE_RESULT={(PressureResult ? 1 : 0)},PRESSURE_MAX={FormatSqlNumber(MaxPressure)},PRESSURE_AVERAGE={FormatSqlNumber(AveragePressure)},PRESSURE_MIN={FormatSqlNumber(MinPressure)}";
                string sql = $"UPDATE BusbarCompressionData SET {updateSet} WHERE sn='{escapedSn}' AND (TVInfo LIKE '[ACW]%' OR TVInfo LIKE '[DCW]%')";
                int c = excute_sql(sql, _connstr);
                if (c > 0)
                {
                    WriteErrorLog("[追踪]UpdatePressureForElectricalRows-写入电测行", $"affectedRows={c}, PressureResult={(PressureResult ? 1 : 0)}", SN, WOCODE);
                    return true;
                }

                return UpdatePressure(WOCODE, PARTNOID, SN, AveragePressure, MaxPressure, MinPressure, PressureResult);
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]UpdatePressureForElectricalRows失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }

        /// <summary>
        /// 按指定 SQLite 行 ID 写入 32 位压力快照。
        /// 双Y流程结束只应传入各模式最新测试行；同模式更早复测行不在此范围，以保持“压力属于最终一次测试”的追溯口径。
        /// 精确 ID 范围同时保证 Y1/Y2 并行与历史记录互不覆盖。
        /// </summary>
        /// <param name="WOCODE">当前工位产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前工位产品规格编码。</param>
        /// <param name="SN">当前工位产品 SN，用于校验目标行归属。</param>
        /// <param name="recordIds">应写入压力的 SQLite 行 ID，通常为各 ACW/DCW 模式最新一条。</param>
        /// <param name="AveragePressure">PLC uint32 压力平均值，单位沿用现场标定。</param>
        /// <param name="MaxPressure">PLC uint32 压力最大值，单位沿用现场标定。</param>
        /// <param name="MinPressure">PLC uint32 压力最小值，单位沿用现场标定。</param>
        /// <param name="PressureResult">按当前工艺上下限计算的压力判定。</param>
        /// <returns>全部目标测试行均写入成功时返回 true。</returns>
        public static bool UpdatePressureForElectricalRowsByIds(string WOCODE, string PARTNOID, string SN, IEnumerable<long> recordIds,
            UInt32 AveragePressure, UInt32 MaxPressure, UInt32 MinPressure, bool PressureResult)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                List<long> ids = (recordIds ?? Enumerable.Empty<long>()).Where(id => id > 0).Distinct().ToList();
                if (ids.Count == 0)
                {
                    WriteErrorLog("[数据缺失]双Y压力写入-测试行为空", "当前工位会话没有可写入的电测行ID", SN, WOCODE);
                    return false;
                }

                string connectionString = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(connectionString))
                {
                    WriteErrorLog("[追踪]双Y压力写入-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                string idList = string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray());
                string updateSet = $"PRESSURE_RESULT={(PressureResult ? 1 : 0)},PRESSURE_MAX={MaxPressure.ToString(CultureInfo.InvariantCulture)},PRESSURE_AVERAGE={AveragePressure.ToString(CultureInfo.InvariantCulture)},PRESSURE_MIN={MinPressure.ToString(CultureInfo.InvariantCulture)}";
                string sql = $"UPDATE BusbarCompressionData SET {updateSet} WHERE sn='{EscapeSqlLiteral(SN)}' AND ID IN ({idList}) AND (TVInfo LIKE '[ACW]%' OR TVInfo LIKE '[DCW]%')";
                int affectedRows = excute_sql(sql, connectionString);
                bool allUpdated = affectedRows == ids.Count;
                WriteErrorLog("[追踪]双Y压力写入完成",
                    $"expectedRows={ids.Count}, affectedRows={affectedRows}, IDs={idList}, PressureResult={(PressureResult ? 1 : 0)}",
                    SN, WOCODE);
                return allUpdated;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]双Y压力写入失败", $"异常: {ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 更新产品的 ACW/DCW 耐压测试数据。
        /// 本地表历史上使用 TVMAXVOLTAGE/TVMAXCURRENT 保存耐压值，IR 后续也复用这些物理列保存绝缘电阻和漏电流；
        /// 因此耐压更新必须按 TVInfo 前缀或空白占位行定位，不能再简单写入同 SN 最新记录。
        /// </summary>
        /// <param name="RES">电阻值（单位：欧姆）</param>
        /// <param name="MaxVoltage">测试过程中的最大电压值</param>
        /// <param name="TVResult">耐压测试是否合格</param>
        /// <param name="MaxCurrent">测试过程中的最大电流值</param>
        /// <param name="TVInfo">测试状态信息（如"PASS"/"FAIL"）</param>
        /// <param name="TVMeterID">测试仪器编号（标识是哪台耐压仪）</param>
        /// <param name="dcStableMaxVoltage">DCW 保压阶段首次进入 Dwell 满 2 秒后的最大电压，单位 V；ACW、IR 或无有效采样时为空。</param>
        /// <param name="terminalStatus">仪器确认的 ACW/DCW 原码，与 TVInfo 同行写入。通信异常和测前失败传空以清除残留。</param>
        /// <param name="stationCode">本轮工站代码；新建本轮结果行时优先使用，为空则读取本轮扫码行。</param>
        /// <param name="equipmentId">本轮设备编号；新建本轮结果行时优先使用，为空则读取本轮扫码行。</param>
        public static bool UpdateTV(string WOCODE, string PARTNOID, string SN, float RES, float MaxVoltage, bool TVResult, float MaxCurrent, string TVInfo, string TVMeterID, float? dcStableMaxVoltage = null, string terminalStatus = null, string stationCode = null, string equipmentId = null,
            float? dcStableMaxCurrent = null, float? currentHighLimit = null, float? currentLowLimit = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]UpdateTV-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                string updateSet = BuildTvUpdateSet(RES, MaxVoltage, TVResult, MaxCurrent, TVInfo, TVMeterID, dcStableMaxVoltage, terminalStatus, dcStableMaxCurrent, currentHighLimit, currentLowLimit);
                string tvModePrefix = GetTvModePrefix(TVInfo);

                if (tvModePrefix == "[ACW]" || tvModePrefix == "[DCW]")
                {
                    string escapedSn = EscapeSqlLiteral(SN);
                    long placeholderId = GetLatestBusbarRecordId(_connstr, $"sn='{escapedSn}' AND {BlankNonIrTvInfoCondition}");
                    if (placeholderId > 0)
                    {
                        string updatePlaceholder = $"UPDATE BusbarCompressionData SET {updateSet} WHERE ID={placeholderId}";
                        int placeholderCount = excute_sql(updatePlaceholder, _connstr);
                        if (placeholderCount > 0)
                        {
                            WriteErrorLog("[追踪]UpdateTV-写入最新占位行",
                                $"hitId={placeholderId}, mode={tvModePrefix}, affectedRows={placeholderCount}, RES={FormatSqlNumber(RES)}",
                                SN, WOCODE);
                            return true;
                        }
                    }

                    // 找不到空白占位行时，绝不回退覆盖同 SN 上一轮同模式电测行（会抹掉历史记录并使本轮扫码行仍空白）。
                    // 改为新建本轮结果行并记告警日志，给出本轮扫码行 ID、最新行 ID、模式，便于排查占位行缺失原因。
                    long latestAttemptId = placeholderId;
                    long latestRowId = GetLatestBusbarRecordId(_connstr, $"sn='{escapedSn}'");
                    if (latestAttemptId <= 0) latestAttemptId = latestRowId;
                    WriteErrorLog("[告警]UpdateTV-未找到空白占位行，新建本轮结果行",
                        $"mode={tvModePrefix}, 本轮扫码行ID={latestAttemptId}, 最新行ID={latestRowId}, "
                        + "线索=可能未重新扫码建账/占位行已被提前判定或写入TVInfo/标记行占用占位",
                        SN, WOCODE);

                    string rowStationCode;
                    string rowEquipmentId;
                    ResolveTvRowIdentity(_connstr, escapedSn, stationCode, equipmentId,
                        out rowStationCode, out rowEquipmentId);
                    bool created = InsertElectricalTestRecord(WOCODE, PARTNOID, SN, rowStationCode, rowEquipmentId,
                        RES, MaxVoltage, TVResult, MaxCurrent, TVInfo, TVMeterID,
                        "UpdateTV-新建本轮结果行", dcStableMaxVoltage, terminalStatus, dcStableMaxCurrent, currentHighLimit, currentLowLimit);
                    if (created)
                    {
                        WriteErrorLog("[追踪]UpdateTV-新建本轮结果行成功",
                            $"mode={tvModePrefix}, 本轮扫码行ID={latestAttemptId}, RES={FormatSqlNumber(RES)}",
                            SN, WOCODE);
                        return true;
                    }

                    WriteErrorLog("[告警]UpdateTV-新建本轮结果行失败",
                        $"mode={tvModePrefix}, 本轮扫码行ID={latestAttemptId}, 最新行ID={latestRowId}",
                        SN, WOCODE);
                    return false;
                }

                string sql = $"UPDATE BusbarCompressionData SET {updateSet} WHERE id=(SELECT max(id) from BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                int c = excute_sql(sql, _connstr);
                return c > 0;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]UpdateTV失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }

        /// <summary>
        /// 为 UpdateTV 新建本轮结果行解析身份字段（工位、设备）：优先用调用方传入值，其次取本轮扫码行，
        /// 保证新建行带齐工单、料号、SN、工位、设备、时间等身份字段。
        /// </summary>
        private static void ResolveTvRowIdentity(string connstring, string escapedSn,
            string stationCode, string equipmentId, out string rowStationCode, out string rowEquipmentId)
        {
            rowStationCode = stationCode;
            rowEquipmentId = equipmentId;
            if (!string.IsNullOrWhiteSpace(rowStationCode) && !string.IsNullOrWhiteSpace(rowEquipmentId)) return;
            try
            {
                string sql = $"SELECT STATIONCODE, EQUIPMENTID FROM BusbarCompressionData "
                    + $"WHERE ID=(SELECT MAX(ID) FROM BusbarCompressionData WHERE sn='{escapedSn}' AND {NonIrTvInfoCondition})";
                DataTable dt = Read(sql, connstring);
                if (dt != null && dt.Rows.Count == 1)
                {
                    if (string.IsNullOrWhiteSpace(rowStationCode) && dt.Rows[0]["STATIONCODE"] != DBNull.Value)
                        rowStationCode = Convert.ToString(dt.Rows[0]["STATIONCODE"]);
                    if (string.IsNullOrWhiteSpace(rowEquipmentId) && dt.Rows[0]["EQUIPMENTID"] != DBNull.Value)
                        rowEquipmentId = Convert.ToString(dt.Rows[0]["EQUIPMENTID"]);
                }
            }
            catch (Exception ex)
            {
                WriteErrorLog("[追踪]ResolveTvRowIdentity-读取本轮身份失败", $"异常: {ex.Message}");
            }
            rowStationCode = rowStationCode ?? string.Empty;
            rowEquipmentId = rowEquipmentId ?? string.Empty;
        }

        /// <summary>
        /// 仅更新阻值(RES)字段
        /// 业务背景：现场存在“阻值NG导致PLC跳过耐压测试”的流程分支，此时不会调用UpdateTV，
        /// 若不单独落库阻值，数据库将只保留拍照留底等前置数据，导致追溯缺失。
        /// </summary>
        /// <remarks>
        /// 设计取舍：遵循KISS/YAGNI，只补齐缺失的RES写库，不伪造TVMAXVOLTAGE/TVRESULT等字段。
        /// </remarks>
        public static bool UpdateResOnly(string WOCODE, string PARTNOID, string SN, float RES)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]UpdateResOnly-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                // 使用InvariantCulture，避免中文系统下浮点数格式化为“1,23”导致SQLite SQL解析失败
                string resValue = RES.ToString(CultureInfo.InvariantCulture);
                string sql = $"UPDATE BusbarCompressionData SET RES={resValue} WHERE id=(SELECT max(id) from BusbarCompressionData WHERE sn='{SN}')";
                int c = excute_sql(sql, _connstr);
                return c > 0;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]UpdateResOnly失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }

        /// <summary>
        /// 按 SN 从数据库中获取最近一条记录的 RES（接触电阻/阻值）。
        /// 兜底场景：PLC 读取阻值失败/未写入时，IR 测试仍希望复用同一产品 ACW/DCW 等记录中的 RES。
        /// </summary>
        public static bool TryGetLatestRes(string WOCODE, string PARTNOID, string SN, out float res)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            res = -1;
            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]TryGetLatestRes-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                string sql = $"SELECT RES FROM BusbarCompressionData WHERE sn='{SN}' ORDER BY id DESC LIMIT 1";
                DataTable dt = Read(sql, _connstr);
                if (dt == null || dt.Rows.Count == 0)
                {
                    WriteErrorLog("[追踪]TryGetLatestRes-无记录", "未查到任何记录用于兜底RES", SN, WOCODE);
                    return false;
                }

                string raw = dt.Rows[0]["RES"]?.ToString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    WriteErrorLog("[追踪]TryGetLatestRes-RES为空", "最近记录RES字段为空", SN, WOCODE);
                    return false;
                }

                // 兼容本地数据库中可能出现的不同小数点格式
                if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out res) &&
                    !float.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out res))
                {
                    WriteErrorLog("[追踪]TryGetLatestRes-RES解析失败", $"原始值=[{raw}]", SN, WOCODE);
                    return false;
                }

                return res > 0;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]TryGetLatestRes失败", $"异常: {ex.Message}", SN, WOCODE);
            }

            return false;
            }
        }

        /// <summary>
        /// 为双测模式的第二次测试插入新记录
        /// 业务逻辑：当产品需要进行两次电测（先ACW后DCW或先DCW后ACW）时，
        /// 第二次测试需要插入新记录而不是更新现有记录，以保留两次测试的完整数据
        /// </summary>
        /// <param name="WOCODE">工单号</param>
        /// <param name="PARTNOID">产品料号</param>
        /// <param name="SN">产品序列号</param>
        /// <param name="STATIONCODE">工站代码</param>
        /// <param name="EQUIPMENTID">设备ID</param>
        /// <param name="RES">电阻值</param>
        /// <param name="MaxVoltage">最大电压</param>
        /// <param name="TVResult">测试结果</param>
        /// <param name="MaxCurrent">最大电流</param>
        /// <param name="TVInfo">测试状态信息（应带[DCW]前缀）</param>
        /// <param name="TVMeterID">测试仪器编号</param>
        /// <param name="dcStableMaxVoltage">DCW 保压阶段首次进入 Dwell 满 2 秒后的最大电压，单位 V；非 DCW 或无有效采样时为空。</param>
        /// <returns>插入成功返回true</returns>
        /// <param name="terminalStatus">仪器确认的 ACW/DCW 原码，与 TVInfo 同行写入。通信异常和测前失败传空以清除残留。</param>
        public static bool InsertTV_SecondTest(string WOCODE, string PARTNOID, string SN, string STATIONCODE, string EQUIPMENTID,
            float RES, float MaxVoltage, bool TVResult, float MaxCurrent, string TVInfo, string TVMeterID, float? dcStableMaxVoltage = null, string terminalStatus = null,
            float? dcStableMaxCurrent = null, float? currentHighLimit = null, float? currentLowLimit = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            return InsertElectricalTestRecord(WOCODE, PARTNOID, SN, STATIONCODE, EQUIPMENTID,
                RES, MaxVoltage, TVResult, MaxCurrent, TVInfo, TVMeterID, "InsertTV_SecondTest", dcStableMaxVoltage, terminalStatus, dcStableMaxCurrent, currentHighLimit, currentLowLimit);
            }
        }

        /// <summary>
        /// 为双Y一次实际耐压测试新增独立过程行，并返回 SQLite 主键。
        /// 每次 ACW/DCW 触发均调用本入口，连续复测继续追加记录；
        /// 压力字段由流程结束按“各模式最新一条”补写，同模式更早复测行不写压力。
        /// </summary>
        /// <param name="WOCODE">本次测试产品的工单号，用于定位工单数据库。</param>
        /// <param name="PARTNOID">本次测试产品的规格编码。</param>
        /// <param name="SN">从对应工位 PLC 产品码区读取的产品 SN。</param>
        /// <param name="STATIONCODE">MES 工站代码，沿用设备基础配置。</param>
        /// <param name="EQUIPMENTID">设备编号，沿用设备基础配置。</param>
        /// <param name="RES">本次测试前读取的接触电阻值，单位沿用 PLC 标定。</param>
        /// <param name="MaxVoltage">本次耐压过程最大电压，单位 V。</param>
        /// <param name="TVResult">本次耐压测试判定。</param>
        /// <param name="MaxCurrent">本次耐压过程最大电流，单位 mA。</param>
        /// <param name="TVInfo">带 ACW/DCW 前缀的仪器状态文本。</param>
        /// <param name="TVMeterID">执行本次测试的耐压仪编号。</param>
        /// <param name="testedAt">仪器完成本次测试的时间，用于界面与数据库统一排序。</param>
        /// <param name="dcStableMaxVoltage">DCW 保压阶段首次进入 Dwell 满 2 秒后的最大电压，单位 V；非 DCW 或无有效采样时为空。</param>
        /// <returns>插入成功时返回大于 0 的 SQLite 行 ID；失败时返回 0 并写入数据库异常日志。</returns>
        public static long InsertDualYTestAttempt(string WOCODE, string PARTNOID, string SN, string STATIONCODE, string EQUIPMENTID,
            float RES, float MaxVoltage, bool TVResult, float MaxCurrent, string TVInfo, string TVMeterID, DateTime testedAt, float? dcStableMaxVoltage = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            string connectionString = CheckDataBase(WOCODE, PARTNOID, SN);
            if (string.IsNullOrEmpty(connectionString))
            {
                WriteErrorLog("[追踪]InsertDualYTestAttempt-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                return 0;
            }

            const string insertSql = "INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,EQUIPMENTID,STATIONCODE,DATETIME,TAKEPHOTO1,RES,TVMAXVOLTAGE,DCW_STABLE_MAX_VOLTAGE,TVMAXCURRENT,TVRESULT,TVMeterID,TVInfo) " +
                "VALUES(@partNoId,@woCode,@sn,@equipmentId,@stationCode,@testedAt,0,@res,@maxVoltage,@dcStableMaxVoltage,@maxCurrent,@tvResult,@tvMeterId,@tvInfo)";

            for (int retry = 0; retry <= 3; retry++)
            {
                try
                {
                    using (var connection = new SQLiteConnection(connectionString))
                    {
                        ApplyBusyTimeout(connection);
                        using (var command = new SQLiteCommand(insertSql, connection))
                        {
                            command.Parameters.AddWithValue("@partNoId", PARTNOID ?? string.Empty);
                            command.Parameters.AddWithValue("@woCode", WOCODE ?? string.Empty);
                            command.Parameters.AddWithValue("@sn", SN ?? string.Empty);
                            command.Parameters.AddWithValue("@equipmentId", EQUIPMENTID ?? string.Empty);
                            command.Parameters.AddWithValue("@stationCode", STATIONCODE ?? string.Empty);
                            command.Parameters.AddWithValue("@testedAt", testedAt);
                            command.Parameters.AddWithValue("@res", RES);
                            command.Parameters.AddWithValue("@maxVoltage", MaxVoltage);
                            command.Parameters.AddWithValue("@dcStableMaxVoltage", (object)dcStableMaxVoltage ?? DBNull.Value);
                            command.Parameters.AddWithValue("@maxCurrent", MaxCurrent);
                            command.Parameters.AddWithValue("@tvResult", TVResult ? 1 : 0);
                            command.Parameters.AddWithValue("@tvMeterId", TVMeterID ?? string.Empty);
                            command.Parameters.AddWithValue("@tvInfo", TVInfo ?? string.Empty);

                            if (command.ExecuteNonQuery() <= 0)
                            {
                                return 0;
                            }
                        }

                        using (var idCommand = new SQLiteCommand("SELECT last_insert_rowid()", connection))
                        {
                            long recordId = Convert.ToInt64(idCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
                            WriteErrorLog("[电测记录]双Y测试行新增成功", $"ID={recordId}, TVInfo={TVInfo}", SN, WOCODE);
                            return recordId;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (retry >= 3)
                    {
                        WriteErrorLog("[数据库异常]InsertDualYTestAttempt失败", $"已重试3次，异常: {ex.Message}", SN, WOCODE);
                        return 0;
                    }

                    Thread.Sleep(100);
                }
            }

            return 0;
            }
        }

        /// <summary>
        /// 新增一条独立电测记录（ACW/DCW第二次测试、IR测试共用）。
        ///
        /// 业务策略：
        /// - 本地表沿用既有 TV* 物理列，避免扩表影响历史数据与下游上传；
        /// - 通过 TVInfo 前缀、TVMeterID 和 UI 的 TestMode 区分 ACW/DCW/IR 语义；
        /// - 插入独立电测行时优先复制同 SN 最近一条非 IR 记录的拍照/压力结果，保证 IR 复用物理列时不反向污染普通耐压上下文。
        /// </summary>
        private static bool InsertElectricalTestRecord(string WOCODE, string PARTNOID, string SN, string STATIONCODE, string EQUIPMENTID,
            float RES, float MaxVoltage, bool TVResult, float MaxCurrent, string TVInfo, string TVMeterID, string source, float? dcStableMaxVoltage = null, string terminalStatus = null,
            float? dcStableMaxCurrent = null, float? currentHighLimit = null, float? currentLowLimit = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog($"[追踪]{source}-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                // 基础拍照/压力结果属于普通耐压流程，新增 IR 行时也只从非 IR 行复制，避免最新 IR 行回流到 ACW/DCW 语义。
                string sqlSelect = $"SELECT TAKEPHOTO1, PRESSURE_MAX, PRESSURE_AVERAGE, PRESSURE_MIN, PRESSURE_RESULT FROM BusbarCompressionData WHERE id=(SELECT max(id) from BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                DataTable dt = Read(sqlSelect, _connstr);

                bool takePhoto1 = false;
                float pressureMax = 0, pressureAvg = 0, pressureMin = 0;
                bool pressureResult = false;

                if (dt != null && dt.Rows.Count > 0)
                {
                    takePhoto1 = TryParseDbBool(dt.Rows[0]["TAKEPHOTO1"]);
                    float.TryParse(dt.Rows[0]["PRESSURE_MAX"]?.ToString(), out pressureMax);
                    float.TryParse(dt.Rows[0]["PRESSURE_AVERAGE"]?.ToString(), out pressureAvg);
                    float.TryParse(dt.Rows[0]["PRESSURE_MIN"]?.ToString(), out pressureMin);
                    pressureResult = TryParseDbBool(dt.Rows[0]["PRESSURE_RESULT"]);
                }

                // 插入新记录；身份字段统一转义，时间统一不变区域格式，与 CREATENEWLINE 口径一致
                string sqlInsert = $"INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,EQUIPMENTID,STATIONCODE,DATETIME,TAKEPHOTO1,RES,TVMAXVOLTAGE,DCW_STABLE_MAX_VOLTAGE,DCW_STABLE_MAX_CURRENT,TV_CURRENT_HIGH_LIMIT,TV_CURRENT_LOW_LIMIT,TVMAXCURRENT,TVRESULT,TVMeterID,TVInfo,TV_TERMINAL_CODE,PRESSURE_MAX,PRESSURE_AVERAGE,PRESSURE_MIN,PRESSURE_RESULT) " +
                    $"VALUES('{EscapeSqlLiteral(PARTNOID)}','{EscapeSqlLiteral(WOCODE)}','{EscapeSqlLiteral(SN)}','{EscapeSqlLiteral(EQUIPMENTID)}','{EscapeSqlLiteral(STATIONCODE)}','{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}',{(takePhoto1 ? 1 : 0)},{FormatSqlNumber(RES)},{FormatSqlNumber(MaxVoltage)},{FormatNullableNumber(dcStableMaxVoltage)},{FormatNullableNumber(dcStableMaxCurrent)},{FormatNullableNumber(currentHighLimit)},{FormatNullableNumber(currentLowLimit)},{FormatSqlNumber(MaxCurrent)},{(TVResult ? 1 : 0)},'{EscapeSqlLiteral(TVMeterID)}','{EscapeSqlLiteral(TVInfo)}',{TerminalStatusSql(terminalStatus)},{FormatSqlNumber(pressureMax)},{FormatSqlNumber(pressureAvg)},{FormatSqlNumber(pressureMin)},{(pressureResult ? 1 : 0)})";

                int c = excute_sql(sqlInsert, _connstr);
                if (c > 0)
                {
                    WriteErrorLog("[电测记录]新增独立测试行成功", $"Source={source}, TVInfo={TVInfo}", SN, WOCODE);
                }
                return c > 0;
            }
            catch (Exception ex)
            {
                WriteErrorLog($"[数据库异常]{source}失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }

        /// <summary>
        /// 插入 IR 绝缘电阻测试结果行（复用独立电测记录插入逻辑）
        /// 列映射：
        /// - TVMAXVOLTAGE ← 绝缘电阻（Ohm）
        /// - TVMAXCURRENT ← 漏电流（A）
        /// - TVRESULT ← 合格/不合格
        /// - TVInfo ← 以 "[IR]" 前缀区分（如 "[IR] GD" / "[IR] NG"）
        /// </summary>
        public static bool InsertIR_Test(string WOCODE, string PARTNOID, string SN, string STATIONCODE, string EQUIPMENTID,
            float RES, float MaxVoltage, bool TVResult, float MaxCurrent, string TVInfo, string TVMeterID)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            return InsertElectricalTestRecord(WOCODE, PARTNOID, SN, STATIONCODE, EQUIPMENTID,
                RES, MaxVoltage, TVResult, MaxCurrent, TVInfo, TVMeterID, "InsertIR_Test");
            }
        }

        /// <summary>
        /// 读取双Y归档需要上传到 MES 的 ACW/DCW 电测行。
        /// 同一 SN 因重测产生多条同模式记录时，取最新一条；ACW 与 DCW 分别保留，供流程结束阶段各上传一条过程数据。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码，用于保持数据库接口一致。</param>
        /// <param name="SN">当前产品序列号。</param>
        /// <returns>按数据库 ID 升序排列的 ACW/DCW 过程数据快照。</returns>
        public static List<ElectricalTestProcessRow> GetElectricalTestProcessRows(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            var result = new List<ElectricalTestProcessRow>();
            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]GetElectricalTestProcessRows-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return result;
                }

                string escapedSn = EscapeSqlLiteral(SN);
                string sql = $"SELECT ID, TAKEPHOTO1, RES, TVMAXVOLTAGE, DCW_STABLE_MAX_VOLTAGE, TVMAXCURRENT, TVMeterID, TVInfo, TVRESULT, PRESSURE_MAX, PRESSURE_AVERAGE, PRESSURE_MIN, PRESSURE_RESULT, TAKEPHOTO2 FROM BusbarCompressionData WHERE sn='{escapedSn}' AND (TVInfo LIKE '[ACW]%' OR TVInfo LIKE '[DCW]%') ORDER BY ID DESC";
                DataTable dt = Read(sql, _connstr);
                if (dt == null || dt.Rows.Count == 0)
                {
                    WriteErrorLog("[追踪]GetElectricalTestProcessRows-无电测行", "未查询到ACW/DCW过程数据", SN, WOCODE);
                    return result;
                }

                var latestByMode = new Dictionary<string, ElectricalTestProcessRow>(StringComparer.OrdinalIgnoreCase);
                foreach (DataRow row in dt.Rows)
                {
                    string tvInfo = row["TVInfo"]?.ToString() ?? string.Empty;
                    string mode = tvInfo.StartsWith("[DCW]", StringComparison.OrdinalIgnoreCase) ? "DCW" : "ACW";
                    if (latestByMode.ContainsKey(mode))
                    {
                        continue;
                    }

                    long id;
                    long.TryParse(row["ID"]?.ToString(), out id);
                    latestByMode[mode] = new ElectricalTestProcessRow
                    {
                        Id = id,
                        TestMode = mode,
                        TakePhoto1 = TryParseDbBool(row["TAKEPHOTO1"]),
                        Res = ParseDbFloat(row["RES"]),
                        TVMaxVoltage = ParseDbFloat(row["TVMAXVOLTAGE"]),
                        DCStableMaxVoltage = ParseNullableVoltage(row["DCW_STABLE_MAX_VOLTAGE"]),
                        TVMaxCurrent = ParseDbFloat(row["TVMAXCURRENT"]),
                        TVMeterID = row["TVMeterID"]?.ToString() ?? string.Empty,
                        TVInfo = tvInfo,
                        TVResult = TryParseDbBool(row["TVRESULT"]),
                        PressureMax = ParseDbUInt32(row["PRESSURE_MAX"]),
                        PressureAverage = ParseDbUInt32(row["PRESSURE_AVERAGE"]),
                        PressureMin = ParseDbUInt32(row["PRESSURE_MIN"]),
                        PressureResult = TryParseDbBool(row["PRESSURE_RESULT"]),
                        TakePhoto2 = TryParseDbBool(row["TAKEPHOTO2"]),
                        HasTakePhoto2 = row["TAKEPHOTO2"] != DBNull.Value && !string.IsNullOrWhiteSpace(Convert.ToString(row["TAKEPHOTO2"]))
                    };
                }

                result = latestByMode.Values.OrderBy(r => r.Id).ToList();
                WriteErrorLog("[追踪]GetElectricalTestProcessRows-读取完成",
                    $"rows={result.Count}, modes={string.Join(",", result.Select(r => r.TestMode).ToArray())}",
                    SN, WOCODE);
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]GetElectricalTestProcessRows失败", $"异常: {ex.Message}", SN, WOCODE);
            }

            return result;
            }
        }

        /// <summary>
        /// 按双Y当前工位会话记录的 SQLite 行 ID 读取全部 ACW/DCW 测试尝试。
        /// 返回集合保留同模式复测行，供界面追溯、最终结果选取和 MES 逐次过程数据上传使用。
        /// </summary>
        /// <param name="WOCODE">当前工位产品工单号，用于定位工单数据库。</param>
        /// <param name="PARTNOID">当前工位产品规格编码。</param>
        /// <param name="SN">当前工位产品 SN，用于校验行归属。</param>
        /// <param name="recordIds">本次扫码会话内实际测试行的 SQLite 主键集合。</param>
        /// <returns>按 SQLite ID 升序排列的全部测试尝试；目标为空或读取失败时返回空集合。</returns>
        public static List<ElectricalTestProcessRow> GetElectricalTestProcessRowsByIds(string WOCODE, string PARTNOID, string SN, IEnumerable<long> recordIds)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            var result = new List<ElectricalTestProcessRow>();
            try
            {
                List<long> ids = (recordIds ?? Enumerable.Empty<long>()).Where(id => id > 0).Distinct().ToList();
                if (ids.Count == 0)
                {
                    WriteErrorLog("[数据缺失]双Y测试行读取-ID为空", "当前工位会话没有测试行ID", SN, WOCODE);
                    return result;
                }

                string connectionString = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(connectionString))
                {
                    WriteErrorLog("[追踪]双Y测试行读取-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return result;
                }

                string idList = string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray());
                string sql = $"SELECT ID, TAKEPHOTO1, RES, TVMAXVOLTAGE, DCW_STABLE_MAX_VOLTAGE, TVMAXCURRENT, TVMeterID, TVInfo, TVRESULT, PRESSURE_MAX, PRESSURE_AVERAGE, PRESSURE_MIN, PRESSURE_RESULT, TAKEPHOTO2 FROM BusbarCompressionData WHERE sn='{EscapeSqlLiteral(SN)}' AND ID IN ({idList}) AND (TVInfo LIKE '[ACW]%' OR TVInfo LIKE '[DCW]%') ORDER BY ID ASC";
                DataTable table = Read(sql, connectionString);
                if (table == null || table.Rows.Count == 0)
                {
                    WriteErrorLog("[数据缺失]双Y测试行读取-无匹配行", $"IDs={idList}", SN, WOCODE);
                    return result;
                }

                foreach (DataRow row in table.Rows)
                {
                    string tvInfo = row["TVInfo"]?.ToString() ?? string.Empty;
                    long id;
                    long.TryParse(row["ID"]?.ToString(), out id);
                    result.Add(new ElectricalTestProcessRow
                    {
                        Id = id,
                        TestMode = tvInfo.StartsWith("[DCW]", StringComparison.OrdinalIgnoreCase) ? "DCW" : "ACW",
                        TakePhoto1 = TryParseDbBool(row["TAKEPHOTO1"]),
                        Res = ParseDbFloat(row["RES"]),
                        TVMaxVoltage = ParseDbFloat(row["TVMAXVOLTAGE"]),
                        DCStableMaxVoltage = ParseNullableVoltage(row["DCW_STABLE_MAX_VOLTAGE"]),
                        TVMaxCurrent = ParseDbFloat(row["TVMAXCURRENT"]),
                        TVMeterID = row["TVMeterID"]?.ToString() ?? string.Empty,
                        TVInfo = tvInfo,
                        TVResult = TryParseDbBool(row["TVRESULT"]),
                        PressureMax = ParseDbUInt32(row["PRESSURE_MAX"]),
                        PressureAverage = ParseDbUInt32(row["PRESSURE_AVERAGE"]),
                        PressureMin = ParseDbUInt32(row["PRESSURE_MIN"]),
                        PressureResult = TryParseDbBool(row["PRESSURE_RESULT"]),
                        TakePhoto2 = TryParseDbBool(row["TAKEPHOTO2"]),
                        HasTakePhoto2 = row["TAKEPHOTO2"] != DBNull.Value && !string.IsNullOrWhiteSpace(Convert.ToString(row["TAKEPHOTO2"]))
                    });
                }

                WriteErrorLog("[追踪]双Y测试行读取完成", $"expectedRows={ids.Count}, actualRows={result.Count}, IDs={idList}", SN, WOCODE);
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]双Y测试行读取失败", $"异常: {ex.Message}", SN, WOCODE);
            }

            return result;
            }
        }

        /// <summary>
        /// 读取标准产线 CHECK 阶段需要上传到 MES 的电测过程行。
        /// ACW、DCW 和 IR 在 SQLite 中以 TVInfo 前缀区分；CHECK1 依据该快照上传每一种已完成的电测模式，
        /// CHECK2 可从同一快照选择一条最终/AOI 汇总行，避免 UI 列表刷新顺序影响 MES 过程数据。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码，用于保持数据库接口一致。</param>
        /// <param name="SN">当前产品序列号，用于读取同一产品最新的各模式电测行。</param>
        /// <returns>按数据库 ID 升序排列的 ACW/DCW/IR 最新过程数据快照；同一模式多次测试时只保留最新一条。</returns>
        public static List<ElectricalTestProcessRow> GetStandardElectricalTestProcessRows(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            var result = new List<ElectricalTestProcessRow>();
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]GetStandardElectricalTestProcessRows-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return result;
                }

                string escapedSn = EscapeSqlLiteral(SN);
                string sql = $"SELECT ID, TAKEPHOTO1, RES, TVMAXVOLTAGE, DCW_STABLE_MAX_VOLTAGE, DCW_STABLE_MAX_CURRENT, TV_CURRENT_HIGH_LIMIT, TV_CURRENT_LOW_LIMIT, TVMAXCURRENT, TVMeterID, TVInfo, TVRESULT, PRESSURE_MAX, PRESSURE_AVERAGE, PRESSURE_MIN, PRESSURE_RESULT, TAKEPHOTO2 FROM BusbarCompressionData WHERE sn='{escapedSn}' AND (TVInfo LIKE '[ACW]%' OR TVInfo LIKE '[DCW]%' OR TVInfo LIKE '[IR]%') ORDER BY ID DESC";
                // 标准线 reader 必须读回本批三列，供 CHECK1 上传 MES 时与本地值一致。
                DataTable dt = Read(sql, _connstr);
                if (dt == null || dt.Rows.Count == 0)
                {
                    WriteErrorLog("[追踪]GetStandardElectricalTestProcessRows-无电测行", "未查询到ACW/DCW/IR过程数据", SN, WOCODE);
                    return result;
                }

                var latestByMode = new Dictionary<string, ElectricalTestProcessRow>(StringComparer.OrdinalIgnoreCase);
                foreach (DataRow row in dt.Rows)
                {
                    string tvInfo = row["TVInfo"]?.ToString() ?? string.Empty;
                    string mode;
                    if (tvInfo.StartsWith("[IR]", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = "IR";
                    }
                    else if (tvInfo.StartsWith("[DCW]", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = "DCW";
                    }
                    else
                    {
                        mode = "ACW";
                    }

                    if (latestByMode.ContainsKey(mode))
                    {
                        continue;
                    }

                    long id;
                    long.TryParse(row["ID"]?.ToString(), out id);
                    latestByMode[mode] = new ElectricalTestProcessRow
                    {
                        Id = id,
                        TestMode = mode,
                        TakePhoto1 = TryParseDbBool(row["TAKEPHOTO1"]),
                        Res = ParseDbFloat(row["RES"]),
                        TVMaxVoltage = ParseDbFloat(row["TVMAXVOLTAGE"]),
                        DCStableMaxVoltage = ParseNullableVoltage(row["DCW_STABLE_MAX_VOLTAGE"]),
                        DCStableMaxCurrent = ParseNullableVoltage(row["DCW_STABLE_MAX_CURRENT"]),
                        CurrentHighLimit = ParseNullableVoltage(row["TV_CURRENT_HIGH_LIMIT"]),
                        CurrentLowLimit = ParseNullableVoltage(row["TV_CURRENT_LOW_LIMIT"]),
                        TVMaxCurrent = ParseDbFloat(row["TVMAXCURRENT"]),
                        TVMeterID = row["TVMeterID"]?.ToString() ?? string.Empty,
                        TVInfo = tvInfo,
                        TVResult = TryParseDbBool(row["TVRESULT"]),
                        PressureMax = ParseDbUInt32(row["PRESSURE_MAX"]),
                        PressureAverage = ParseDbUInt32(row["PRESSURE_AVERAGE"]),
                        PressureMin = ParseDbUInt32(row["PRESSURE_MIN"]),
                        PressureResult = TryParseDbBool(row["PRESSURE_RESULT"]),
                        TakePhoto2 = TryParseDbBool(row["TAKEPHOTO2"]),
                        HasTakePhoto2 = row["TAKEPHOTO2"] != DBNull.Value && !string.IsNullOrWhiteSpace(Convert.ToString(row["TAKEPHOTO2"]))
                    };
                }

                result = latestByMode.Values.OrderBy(r => r.Id).ToList();
                WriteErrorLog("[追踪]GetStandardElectricalTestProcessRows-读取完成",
                    $"rows={result.Count}, modes={string.Join(",", result.Select(r => r.TestMode).ToArray())}",
                    SN, WOCODE);
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]GetStandardElectricalTestProcessRows失败", $"异常: {ex.Message}", SN, WOCODE);
            }

            return result;
            }
        }

        /// <summary>
        /// 读取标准产线同一 SN 最新非 IR 过程记录ID，作为本轮扫码、复测与CHECK上传之间的轮次边界。
        /// 每个 SN 独立查询；耐压1、耐压2并行产生的其它产品记录即使ID交错，也不会改变当前产品的边界。
        /// 空白占位行保留在边界内，用于识别“本轮已扫码但尚未形成ACW/DCW结果”的参数下发失败场景。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码，用于保持数据库定位接口一致。</param>
        /// <param name="SN">CHECK当前处理的产品序列号；查询条件只覆盖该SN。</param>
        /// <returns>找到记录时返回同SN最新非IR记录ID；数据库或记录不可用时返回 -1，调用方应停止MES过程上传。</returns>
        public static long GetLatestStandardAttemptRecordId(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string connstring = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstring))
                {
                    WriteErrorLog("[追踪]GetLatestStandardAttemptRecordId-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return -1;
                }

                string escapedSn = EscapeSqlLiteral(SN);
                return GetLatestBusbarRecordId(connstring, $"sn='{escapedSn}' AND {NonIrTvInfoCondition}");
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]GetLatestStandardAttemptRecordId失败", $"异常: {ex.Message}", SN, WOCODE);
                return -1;
            }
            }
        }

        /// <summary>
        /// 按精确 rowId 读取本轮扫码行的可空快照，用于「本轮无电测」上传分支。
        /// 不按 TVInfo 前缀过滤，也不跨轮次取最新行；若目标行已是 ACW/DCW/IR/AOI 电测行则返回 null，
        /// 防止把历史电测行或已有电测证据误当未测行上传。所有空字段保持 NULL 语义。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码。</param>
        /// <param name="SN">当前产品序列号，用于校验目标行归属。</param>
        /// <param name="rowId">本轮扫码行 ID。</param>
        /// <returns>本轮扫码行快照；行不存在或属于电测行时返回 null。</returns>
        public static NullableAttemptSnapshotRow GetStandardAttemptSnapshotRow(string WOCODE, string PARTNOID, string SN, long rowId)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (rowId <= 0 || string.IsNullOrWhiteSpace(SN)) return null;
            try
            {
                string connstring = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstring)) return null;

                string sql = "SELECT ID, STATIONCODE, EQUIPMENTID, PARTNOID, WOCODE, SN, TAKEPHOTO1, RES, "
                    + "TVMAXVOLTAGE, DCW_STABLE_MAX_VOLTAGE, TVMAXCURRENT, TVMeterID, TVInfo, TVRESULT, "
                    + "PRESSURE_MAX, PRESSURE_AVERAGE, PRESSURE_MIN, PRESSURE_RESULT, TAKEPHOTO2, "
                    + "FAILURE_CODE, RISK_LEVEL, FAILURE_NAME "
                    + "FROM BusbarCompressionData WHERE ID=@id AND SN=@sn";
                DataTable dt;
                using (var db = new SQLiteConnection(connstring))
                using (var cmd = new SQLiteCommand(sql, db))
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.Parameters.AddWithValue("@id", rowId);
                    cmd.Parameters.AddWithValue("@sn", SN);
                    dt = new DataTable();
                    using (var adapter = new SQLiteDataAdapter(cmd))
                    {
                        adapter.Fill(dt);
                    }
                }
                if (dt == null || dt.Rows.Count != 1) return null;

                DataRow r = dt.Rows[0];
                string tvInfo = r["TVInfo"] == DBNull.Value ? null : Convert.ToString(r["TVInfo"]);
                if (!string.IsNullOrEmpty(tvInfo)
                    && (tvInfo.StartsWith("[ACW]", StringComparison.OrdinalIgnoreCase)
                        || tvInfo.StartsWith("[DCW]", StringComparison.OrdinalIgnoreCase)
                        || tvInfo.StartsWith("[IR]", StringComparison.OrdinalIgnoreCase)
                        || tvInfo.StartsWith("[AOI]", StringComparison.OrdinalIgnoreCase)))
                {
                    WriteErrorLog("[追踪]GetStandardAttemptSnapshotRow-拒绝电测行",
                        $"rowId={rowId}, TVInfo={tvInfo}", SN, WOCODE);
                    return null;
                }

                long id;
                long.TryParse(Convert.ToString(r["ID"]), out id);
                return new NullableAttemptSnapshotRow
                {
                    Id = id,
                    StationCode = r["STATIONCODE"] == DBNull.Value ? null : Convert.ToString(r["STATIONCODE"]),
                    EquipmentId = r["EQUIPMENTID"] == DBNull.Value ? null : Convert.ToString(r["EQUIPMENTID"]),
                    PartNoId = r["PARTNOID"] == DBNull.Value ? null : Convert.ToString(r["PARTNOID"]),
                    WoCode = r["WOCODE"] == DBNull.Value ? null : Convert.ToString(r["WOCODE"]),
                    Sn = r["SN"] == DBNull.Value ? null : Convert.ToString(r["SN"]),
                    TakePhoto1 = ParseNullableBool(r["TAKEPHOTO1"]),
                    Res = ParseNullableFloat(r["RES"]),
                    TVMaxVoltage = ParseNullableFloat(r["TVMAXVOLTAGE"]),
                    DCStableMaxVoltage = ParseNullableFloat(r["DCW_STABLE_MAX_VOLTAGE"]),
                    TVMaxCurrent = ParseNullableFloat(r["TVMAXCURRENT"]),
                    TVMeterID = r["TVMeterID"] == DBNull.Value ? null : Convert.ToString(r["TVMeterID"]),
                    TVInfo = tvInfo,
                    TVResult = ParseNullableBool(r["TVRESULT"]),
                    PressureMax = ParseNullableUInt32(r["PRESSURE_MAX"]),
                    PressureAverage = ParseNullableUInt32(r["PRESSURE_AVERAGE"]),
                    PressureMin = ParseNullableUInt32(r["PRESSURE_MIN"]),
                    PressureResult = ParseNullableBool(r["PRESSURE_RESULT"]),
                    TakePhoto2 = ParseNullableBool(r["TAKEPHOTO2"]),
                    FailureCode = r["FAILURE_CODE"] == DBNull.Value ? null : Convert.ToString(r["FAILURE_CODE"]),
                    RiskLevel = r["RISK_LEVEL"] == DBNull.Value ? null : Convert.ToString(r["RISK_LEVEL"]),
                    FailureName = r["FAILURE_NAME"] == DBNull.Value ? null : Convert.ToString(r["FAILURE_NAME"])
                };
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("GetStandardAttemptSnapshotRow", SN, WOCODE, ex);
                WriteErrorLog("[数据库异常]GetStandardAttemptSnapshotRow失败", $"rowId={rowId}, 异常: {ex.Message}", SN, WOCODE);
                return null;
            }
            }
        }

        /// <summary>
        /// MES 上传成功后按 rowId 回写本轮「未测」TVInfo 标记，同时作为本轮已上传的幂等标志。
        /// 仅允许更新 TVInfo 为空或已是同一标记的行；绝不覆盖已有电测行（[ACW]/[DCW]/[IR]/[AOI]）。
        /// 调用时机必须在 MES 写入成功之后：MES 失败时不回写，保留下次重试机会。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号。</param>
        /// <param name="PARTNOID">当前产品规格编码。</param>
        /// <param name="SN">当前产品序列号，用于校验目标行归属。</param>
        /// <param name="rowId">本轮扫码行 ID。</param>
        /// <param name="marker">与 MES 一致的 TVInfo 标记。</param>
        /// <returns>确实更新了目标行时返回 true。</returns>
        public static bool UpdateProcessTvInfoMarker(string WOCODE, string PARTNOID, string SN, long rowId, string marker)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (rowId <= 0 || string.IsNullOrWhiteSpace(marker) || string.IsNullOrWhiteSpace(SN)) return false;
            try
            {
                string connstring = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstring)) return false;

                const string sql = @"UPDATE BusbarCompressionData SET TVInfo=@marker
                    WHERE ID=@id AND SN=@sn
                      AND (TVInfo IS NULL OR TRIM(TVInfo)='' OR TVInfo=@marker)
                      AND (TVInfo IS NULL OR (TVInfo NOT LIKE '[ACW]%' AND TVInfo NOT LIKE '[DCW]%'
                        AND TVInfo NOT LIKE '[IR]%' AND TVInfo NOT LIKE '[AOI]%'))";
                using (var db = new SQLiteConnection(connstring))
                using (var cmd = new SQLiteCommand(sql, db))
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.Parameters.AddWithValue("@marker", marker);
                    cmd.Parameters.AddWithValue("@id", rowId);
                    cmd.Parameters.AddWithValue("@sn", SN);
                    return cmd.ExecuteNonQuery() == 1;
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("UpdateProcessTvInfoMarker", SN, WOCODE, ex);
                WriteErrorLog("[数据库异常]UpdateProcessTvInfoMarker失败", $"rowId={rowId}, 异常: {ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 判断本轮电测行是否已成功上传 MES（正常路径幂等标志，不改 TVInfo 电测语义）。
        /// 仅在 MES 写入成功后才置位；MES 失败时保持未置位，允许下次 CHECK1 补传。
        /// </summary>
        public static bool IsMesUploaded(string WOCODE, string PARTNOID, string SN, long rowId)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (rowId <= 0) return false;
            try
            {
                string connstring = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstring)) return false;
                const string sql = "SELECT MES_UPLOADED FROM BusbarCompressionData WHERE ID=@id";
                using (var db = new SQLiteConnection(connstring))
                using (var cmd = new SQLiteCommand(sql, db))
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.Parameters.AddWithValue("@id", rowId);
                    object value = cmd.ExecuteScalar();
                    return value != null && value != DBNull.Value && Convert.ToString(value).Trim() == "1";
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("IsMesUploaded", SN, WOCODE, ex);
                WriteErrorLog("[追踪]IsMesUploaded失败", $"rowId={rowId}, 异常: {ex.Message}");
                return false;
            }
            }
        }

        /// <summary>按 rowId 标记本轮电测行已成功上传 MES；供重复 CHECK1 / MES 失败重试幂等判断。</summary>
        public static bool MarkMesUploaded(string WOCODE, string PARTNOID, string SN, long rowId)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (rowId <= 0 || string.IsNullOrWhiteSpace(SN)) return false;
            try
            {
                string connstring = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstring)) return false;
                const string sql = "UPDATE BusbarCompressionData SET MES_UPLOADED=1 WHERE ID=@id AND SN=@sn";
                using (var db = new SQLiteConnection(connstring))
                using (var cmd = new SQLiteCommand(sql, db))
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.Parameters.AddWithValue("@id", rowId);
                    cmd.Parameters.AddWithValue("@sn", SN);
                    return cmd.ExecuteNonQuery() == 1;
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("MarkMesUploaded", SN, WOCODE, ex);
                WriteErrorLog("[告警]MarkMesUploaded失败", $"rowId={rowId}, 异常: {ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// B 类复测入口拦截轮：清空本轮扫码行的阻值与压力残留值，保证本地与 MES 均为 NULL。
        /// 按 rowId 限定且仅影响 FAILURE_CODE=RETEST_LIMIT 的拦截行，绝不触碰历史电测行。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号。</param>
        /// <param name="PARTNOID">当前产品规格编码。</param>
        /// <param name="SN">当前产品序列号。</param>
        /// <param name="rowId">本轮扫码行 ID。</param>
        /// <returns>清空成功返回 true。</returns>
        public static bool ClearInterceptedAttemptMeasuredValues(string WOCODE, string PARTNOID, string SN, long rowId)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (rowId <= 0 || string.IsNullOrWhiteSpace(SN)) return false;
            try
            {
                string connstring = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(connstring)) return false;

                const string sql = @"UPDATE BusbarCompressionData
                    SET RES=NULL, PRESSURE_MAX=NULL, PRESSURE_AVERAGE=NULL, PRESSURE_MIN=NULL, PRESSURE_RESULT=NULL
                    WHERE ID=@id AND SN=@sn AND FAILURE_CODE='RETEST_LIMIT'";
                using (var db = new SQLiteConnection(connstring))
                using (var cmd = new SQLiteCommand(sql, db))
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.Parameters.AddWithValue("@id", rowId);
                    cmd.Parameters.AddWithValue("@sn", SN);
                    return cmd.ExecuteNonQuery() == 1;
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("ClearInterceptedAttemptMeasuredValues", SN, WOCODE, ex);
                WriteErrorLog("[数据库异常]ClearInterceptedAttemptMeasuredValues失败", $"rowId={rowId}, 异常: {ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 检查产品是否为双测模式（同一SN有两条记录，分别带[ACW]和[DCW]前缀）
        /// </summary>
        /// <param name="WOCODE">工单号</param>
        /// <param name="PARTNOID">产品料号</param>
        /// <param name="SN">产品序列号</param>
        /// <returns>是否为双测模式</returns>
        public static bool IsDualTestMode(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr)) return false;

                // 查询最近两条记录的TVInfo
                string sql = $"SELECT TVInfo FROM BusbarCompressionData WHERE sn='{SN}' ORDER BY id DESC LIMIT 2";
                DataTable dt = Read(sql, _connstr);

                if (dt != null && dt.Rows.Count >= 2)
                {
                    string tvInfo1 = dt.Rows[0]["TVInfo"]?.ToString() ?? "";
                    string tvInfo2 = dt.Rows[1]["TVInfo"]?.ToString() ?? "";

                    // 检查是否一条是ACW一条是DCW
                    bool hasACW = tvInfo1.StartsWith("[ACW]") || tvInfo2.StartsWith("[ACW]");
                    bool hasDCW = tvInfo1.StartsWith("[DCW]") || tvInfo2.StartsWith("[DCW]");

                    return hasACW && hasDCW;
                }
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]IsDualTestMode检查失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }

        /// <summary>
        /// 获取双测模式下的综合测试结果
        /// 只有ACW和DCW都合格时才返回合格
        /// </summary>
        /// <param name="WOCODE">工单号</param>
        /// <param name="PARTNOID">产品料号</param>
        /// <param name="SN">产品序列号</param>
        /// <param name="acwResult">输出：ACW测试结果</param>
        /// <param name="dcwResult">输出：DCW测试结果</param>
        /// <returns>综合结果：0=全部合格，2=耐压不合格</returns>
        public static int GetDualTestResult(string WOCODE, string PARTNOID, string SN, out bool acwResult, out bool dcwResult)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            acwResult = false;
            dcwResult = false;

            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr)) return 2;

                // 查询最近两条记录
                string sql = $"SELECT TVInfo, TVRESULT, TVMAXVOLTAGE FROM BusbarCompressionData WHERE sn='{SN}' ORDER BY id DESC LIMIT 2";
                DataTable dt = Read(sql, _connstr);

                if (dt != null && dt.Rows.Count >= 2)
                {
                    for (int i = 0; i < dt.Rows.Count; i++)
                    {
                        string tvInfo = dt.Rows[i]["TVInfo"]?.ToString() ?? "";
                        bool tvResult = TryParseDbBool(dt.Rows[i]["TVRESULT"]);
                        float tvMaxVoltage = 0;
                        float.TryParse(dt.Rows[i]["TVMAXVOLTAGE"]?.ToString(), out tvMaxVoltage);

                        bool isPass = tvResult && tvMaxVoltage > 0 && tvMaxVoltage != -1;

                        if (tvInfo.StartsWith("[ACW]"))
                        {
                            acwResult = isPass;
                        }
                        else if (tvInfo.StartsWith("[DCW]"))
                        {
                            dcwResult = isPass;
                        }
                    }
                }

                // 双测模式下，两个都合格才算合格
                return (acwResult && dcwResult) ? 0 : 2;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]GetDualTestResult失败", $"异常: {ex.Message}", SN, WOCODE);
                return 2;
            }
            }
        }

        /// <summary>
        /// 检查产品是否为多测模式（同一SN有两条或以上记录，可能包含[ACW]/[DCW]/[IR]）
        /// </summary>
        public static bool IsMultiTestMode(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr)) return false;

                // LIMIT 3：覆盖 ACW + DCW + IR 最多三行
                string sql = $"SELECT TVInfo FROM BusbarCompressionData WHERE sn='{SN}' ORDER BY id DESC LIMIT 3";
                DataTable dt = Read(sql, _connstr);

                if (dt == null || dt.Rows.Count < 2) return false;

                bool hasACW = false, hasDCW = false, hasIR = false;
                for (int i = 0; i < dt.Rows.Count; i++)
                {
                    string tvInfo = dt.Rows[i]["TVInfo"]?.ToString() ?? "";
                    if (tvInfo.StartsWith("[ACW]")) hasACW = true;
                    else if (tvInfo.StartsWith("[DCW]")) hasDCW = true;
                    else if (tvInfo.StartsWith("[IR]")) hasIR = true;
                }

                int typeCount = (hasACW ? 1 : 0) + (hasDCW ? 1 : 0) + (hasIR ? 1 : 0);
                return typeCount >= 2;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]IsMultiTestMode检查失败", $"异常: {ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 获取多测模式下的综合测试结果（ACW/DCW/IR）。
        /// 最近三条记录按 ID 倒序处理，同一模式只采用首条，避免历史复测记录改写较新结果。
        /// 该入口保留给旧调用路径；标准产线 CHECK1 使用当前工艺的期望模式进行本轮判定。
        /// </summary>
        public static int GetMultiTestResult(string WOCODE, string PARTNOID, string SN,
            out bool acwResult, out bool dcwResult, out bool irResult)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            acwResult = false;
            dcwResult = false;
            irResult = false;

            try
            {
                string _connstr = CheckDataBase(WOCODE, PARTNOID, SN);
                if (string.IsNullOrEmpty(_connstr)) return 2;

                string sql = $"SELECT TVInfo, TVRESULT, TVMAXVOLTAGE FROM BusbarCompressionData WHERE sn='{SN}' ORDER BY id DESC LIMIT 3";
                DataTable dt = Read(sql, _connstr);
                if (dt == null) return 2;

                bool acwFound = false, dcwFound = false, irFound = false;

                for (int i = 0; i < dt.Rows.Count; i++)
                {
                    string tvInfo = dt.Rows[i]["TVInfo"]?.ToString() ?? "";
                    bool tvResult = TryParseDbBool(dt.Rows[i]["TVRESULT"]);

                    float tvMaxVoltage = 0;
                    float.TryParse(dt.Rows[i]["TVMAXVOLTAGE"]?.ToString(), out tvMaxVoltage);

                    bool isPass = tvResult && tvMaxVoltage > 0;

                    if (tvInfo.StartsWith("[ACW]") && !acwFound)
                    {
                        acwFound = true;
                        // ACW/DCW：tvMaxVoltage=-1 或 0 视为无效
                        acwResult = isPass && tvMaxVoltage != -1;
                    }
                    else if (tvInfo.StartsWith("[DCW]") && !dcwFound)
                    {
                        dcwFound = true;
                        dcwResult = isPass && tvMaxVoltage != -1;
                    }
                    else if (tvInfo.StartsWith("[IR]") && !irFound)
                    {
                        irFound = true;
                        // IR：tvMaxVoltage 存储绝缘电阻（>0 即有效）
                        irResult = tvResult && tvMaxVoltage > 0;
                    }
                }

                // 所有找到的测试类型都必须通过
                bool allPass = (!acwFound || acwResult) && (!dcwFound || dcwResult) && (!irFound || irResult);
                return allPass ? 0 : 2;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]GetMultiTestResult失败", $"异常: {ex.Message}", SN, WOCODE);
                return 2;
            }
            }
        }

        /// <summary>
        /// 按当前工艺期望模式校验标准产线本轮电测结果。
        /// 期望列表中第一个 ACW/DCW 模式的最新记录作为本轮起点，后续模式只接受 ID 不早于该起点的记录。
        /// 单测、双测和已执行 IR 共用该口径；同 SN 的历史复测行仍保留用于追溯。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码，保持标准电测查询接口一致。</param>
        /// <param name="SN">CHECK1 当前处理的产品序列号。</param>
        /// <param name="expectedModes">按本轮工艺顺序排列的 ACW/DCW/IR 期望模式。</param>
        /// <returns>0 表示所有期望模式已形成有效合格结果；2 表示存在缺失、未完成或仪器判定不合格。</returns>
        private static int GetExpectedElectricalTestResult(string WOCODE, string PARTNOID, string SN, IList<string> expectedModes)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (expectedModes == null || expectedModes.Count == 0)
            {
                WriteErrorLog("[电测判定]CHECK1-期望模式为空",
                    "当前工艺未生成ACW/DCW期望模式，返回值=2",
                    SN, WOCODE);
                return 2;
            }

            List<ElectricalTestProcessRow> rows = GetStandardElectricalTestProcessRows(WOCODE, PARTNOID, SN);
            string firstNonIrMode = expectedModes.FirstOrDefault(mode =>
                !string.Equals(mode, "IR", StringComparison.OrdinalIgnoreCase));
            ElectricalTestProcessRow roundStartRow = rows
                .Where(row => string.Equals(row.TestMode, firstNonIrMode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(row => row.Id)
                .FirstOrDefault();

            if (roundStartRow == null)
            {
                WriteErrorLog("[电测判定]CHECK1-本轮起点缺失",
                    $"期望首模式={firstNonIrMode}，未找到对应电测行，返回值=2",
                    SN, WOCODE);
                return 2;
            }

            var currentRows = rows
                .Where(row => row.Id >= roundStartRow.Id)
                .ToDictionary(row => row.TestMode, row => row, StringComparer.OrdinalIgnoreCase);
            var missingModes = expectedModes
                .Where(mode => !currentRows.ContainsKey(mode))
                .ToList();
            if (missingModes.Count > 0)
            {
                WriteErrorLog("[电测判定]CHECK1-本轮模式缺失",
                    $"本轮起点ID={roundStartRow.Id}，期望模式={string.Join(",", expectedModes)}，缺失模式={string.Join(",", missingModes)}，返回值=2",
                    SN, WOCODE);
                return 2;
            }

            foreach (string mode in expectedModes)
            {
                ElectricalTestProcessRow row = currentRows[mode];
                if (!row.TVResult || row.TVMaxVoltage <= 0)
                {
                    WriteErrorLog("[电测判定]CHECK1-本轮模式不合格",
                        $"本轮起点ID={roundStartRow.Id}，模式={mode}，记录ID={row.Id}，TVRESULT={(row.TVResult ? 1 : 0)}，TVMAXVOLTAGE={row.TVMaxVoltage}，TVInfo={row.TVInfo}，返回值=2",
                        SN, WOCODE);
                    return 2;
                }
            }

            return 0;
            }
        }

        /// <summary>
        /// 解析数据库中的“布尔”字段：兼容 1/0、true/false、True/False 等历史写法。
        /// </summary>
        private static bool TryParseDbBool(object value)
        {
            try
            {
                if (value == null || value == DBNull.Value) return false;

                // 先按整数解析（SQLite里常见 1/0）
                if (value is long l) return l != 0;
                if (value is int i) return i != 0;
                if (value is short s) return s != 0;
                if (value is byte b) return b != 0;

                var text = value.ToString()?.Trim();
                if (string.IsNullOrEmpty(text)) return false;

                if (int.TryParse(text, out var n)) return n != 0;
                if (bool.TryParse(text, out var bb)) return bb;

                // 一些奇怪的写法兜底
                if (string.Equals(text, "Y", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(text, "N", StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch
            {
                // ignore
            }
            return false;
        }

        /// <summary>
        /// 更新产品的第二次拍照（外观检测/AOI）结果。
        /// CHECK2 的最终出站判定以普通非 IR 电测记录作为基础行；AOI 结果也写回该行，
        /// 避免 IR 独立电测行成为同 SN 最新记录时截走外观结果。
        /// TAKEPHOTO2=true 表示本轮 AOI 已拍齐且全部判定工具 OK；部分指令 OK 或存在未完成工具时不应写入 true。
        /// </summary>
        /// <param name="WOCODE">工单号，用于定位本地库。</param>
        /// <param name="PARTNOID">料号，用于定位本地库。</param>
        /// <param name="SN">产品序列号，写入同 SN 最新非 IR 行。</param>
        /// <param name="TakePhoto2">AOI 外观是否可放行；true 仅表示拍齐且全 OK，false 表示 NG 或尚未拍齐。</param>
        /// <returns>true 表示 SQL 更新影响了目标行；false 表示连接失败、目标行不存在或执行异常。</returns>
        public static bool UpdateTakePhoto2(string WOCODE, string PARTNOID, string SN, bool TakePhoto2)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[追踪]UpdateTakePhoto2-连接串为空", "CheckDataBase返回空", SN, WOCODE);
                    return false;
                }

                string targetSql = $"SELECT ID, TAKEPHOTO2 FROM BusbarCompressionData WHERE id=(SELECT max(id) from BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                DataTable beforeUpdate = Read(targetSql, _connstr);
                string targetId = beforeUpdate != null && beforeUpdate.Rows.Count > 0
                    ? beforeUpdate.Rows[0]["ID"]?.ToString()
                    : string.Empty;
                string beforeTakePhoto2 = beforeUpdate != null && beforeUpdate.Rows.Count > 0
                    ? beforeUpdate.Rows[0]["TAKEPHOTO2"]?.ToString()
                    : string.Empty;

                if (string.IsNullOrWhiteSpace(targetId))
                {
                    WriteErrorLog("[追踪]UpdateTakePhoto2-目标行不存在",
                        $"待写入TAKEPHOTO2={(TakePhoto2 ? 1 : 0)}({(TakePhoto2 ? "OK" : "NG")})，条件=SN最新非IR行，写入将返回失败",
                        SN, WOCODE);
                }

                string sql = $"UPDATE BusbarCompressionData SET TAKEPHOTO2 ={(TakePhoto2 ? 1 : 0)} WHERE id=(SELECT max(id) from BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                int c = excute_sql(sql, _connstr);
                DataTable afterUpdate = Read(targetSql, _connstr);
                string afterTakePhoto2 = afterUpdate != null && afterUpdate.Rows.Count > 0
                    ? afterUpdate.Rows[0]["TAKEPHOTO2"]?.ToString()
                    : string.Empty;

                WriteErrorLog("[追踪]UpdateTakePhoto2-写入依据",
                    $"targetId={targetId}, 待写入TAKEPHOTO2={(TakePhoto2 ? 1 : 0)}({(TakePhoto2 ? "OK" : "NG")}), 写入前=[{beforeTakePhoto2}], 写入后=[{afterTakePhoto2}], affectedRows={c}, 条件=SN最新非IR行",
                    SN, WOCODE);
                return c > 0;
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]UpdateTakePhoto2失败", $"异常: {ex.Message}", SN, WOCODE);
            }
            return false;
            }
        }
        /// <summary>
        /// 检查并准备数据库连接字符串
        /// 业务逻辑：按工单号（WOCODE）创建独立的SQLite数据库文件，实现数据隔离
        /// 设计思路：每个工单一个独立db文件，便于归档、迁移和追溯
        /// 自动初始化：如果数据库文件不存在，从default.db模板复制创建
        /// 线程安全：使用静态锁保护文件复制操作，防止并发复制导致的异常
        /// </summary>
        /// <returns>返回数据库连接字符串，失败返回空字符串</returns>
        public static string CheckDataBase(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            return PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, true);
            }
        }

        /// <summary>在制产品只打开原库，防止缺失历史隔离和次数记录时生成空库。</summary>
        /// <param name="WOCODE">工单号，定位库文件。</param>
        /// <param name="PARTNOID">工单料号，兼容现有定位接口。</param>
        /// <param name="SN">用于设备异常追溯。</param>
        /// <param name="allowCreate">允许从模板建账时为 true。</param>
        /// <returns>工单连接串，缺库或打开异常时为空。</returns>
        private static string PrepareWorkOrderDatabase(string WOCODE, string PARTNOID, string SN, bool allowCreate)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string defaultdb = $"{Environment.CurrentDirectory}\\数据库\\default.db";
                //string db = $"{Environment.CurrentDirectory}\\数据库\\{PARTNOID}\\{WOCODE}\\{SN}.db";
                string db = Path.Combine(Environment.CurrentDirectory, "数据库", $"{WOCODE}.db");

                string dir = Path.GetDirectoryName(db);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                lock (dbFileLocker)
                {
                    if (!File.Exists(db))
                    {
                        if (!allowCreate)
                        {
                            WriteErrorLog("[数据库异常]在制工单库缺失", db, SN, WOCODE);
                            return string.Empty;
                        }
                        if (!File.Exists(defaultdb))
                        {
                            // 硬规矩 3：持锁期间禁止调用界面 Dispatcher（UiLog 最终走 writeLog -> Dispatcher），
                            // 推迟到锁释放后的线程池执行，锁内只写独立错误日志。
                            string uiNotice = $"模板数据库不存在请复制文件到目录: {defaultdb}";
                            ThreadPool.QueueUserWorkItem(_ => { try { UiLog?.Invoke(uiNotice); } catch { } });
                            WriteErrorLog("[数据库异常]CheckDataBase-模板缺失", $"模板数据库不存在: {defaultdb}，无法创建工单数据库", SN, WOCODE);
                            return string.Empty;
                        }
                        File.Copy(defaultdb, db);
                        lock (_schemaReadyPaths) { _schemaReadyPaths.Remove(db); }
                        WriteErrorLog("[数据库信息]CheckDataBase-新建数据库", $"从模板创建新数据库: {db}", SN, WOCODE);
                    }
                    string connectionString = BuildWorkOrderConnectionString(db);
                    EnsureSchemaColumns(connectionString, db);
                    return connectionString;
                }
            }
            catch (Exception ex)
            {
                WriteErrorLog("[数据库异常]CheckDataBase失败",
                    $"数据库检查异常: {ex.Message}", SN, WOCODE);
            }

            return string.Empty;
            }
        }

        /// <summary>已确认完成风险等级列迁移的库文件路径（进程内缓存，同一库只做一次 PRAGMA）。</summary>
        private static readonly HashSet<string> _schemaReadyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 为工单库补齐风险等级相关列，历史行保留 NULL。
        /// 一次 PRAGMA 完成全部列检查（含既有的 DCW_STABLE_MAX_VOLTAGE），后续访问走进程内缓存。
        /// 调用方：<see cref="CheckDataBase"/>（已持 dbFileLocker）。
        /// </summary>
        /// <param name="connectionString">已存在的工单 SQLite 数据库连接串。</param>
        /// <param name="dbPath">工单数据库文件完整路径，作为迁移缓存键。</param>
        private static void EnsureSchemaColumns(string connectionString, string dbPath)
        {
            lock (_schemaReadyPaths)
            {
                if (_schemaReadyPaths.Contains(dbPath)) return;
            }

            try
            {
                using (var connection = new SQLiteConnection(connectionString))
                {
                    ApplyBusyTimeout(connection);
                    var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var command = new SQLiteCommand("PRAGMA table_info(BusbarCompressionData)", connection) { CommandTimeout = 2 })
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read()) existing.Add(Convert.ToString(reader["name"]));
                    }
                    if (existing.Count == 0) throw new InvalidOperationException("工单库缺失 BusbarCompressionData 表");

                    AddColumnIfMissing(connection, existing, "DCW_STABLE_MAX_VOLTAGE", "REAL NULL");
                    AddColumnIfMissing(connection, existing, "DCW_STABLE_MAX_CURRENT", "REAL NULL");
                    AddColumnIfMissing(connection, existing, "TV_CURRENT_HIGH_LIMIT", "REAL NULL");
                    AddColumnIfMissing(connection, existing, "TV_CURRENT_LOW_LIMIT", "REAL NULL");
                    AddColumnIfMissing(connection, existing, "TV_TERMINAL_CODE", "TEXT NULL");
                    AddColumnIfMissing(connection, existing, "FAILURE_CODE", "TEXT NULL");
                    AddColumnIfMissing(connection, existing, "FAILURE_NAME", "TEXT NULL");
                    AddColumnIfMissing(connection, existing, "RISK_LEVEL", "TEXT NULL");
                    AddColumnIfMissing(connection, existing, "RETEST_SEQ", "INTEGER NULL");
                    AddColumnIfMissing(connection, existing, "MES_UPLOADED", "INTEGER NULL");
                    // 同 SN 最新行及历史隔离检查共用索引，工单增长时避免每个入口扫描全表。
                    using (var index = new SQLiteCommand("CREATE INDEX IF NOT EXISTS IX_Busbar_SN_ID ON BusbarCompressionData(SN,ID)", connection) { CommandTimeout = 2 })
                        index.ExecuteNonQuery();
                }

                lock (_schemaReadyPaths) { _schemaReadyPaths.Add(dbPath); }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("EnsureSchemaColumns", "", "", ex);
                WriteErrorLog("[数据库异常]EnsureSchemaColumns失败", $"异常: {ex.Message}，库={dbPath}", "", "");
                throw;
            }
        }

        /// <summary>缺列才 ALTER，避免重复迁移抛 duplicate column name。</summary>
        /// <param name="connection">已打开的连接。</param>
        /// <param name="existing">已存在的列名集合，插入成功后会同步更新。</param>
        /// <param name="columnName">列名。</param>
        /// <param name="columnType">SQLite 列类型定义。</param>
        private static void AddColumnIfMissing(SQLiteConnection connection, HashSet<string> existing, string columnName, string columnType)
        {
            if (existing.Contains(columnName)) return;
            string sql = $"ALTER TABLE BusbarCompressionData ADD COLUMN {columnName} {columnType}";
            using (var command = new SQLiteCommand(sql, connection) { CommandTimeout = 2 }) command.ExecuteNonQuery();
            existing.Add(columnName);
            WriteErrorLog("[数据库迁移]新增列", sql, "", "");
        }

        /// <summary>
        /// 耐压过程未形成有效仪器结果时，优先按压力结论在 NG2/NG3 之间分流。
        /// PLC 可能因压力联锁跳过耐压后直接进入 CHECK；若仍先回耐压 NG2，会把压力不良伪装成耐压不良。
        /// 本方法只服务「耐压记录无效/未测」路径；已有有效电压且仪器判定 FAIL 的路径仍由调用方直接回 2。
        /// </summary>
        /// <param name="pressureResultCell">当前产品最新非 IR 行的 PRESSURE_RESULT 字段原始值，来源与 CHECK 主查询同一行。</param>
        /// <param name="stageTag">流程阶段标识，如 CHECK1、CHECK2，写入追踪日志便于对照机器人回包。</param>
        /// <param name="sn">产品序列号，供追踪日志检索。</param>
        /// <param name="wocode">工单号，供追踪日志检索。</param>
        /// <param name="treatMissingPressureAsNg3">标准 CHECK 为 true，压力字段缺失按 NG3；tvOnlyMode 下为 false，缺失压力时仍按耐压缺失回 2。</param>
        /// <returns>压力不合格或按口径视为缺失时返回 3；压力合格时返回 2，表示仍按耐压缺失回 NG2。</returns>
        private static int ResolveNg2OrPressureNg3WhenTvInvalid(
            object pressureResultCell,
            string stageTag,
            string sn,
            string wocode,
            bool treatMissingPressureAsNg3)
        {
            string s_pressureResult = pressureResultCell?.ToString();

            if (string.IsNullOrWhiteSpace(s_pressureResult))
            {
                if (treatMissingPressureAsNg3)
                {
                    WriteErrorLog($"[数据缺失]{stageTag}-无有效耐压时PRESSURE_RESULT为空",
                        "耐压未形成有效结果且PRESSURE_RESULT为空，优先返回=3，避免将压力数据缺失误报为耐压NG2",
                        sn, wocode);
                    return 3;
                }

                WriteErrorLog($"[追踪]{stageTag}-无有效耐压且压力字段可跳过",
                    "tvOnlyMode下PRESSURE_RESULT为空，按耐压缺失返回=2",
                    sn, wocode);
                return 2;
            }

            bool pressureResult;
            if (s_pressureResult == "1")
            {
                pressureResult = true;
            }
            else if (s_pressureResult == "0")
            {
                pressureResult = false;
            }
            else if (!bool.TryParse(s_pressureResult, out pressureResult))
            {
                WriteErrorLog($"[数据异常]{stageTag}-无有效耐压时PRESSURE_RESULT解析失败",
                    $"原始值=[{s_pressureResult}]，优先返回=3，避免将压力数据异常误报为耐压NG2",
                    sn, wocode);
                return 3;
            }

            if (!pressureResult)
            {
                WriteErrorLog($"[业务判定]{stageTag}-无有效耐压时压力不合格优先NG3",
                    "耐压未形成有效结果且PRESSURE_RESULT=0，返回=3，避免将压力不良误报为耐压NG2",
                    sn, wocode);
                return 3;
            }

            WriteErrorLog($"[追踪]{stageTag}-无有效耐压且压力合格仍回NG2",
                "耐压未形成有效结果，压力合格，返回=2(耐压缺失口径)",
                sn, wocode);
            return 2;
        }

        /// <summary>
        /// 第一次综合校验：检查产品是否通过了前置工序的所有测试项目。
        /// CHECK1 的基础字段来自同 SN 最新非 IR 记录；标准产线传入当前工艺期望模式后，
        /// ACW/DCW/IR 只在本轮 ID 边界内参与综合判定，绝缘电阻与普通耐压持续使用独立模式口径。
        /// 业务场景：在CHECK1工位（外观检测前）进行的数据完整性和合格性校验
        /// 校验项目：拍照留底(TakePhoto1) + 电阻测试(RES) + 耐压测试(TVResult) + 压力(PRESSURE_RESULT)
        /// 分流口径：耐压字段空/0/-1 等未形成有效结果时，先按压力结论回 NG3，避免 PLC 跳过耐压后把压力不良报成 NG2；
        /// 已有有效电压且仪器判定 FAIL 时仍回 NG2，不改动真耐压不合格语义。
        /// 返回值说明：
        ///   0 = 全部合格
        ///   1 = 拍照留底不良（TakePhoto1=false 或数据解析失败 或数据库异常）
        ///   2 = 耐压测试不合格（有效耐压记录判定失败，或耐压缺失且压力合格）
        ///   3 = 阻值或压力测试不合格（RES 超阈值、PRESSURE_RESULT=false 或相关字段缺失/解析失败）
        /// 注意：所有系统异常都会被映射为业务不良返回，通过独立日志详细记录实际原因
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地 SQLite 工单库。</param>
        /// <param name="PARTNOID">当前产品规格编码，用于保持扫码、电测与 CHECK1 产品身份一致。</param>
        /// <param name="SN">CHECK1 从 PLC 产品码中读取的序列号。</param>
        /// <param name="resMax">当前 MES 工艺下发的接触电阻上限，单位沿用现场阻值采集标定。</param>
        /// <param name="aoiOnlyMode">AOI 独立模式标记；启用时只校验拍照留底，电测和压力字段不参与放行。</param>
        /// <param name="tvOnlyMode">纯电测归档标记；启用时跳过拍照留底字段，保留阻值、耐压和已有压力结果判定。</param>
        /// <param name="expectedElectricalModes">标准产线当前工艺期望的 ACW/DCW/IR 模式顺序；传入时以第一项非 IR 模式划定本轮记录边界，空值保留旧调用路径。</param>
        /// <returns>错误代码：0=合格，1=拍照不良，2=耐压不良，3=阻值或压力不良</returns>
        public static int Check1(string WOCODE, string PARTNOID, string SN, float resMax = 50, bool aoiOnlyMode = false, bool tvOnlyMode = false,
            IEnumerable<string> expectedElectricalModes = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                if (string.IsNullOrEmpty(_connstr))
                {
                    // 【系统异常】数据库连接失败
                    WriteErrorLog("[数据库异常]CHECK1-连接失败",
                        "数据库连接字符串获取失败，数据库文件不存在或创建失败，标准线走NG1工单核验异常",
                        SN, WOCODE);
                    return tvOnlyMode ? 2 : 1;
                }

                if (!string.IsNullOrEmpty(_connstr))
                {
                    string sql = $"SELECT ID, SN, TAKEPHOTO1, RES, TVMAXVOLTAGE, TVRESULT, PRESSURE_RESULT FROM BusbarCompressionData  where ID=(SELECT max(ID)  FROM BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                    DataTable dt;
                    DbQueryState queryState = ReadByState(sql, _connstr, "CHECK1-判定读取", SN, WOCODE, out dt);

                    if (queryState == DbQueryState.QueryFailed)
                    {
                        // 查询失败（locked/busy 退避等待耗尽），与「记录不存在」严格分开；
                        // 保持现有 NG1 判定与上传报工行为，仅把日志原因写清是查询失败。
                        WriteErrorLog("[数据库异常]CHECK1-查询失败",
                            $"判定读取查询失败（非记录不存在），保持现有NG1口径，返回值={(tvOnlyMode ? 2 : 1)}，SQL=[{sql}]",
                            SN, WOCODE);
                        return tvOnlyMode ? 2 : 1;
                    }

                    if (queryState == DbQueryState.NoRows)
                    {
                        // 真没记录（未扫码/绕站）：立即按现有口径走，不重试。
                        WriteErrorLog("[数据缺失]CHECK1-记录不存在",
                            $"产品数据不存在（真没记录，未重试），可能未扫码进站或绕站，SQL=[{sql}]，返回值={(tvOnlyMode ? 2 : 1)}",
                            SN, WOCODE);
                        return tvOnlyMode ? 2 : 1;
                    }
                    
                    if (dt != null && dt.Rows.Count > 0)
                    {
                        // 记录查询到的记录详情
                        string recordId = dt.Rows[0]["SN"]?.ToString() ?? "未知";
                        string dbPath = GetDbPathFromConnectionString(_connstr);
                        WriteErrorLog("[调试信息]CHECK1-查询记录详情",
                            $"数据库文件={dbPath}, readId={dt.Rows[0]["ID"]?.ToString()}, SN={recordId}, TAKEPHOTO1原始值=[{dt.Rows[0]["TAKEPHOTO1"]?.ToString()}], RES=[{dt.Rows[0]["RES"]?.ToString()}], TVRESULT=[{dt.Rows[0]["TVRESULT"]?.ToString()}]",
                            SN, WOCODE);
                        
                        if (!tvOnlyMode)
                        {
                            // 1. 先解析拍照留底（必须字段）
                            bool _takephoto1 = false;
                            string s_takephoto1 = dt.Rows[0]["TAKEPHOTO1"]?.ToString();

                            // TAKEPHOTO1 为空（拍照结果未知）与明确为 0（拍照不良）分开记录。
                            // 空时先回读一次（带锁等待），仍空保持现有 NG1，但日志注明"拍照结果未知"而非"拍照不良"。
                            if (string.IsNullOrWhiteSpace(s_takephoto1))
                            {
                                DataTable refresh;
                                DbQueryState refreshState = ReadByState(sql, _connstr, "CHECK1-TAKEPHOTO1回读", SN, WOCODE, out refresh);
                                string refreshedRaw = refreshState == DbQueryState.Found
                                    ? Convert.ToString(refresh.Rows[0]["TAKEPHOTO1"])
                                    : s_takephoto1;
                                WriteErrorLog("[数据缺失]CHECK1-TAKEPHOTO1为空-拍照结果未知",
                                    $"TAKEPHOTO1字段为空（拍照结果未知，非拍照不良；可能UpdateTakePhoto1写库失败），回读状态={refreshState}，回读原始值=[{refreshedRaw}]，保持现有NG1口径，返回值=1",
                                    SN, WOCODE);
                                return 1;
                            }

                            _takephoto1 = TryParseDbBool(dt.Rows[0]["TAKEPHOTO1"]);

                            if (!_takephoto1)
                            {
                                WriteErrorLog("[业务判定]CHECK1-拍照留底不良",
                                    $"TAKEPHOTO1字段值为false，拍照留底失败，返回值=1，数据库文件={dbPath}，查询SQL={sql}",
                                    SN, WOCODE);
                                return 1;
                            }

                            // AOI-only模式：仅检查拍照留底，不检查任何电测相关字段（TV/RES/压力）
                            // 说明：该模式下不伪造耐压/电测记录，电测字段允许为空或默认值。
                            if (aoiOnlyMode)
                            {
                                return 0;
                            }
                        }

                        // 2. 解析阻值（必须字段）
                        float _res = -1;
                        string s_res = dt.Rows[0]["RES"]?.ToString();
                        
                        if (string.IsNullOrWhiteSpace(s_res))
                        {
                             WriteErrorLog("[数据缺失]CHECK1-字段为空-RES",
                                "RES字段为空，可能是UpdateTV执行失败，返回值=3",
                                SN, WOCODE);
                            return 3;
                        }

                        if (!float.TryParse(s_res, out _res))
                        {
                            WriteErrorLog("[数据异常]CHECK1-字段解析错误-RES",
                                $"RES字段解析失败，原始值=[{s_res}]，返回值=3",
                                SN, WOCODE);
                            return 3;
                        }

                        // 3. 优先判断阻值，阻值不良时无需检查耐压（PLC可能未执行耐压测试）
                        if (_res > resMax)
                        {
                            WriteErrorLog("[追踪]CHECK1-阻值阈值判定NG3",
                                $"RES={_res} > resMax={resMax}，直接返回=3(阻值不合格)",
                                SN, WOCODE);
                            return 3;
                        }

                        // 4. 阻值合格后，继续校验耐压字段
                            float _tvmaxvoltage = -1;
                            string s_tvmaxvoltage = dt.Rows[0]["TVMAXVOLTAGE"]?.ToString();

                            if (string.IsNullOrWhiteSpace(s_tvmaxvoltage))
                            {
                                WriteErrorLog("[数据缺失]CHECK1-字段为空-TVMAXVOLTAGE",
                                   "TVMAXVOLTAGE字段为空，可能是UpdateTV执行失败或PLC跳过耐压；无有效耐压时优先按压力分流",
                                   SN, WOCODE);
                                return ResolveNg2OrPressureNg3WhenTvInvalid(
                                    dt.Rows[0]["PRESSURE_RESULT"], "CHECK1", SN, WOCODE, !tvOnlyMode);
                            }

                            if (!float.TryParse(s_tvmaxvoltage, out _tvmaxvoltage))
                            {
                                WriteErrorLog("[数据异常]CHECK1-字段解析错误-TVMAXVOLTAGE",
                                    $"TVMAXVOLTAGE字段解析失败，原始值=[{s_tvmaxvoltage}]；无有效耐压时优先按压力分流",
                                    SN, WOCODE);
                                return ResolveNg2OrPressureNg3WhenTvInvalid(
                                    dt.Rows[0]["PRESSURE_RESULT"], "CHECK1", SN, WOCODE, !tvOnlyMode);
                            }
                            bool _tvresult = false;
                            string s_tvresult = dt.Rows[0]["TVRESULT"]?.ToString();

                            if (string.IsNullOrWhiteSpace(s_tvresult))
                            {
                                // TVRESULT为空也认为耐压数据缺失
                                WriteErrorLog("[数据缺失]CHECK1-字段为空-TVRESULT",
                                   "TVRESULT字段为空，可能是UpdateTV执行失败或PLC跳过耐压；无有效耐压时优先按压力分流",
                                   SN, WOCODE);
                                return ResolveNg2OrPressureNg3WhenTvInvalid(
                                    dt.Rows[0]["PRESSURE_RESULT"], "CHECK1", SN, WOCODE, !tvOnlyMode);
                            }

                            _tvresult = TryParseDbBool(dt.Rows[0]["TVRESULT"]);

                            // 5. 判断耐压测试结果
                            // 电压为 0/-1 视为未形成有效耐压记录（常见于 PLC 因压力联锁跳过耐压），优先按压力回 NG3。
                            // 已有有效电压且 TVResult=false 仍直接回 2，保留真耐压不合格语义。
                            if (_tvmaxvoltage == 0 || _tvmaxvoltage == -1)
                            {
                                return ResolveNg2OrPressureNg3WhenTvInvalid(
                                    dt.Rows[0]["PRESSURE_RESULT"], "CHECK1", SN, WOCODE, !tvOnlyMode);
                            }
                            if (!_tvresult)
                            {
                                return 2;
                            }

                        // 6. 判断压力结果（耐压已形成有效合格结果后的压力门禁；失败即返回NG3）
                        bool _pressureResult = false;
                        string s_pressureResult = dt.Rows[0]["PRESSURE_RESULT"]?.ToString();

                        if (string.IsNullOrWhiteSpace(s_pressureResult))
                        {
                            if (!tvOnlyMode)
                            {
                                WriteErrorLog("[数据缺失]CHECK1-字段为空-PRESSURE_RESULT",
                                   "PRESSURE_RESULT字段为空，可能是UpdatePressure执行失败，返回值=3",
                                   SN, WOCODE);
                                return 3;
                            }
                        }
                        else
                        {
                            // 兼容1/0和True/False两种存储格式
                            if (s_pressureResult == "1")
                            {
                                _pressureResult = true;
                            }
                            else if (s_pressureResult == "0")
                            {
                                _pressureResult = false;
                            }
                            else if (!bool.TryParse(s_pressureResult, out _pressureResult))
                            {
                                WriteErrorLog("[数据异常]CHECK1-字段解析错误-PRESSURE_RESULT",
                                   $"PRESSURE_RESULT字段解析失败，原始值=[{s_pressureResult}]，返回值=3",
                                   SN, WOCODE);
                                return 3;
                            }

                            if (!_pressureResult)
                            {
                                return 3;
                            }
                        }

                        // 7. 标准产线以当前工艺期望模式划定本轮边界；旧调用方保留历史多测判定口径。
                        List<string> expectedModes = expectedElectricalModes == null
                            ? new List<string>()
                            : expectedElectricalModes
                                .Where(mode => string.Equals(mode, "ACW", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(mode, "DCW", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(mode, "IR", StringComparison.OrdinalIgnoreCase))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                        if (expectedModes.Count > 0)
                        {
                            int expectedResult = GetExpectedElectricalTestResult(WOCODE, PARTNOID, SN, expectedModes);
                            if (expectedResult != 0)
                            {
                                return expectedResult;
                            }
                        }
                        else if (IsMultiTestMode(WOCODE, PARTNOID, SN))
                        {
                            bool acwResult, dcwResult, irResult;
                            int multiResult = GetMultiTestResult(WOCODE, PARTNOID, SN, out acwResult, out dcwResult, out irResult);
                            if (multiResult != 0)
                            {
                                WriteErrorLog("[多测模式]CHECK-综合判断",
                                    $"ACW={acwResult}, DCW={dcwResult}, IR={irResult}, 综合={multiResult}",
                                    SN, WOCODE);
                                return multiResult;
                            }
                        }

                        return 0;
                    }
                }


            }
            catch (Exception ex)
            {
                // 【系统异常】未捕获的异常
                WriteErrorLog("[系统异常]CHECK1-未捕获异常",
                    $"未捕获异常，类型=[{ex.GetType().Name}]，消息=[{ex.Message}]，堆栈=[{ex.StackTrace}]，返回值=1",
                    SN, WOCODE);
            }

            return tvOnlyMode ? 2 : 1;
            }
        }

        /// <summary>
        /// 双Y仅电测归档校验：跳过拍照/AOI，保留阻值、耐压与 ACW/DCW 双测综合判定。
        /// </summary>
        public static int CheckElectricalOnly(string WOCODE, string PARTNOID, string SN, float resMax = 50)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            return Check1(WOCODE, PARTNOID, SN, resMax, aoiOnlyMode: false, tvOnlyMode: true);
            }
        }

        /// <summary>
        /// 双Y仅电测归档校验。
        /// 该口径跳过拍照和 AOI 字段，按当前测试模式校验期望 ACW/DCW 行，避免单测产品被双测要求误判。
        /// </summary>
        /// <param name="WOCODE">当前产品工单号，用于定位本地工单数据库。</param>
        /// <param name="PARTNOID">当前产品规格编码。</param>
        /// <param name="SN">当前产品序列号。</param>
        /// <param name="resMax">阻值合格上限，单位沿用工艺参数配置。</param>
        /// <param name="requireAcw">true 表示本轮流程必须存在有效 ACW 过程行。</param>
        /// <param name="requireDcw">true 表示本轮流程必须存在有效 DCW 过程行。</param>
        /// <param name="recordIds">双Y当前工位会话的测试行 ID；传入集合时判定范围严格限定为本轮测试。</param>
        /// <returns>错误代码：0=合格，2=期望耐压数据缺失或不良，3=阻值或压力不良。</returns>
        public static int CheckElectricalOnlyDualTest(string WOCODE, string PARTNOID, string SN, float resMax = 50,
            bool requireAcw = true, bool requireDcw = true, IEnumerable<long> recordIds = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (!requireAcw && !requireDcw)
            {
                requireAcw = true;
            }

            List<ElectricalTestProcessRow> rows = recordIds == null
                ? GetElectricalTestProcessRows(WOCODE, PARTNOID, SN)
                : GetElectricalTestProcessRowsByIds(WOCODE, PARTNOID, SN, recordIds);
            List<ElectricalTestProcessRow> expectedRows = rows
                .Where(r => (requireAcw && string.Equals(r.TestMode, "ACW", StringComparison.OrdinalIgnoreCase))
                    || (requireDcw && string.Equals(r.TestMode, "DCW", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            List<ElectricalTestProcessRow> effectiveRows = expectedRows
                .GroupBy(r => r.TestMode, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(r => r.Id).First())
                .ToList();

            bool acwOk = !requireAcw || effectiveRows.Any(r => string.Equals(r.TestMode, "ACW", StringComparison.OrdinalIgnoreCase)
                && r.TVResult && r.TVMaxVoltage > 0 && r.TVMaxVoltage != -1);
            bool dcwOk = !requireDcw || effectiveRows.Any(r => string.Equals(r.TestMode, "DCW", StringComparison.OrdinalIgnoreCase)
                && r.TVResult && r.TVMaxVoltage > 0 && r.TVMaxVoltage != -1);

            if (!acwOk || !dcwOk)
            {
                WriteErrorLog("[多测模式]双Y电测综合判断",
                    $"期望ACW={requireAcw}, ACW={(acwOk ? "OK" : "NG")}, 期望DCW={requireDcw}, DCW={(dcwOk ? "OK" : "NG")}, rows={rows.Count}",
                    SN, WOCODE);
                return 2;
            }

            ElectricalTestProcessRow resNgRow = effectiveRows.FirstOrDefault(r => r.Res > resMax);
            if (resNgRow != null)
            {
                WriteErrorLog("[多测模式]双Y阻值判断",
                    $"模式={resNgRow.TestMode}, RES={FormatSqlNumber(resNgRow.Res)} > resMax={FormatSqlNumber(resMax)}",
                    SN, WOCODE);
                return 3;
            }

            ElectricalTestProcessRow pressureNgRow = effectiveRows.FirstOrDefault(r => !r.PressureResult);
            if (pressureNgRow != null)
            {
                WriteErrorLog("[多测模式]双Y压力判断",
                    $"模式={pressureNgRow.TestMode}, PRESSURE_RESULT=NG",
                    SN, WOCODE);
                return 3;
            }

            return 0;
            }
        }

        /// <summary>
        /// 第二次综合校验：检查产品是否通过了所有工序的测试项目（包括外观检测）。
        /// CHECK2 的基础字段来自同 SN 最新非 IR 记录，IR 行仍通过多测综合结果参与最终判定，
        /// 但不作为普通耐压、压力或 AOI 基础行读取。
        /// 业务场景：在CHECK2工位（最终下料前）进行的全流程数据校验
        /// 校验项目：Check1的所有项 + 外观检测(TakePhoto2/AOI)
        /// 分流口径与 Check1 一致：耐压未形成有效结果时优先按压力回 NG3；有效耐压 FAIL 仍回 NG2。
        /// 返回值说明：
        ///   0 = 全部合格
        ///   1 = 拍照留底不良（或数据库异常）
        ///   2 = 耐压测试不合格
        ///   3 = 阻值或压力测试不合格
        ///   4 = AOI外观检测不合格（TakePhoto2=false）
        /// 设计思路：Check2是最终出站校验，确保所有工序数据完整且合格
        /// 注意：所有系统异常都会被映射为业务不良返回，通过独立日志详细记录实际原因
        /// </summary>
        /// <returns>错误代码：0=合格，1~3同Check1，4=外观不良</returns>
        public static int Check2(string WOCODE, string PARTNOID, string SN, float resMax = 50, bool aoiOnlyMode = false)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);

                if (string.IsNullOrEmpty(_connstr))
                {
                    // 【系统异常】数据库连接失败
                    WriteErrorLog("[数据库异常]CHECK2-连接失败",
                        "数据库连接字符串获取失败，数据库文件不存在或创建失败，返回值:1(伪装为拍照不良)",
                        SN, WOCODE);
                    return 1;
                }

                if (!string.IsNullOrEmpty(_connstr))
                {
                    string sql = $"SELECT ID, SN, TAKEPHOTO1, RES, TVMAXVOLTAGE, TVRESULT, PRESSURE_RESULT, TAKEPHOTO2 FROM BusbarCompressionData  where ID=(SELECT max(ID)  FROM BusbarCompressionData WHERE sn='{SN}' AND {NonIrTvInfoCondition})";
                    DataTable dt;
                    DbQueryState queryState = ReadByState(sql, _connstr, "CHECK2-判定读取", SN, WOCODE, out dt);

                    if (queryState == DbQueryState.QueryFailed)
                    {
                        // 查询失败（locked/busy 退避等待耗尽）与「记录不存在」分开记录；
                        // 保持现有 NG1 判定与上传报工行为，仅把日志原因写清是查询失败。
                        WriteErrorLog("[数据库异常]CHECK2-查询失败",
                            $"判定读取查询失败（非记录不存在），保持现有NG1口径，返回值=1，SQL=[{sql}]",
                            SN, WOCODE);
                        return 1;
                    }

                    if (queryState == DbQueryState.NoRows)
                    {
                        WriteErrorLog("[数据缺失]CHECK2-记录不存在",
                            $"产品数据不存在（真没记录，未重试），可能未扫码进站或绕站，SQL=[{sql}]，返回值=1",
                            SN, WOCODE);
                        return 1;
                    }
                    
                    if (dt != null && dt.Rows.Count > 0)
                    {
                        WriteErrorLog("[追踪]CHECK2-TAKEPHOTO2读取依据",
                            $"readId={dt.Rows[0]["ID"]?.ToString()}, TAKEPHOTO2原始值=[{dt.Rows[0]["TAKEPHOTO2"]?.ToString()}], 解析值={(TryParseDbBool(dt.Rows[0]["TAKEPHOTO2"]) ? "OK" : "NG")}, 条件=SN最新非IR行",
                            SN, WOCODE);

                        // 1. 先解析拍照留底（必须字段）
                        bool _takephoto1 = false;
                        string s_takephoto1 = dt.Rows[0]["TAKEPHOTO1"]?.ToString();
                        
                        // TAKEPHOTO1 为空（拍照结果未知）与明确为 0（拍照不良）分开记录；空时先回读一次。
                        if (string.IsNullOrWhiteSpace(s_takephoto1))
                        {
                            DataTable refresh;
                            DbQueryState refreshState = ReadByState(sql, _connstr, "CHECK2-TAKEPHOTO1回读", SN, WOCODE, out refresh);
                            string refreshedRaw = refreshState == DbQueryState.Found
                                ? Convert.ToString(refresh.Rows[0]["TAKEPHOTO1"])
                                : s_takephoto1;
                            WriteErrorLog("[数据缺失]CHECK2-TAKEPHOTO1为空-拍照结果未知",
                                $"TAKEPHOTO1字段为空（拍照结果未知，非拍照不良；可能UpdateTakePhoto1写库失败），回读状态={refreshState}，回读原始值=[{refreshedRaw}]，保持现有NG1口径，返回值=1",
                                SN, WOCODE);
                            return 1;
                        }

                        _takephoto1 = TryParseDbBool(dt.Rows[0]["TAKEPHOTO1"]);

                        if (!_takephoto1)
                        {
                            return 1;
                        }

                        // AOI-only模式：跳过全部电测（TV/RES/压力），仅检查AOI外观(TAKEPHOTO2)
                        // 说明：该模式下不伪造耐压/电测记录，电测字段允许为空或默认值。
                        if (!aoiOnlyMode)
                        {
                            // 2. 解析阻值（必须字段）
                            float _res = -1;
                            string s_res = dt.Rows[0]["RES"]?.ToString();

                            if (string.IsNullOrWhiteSpace(s_res))
                            {
                                WriteErrorLog("[数据缺失]CHECK2-字段为空-RES",
                                    "RES字段为空，可能是UpdateTV执行失败，返回值:3",
                                    SN, WOCODE);
                                return 3;
                            }

                            if (!float.TryParse(s_res, out _res))
                            {
                                WriteErrorLog("[数据异常]CHECK2-字段解析错误-RES",
                                    $"RES字段解析失败，原始值=[{s_res}]，返回值:3",
                                    SN, WOCODE);
                                return 3;
                            }

                            // 3. 优先判断阻值，阻值不良时无需检查耐压（PLC可能未执行耐压测试）
                            if (_res > resMax)
                            {
                                WriteErrorLog("[追踪]CHECK2-阻值阈值判定NG3",
                                    $"RES={_res} > resMax={resMax}，直接返回=3(阻值不合格)",
                                    SN, WOCODE);
                                return 3;
                            }

                            // 4. 阻值合格后，继续校验耐压字段
                                float _tvmaxvoltage = -1;
                                string s_tvmaxvoltage = dt.Rows[0]["TVMAXVOLTAGE"]?.ToString();

                                if (string.IsNullOrWhiteSpace(s_tvmaxvoltage))
                                {
                                    WriteErrorLog("[数据缺失]CHECK2-字段为空-TVMAXVOLTAGE",
                                        "TVMAXVOLTAGE字段为空，可能是UpdateTV执行失败或PLC跳过耐压；无有效耐压时优先按压力分流",
                                        SN, WOCODE);
                                    return ResolveNg2OrPressureNg3WhenTvInvalid(
                                        dt.Rows[0]["PRESSURE_RESULT"], "CHECK2", SN, WOCODE, true);
                                }

                                if (!float.TryParse(s_tvmaxvoltage, out _tvmaxvoltage))
                                {
                                    WriteErrorLog("[数据异常]CHECK2-字段解析错误-TVMAXVOLTAGE",
                                        $"TVMAXVOLTAGE字段解析失败，原始值=[{s_tvmaxvoltage}]；无有效耐压时优先按压力分流",
                                        SN, WOCODE);
                                    return ResolveNg2OrPressureNg3WhenTvInvalid(
                                        dt.Rows[0]["PRESSURE_RESULT"], "CHECK2", SN, WOCODE, true);
                                }
                                bool _tvresult = false;
                                string s_tvresult = dt.Rows[0]["TVRESULT"]?.ToString();

                                if (string.IsNullOrWhiteSpace(s_tvresult))
                                {
                                    WriteErrorLog("[数据缺失]CHECK2-字段为空-TVRESULT",
                                        "TVRESULT字段为空，可能是UpdateTV执行失败或PLC跳过耐压；无有效耐压时优先按压力分流",
                                        SN, WOCODE);
                                    return ResolveNg2OrPressureNg3WhenTvInvalid(
                                        dt.Rows[0]["PRESSURE_RESULT"], "CHECK2", SN, WOCODE, true);
                                }

                                _tvresult = TryParseDbBool(dt.Rows[0]["TVRESULT"]);

                                // 5. 判断耐压测试结果
                                // 电压为 0/-1 视为未形成有效耐压记录，优先按压力回 NG3。
                                // 已有有效电压且 TVResult=false 仍直接回 2。
                                if (_tvmaxvoltage == 0 || _tvmaxvoltage == -1)
                                {
                                    return ResolveNg2OrPressureNg3WhenTvInvalid(
                                        dt.Rows[0]["PRESSURE_RESULT"], "CHECK2", SN, WOCODE, true);
                                }
                                if (!_tvresult)
                                {
                                    return 2;
                                }

                            // 6. 判断压力结果（耐压已形成有效合格结果后的压力门禁；失败即返回NG3）
                            bool _pressureResult = false;
                            string s_pressureResult = dt.Rows[0]["PRESSURE_RESULT"]?.ToString();

                            if (string.IsNullOrWhiteSpace(s_pressureResult))
                            {
                                WriteErrorLog("[数据缺失]CHECK2-字段为空-PRESSURE_RESULT",
                                   "PRESSURE_RESULT字段为空，可能是UpdatePressure执行失败，返回值:3",
                                   SN, WOCODE);
                                return 3;
                            }

                            // 兼容1/0和True/False两种存储格式
                            if (s_pressureResult == "1")
                            {
                                _pressureResult = true;
                            }
                            else if (s_pressureResult == "0")
                            {
                                _pressureResult = false;
                            }
                            else if (!bool.TryParse(s_pressureResult, out _pressureResult))
                            {
                                WriteErrorLog("[数据异常]CHECK2-字段解析错误-PRESSURE_RESULT",
                                   $"PRESSURE_RESULT字段解析失败，原始值=[{s_pressureResult}]，返回值:3",
                                   SN, WOCODE);
                                return 3;
                            }

                            if (!_pressureResult)
                            {
                                return 3;
                            }
                        }

                        // 7. 解析AOI外观检测
                        bool _takephoto2 = false;
                        string s_takephoto2 = dt.Rows[0]["TAKEPHOTO2"]?.ToString();
                        
                        if (string.IsNullOrWhiteSpace(s_takephoto2))
                        {
                            WriteErrorLog("[数据缺失]CHECK2-字段为空-TAKEPHOTO2",
                                "TAKEPHOTO2字段为空，可能是UpdateTakePhoto2执行失败，返回值:4",
                                SN, WOCODE);
                            return 4;
                        }

                        _takephoto2 = TryParseDbBool(dt.Rows[0]["TAKEPHOTO2"]);

                        if (!_takephoto2)
                        {
                            return 4;
                        }

                        // 8. 检查是否为双测模式（AOI-only模式下跳过电测，因此无需做双测综合判断）
                        if (!aoiOnlyMode && IsMultiTestMode(WOCODE, PARTNOID, SN))
                        {
                            bool acwResult, dcwResult, irResult;
                            int multiResult = GetMultiTestResult(WOCODE, PARTNOID, SN, out acwResult, out dcwResult, out irResult);
                            if (multiResult != 0)
                            {
                                WriteErrorLog("[多测模式]CHECK2-综合判断",
                                    $"ACW={acwResult}, DCW={dcwResult}, IR={irResult}, 综合={multiResult}",
                                    SN, WOCODE);
                                return multiResult;
                            }
                        }

                        return 0;
                    }
                }


            }
            catch (Exception ex)
            {
                // 【系统异常】未捕获的异常
                WriteErrorLog("[系统异常]CHECK2-未捕获异常",
                    $"未捕获异常，类型=[{ex.GetType().Name}]，消息=[{ex.Message}]，堆栈=[{ex.StackTrace}]，返回值:1",
                    SN, WOCODE);
            }

            return 1;
            }
        }
    }


    public partial class sqlite
    {
        //string connStr = @"Data Source=" + @"D:\sqlliteDb\document.db;Initial Catalog=sqlite;Integrated Security=True;Max Pool Size=10";        
        public static string connstr = BuildWorkOrderConnectionString(@"database\record.db", false, false);

        #region 读取数据按内部链接来
        /// <summary>
        /// 使用默认本地SQLite连接读取数据
        /// 典型场景：业务层只需执行查询，不关心具体数据库路径
        /// </summary>
        /// <param name="sql">要执行的查询SQL</param>
        /// <returns>查询结果DataTable；异常时返回null</returns>
        public static DataTable Read(string sql)
        {
            return Read(sql, connstr);
        }
        /// <summary>
        /// 使用默认本地SQLite连接读取单个字符串结果
        /// 适用于只需返回首行首列值的轻量查询
        /// </summary>
        /// <param name="sql">要执行的查询SQL</param>
        /// <returns>首行首列字符串；异常时返回null</returns>
        public static string ReadString(String sql)
        {
            return ReadString(sql, connstr);
        }
        /// <summary>
        /// 使用默认本地SQLite连接执行非查询SQL
        /// 典型用途：INSERT/UPDATE/DELETE 操作
        /// </summary>
        /// <param name="sql">要执行的SQL语句</param>
        /// <returns>受影响的行数；失败返回0</returns>
        public static int excute_sql(string sql)
        {
            return excute_sql(sql, connstr);
        }
        #endregion


        #region 读取数据按外部链接来
        /// <summary>
        /// 指定连接字符串读取数据。
        /// 三态语义：查到返回非空 DataTable；真没记录返回空 DataTable（不重试）；
        /// 查询失败（含 locked/busy 退避等待耗尽）返回 null，并由锁重试执行器写数据库异常日志。
        /// </summary>
        /// <param name="sql">查询SQL</param>
        /// <param name="connstring">SQLite连接字符串（须由本类统一构造）</param>
        /// <returns>查询结果DataTable；查询失败返回null</returns>
        public static DataTable Read(string sql, string connstring)
        {
            DataTable dt;
            ReadByState(sql, connstring, "Read", string.Empty, string.Empty, out dt);
            return dt;
        }
        /// <summary>
        /// 指定连接字符串读取首行首列的字符串结果。
        /// 真没记录返回 null 且不重试；锁冲突按统一退避重试。
        /// </summary>
        /// <param name="sql">查询SQL</param>
        /// <param name="connstring">SQLite连接字符串（须由本类统一构造）</param>
        /// <returns>首行首列字符串；真没记录或查询失败返回null</returns>
        public static string ReadString(String sql, string connstring)
        {
            string value;
            ReadStringByState(sql, connstring, "ReadString", string.Empty, string.Empty, out value);
            return value;
        }
        /// <summary>
        /// 指定连接字符串执行非查询SQL，并带统一锁等待（设计 2 秒、实际约 3 秒封顶）。
        /// 仅对 locked/busy 重试，非锁异常不重试；等待耗尽写带操作名/线程/SN/工单/耗时/累计次数的日志。
        /// </summary>
        /// <param name="sql">要执行的SQL语句</param>
        /// <param name="connstring">SQLite连接字符串（须由本类统一构造）</param>
        /// <returns>受影响的行数；超出重试或异常返回0</returns>
        public static int excute_sql(string sql, string connstring)
        {
            using (EnterConnectionGate(connstring))
            {
                var result = ExecuteWithLockRetry(connstring, "excute_sql", string.Empty, string.Empty,
                    (conn, busyMs) =>
                    {
                        using (var odc = new SQLiteCommand(sql, conn))
                        {
                            odc.CommandTimeout = Math.Max(1, (busyMs + 999) / 1000);
                            return odc.ExecuteNonQuery();
                        }
                    });
                return result.Success ? result.Value : 0;
            }
        }

        #endregion

        #region NG 风险等级判定（FAILURE_CODE / RISK_LEVEL 读写与复测锁定）

        /// <summary>
        /// 判定行快照。只读，供 <c>NgFailureClassifier</c> 消费。
        /// 与 CHECK 主查询同一行（同 SN 最新非 IR 行），保证"读到的就是判过的"。
        /// </summary>
        public sealed class NgJudgementRow
        {
            /// <summary>行主键。</summary>
            public long Id { get; set; }

            /// <summary>落库的不良项目代码；合格为 null。</summary>
            public string FailureCode { get; set; }

            /// <summary>不良项目中文名（AOI 时为点位串）。</summary>
            public string FailureName { get; set; }

            /// <summary>分流文本（NG1 至 NG4）；合格为 null。</summary>
            public string RiskLevel { get; set; }

            /// <summary>前检拍照是否合格（空值按既有口径视为 false，判定语义不变）。</summary>
            public bool TakePhoto1 { get; set; }

            /// <summary>前检拍照三态诊断：null=TAKEPHOTO1为空（拍照结果未知），false=明确拍照不良，true=明确合格。仅供日志区分。</summary>
            public bool? TakePhoto1State { get; set; }

            /// <summary>阻值实测值；无法解析时为 -1。</summary>
            public float Res { get; set; }

            /// <summary>耐压最大电压；无法解析时为 -1。</summary>
            public float TvMaxVoltage { get; set; }

            /// <summary>耐压仪器判定结果。</summary>
            public bool TvResult { get; set; }

            /// <summary>本轮采信的 ACW/DCW 结束码。历史行、通信异常及测前失败允许为空。</summary>
            public string TerminalStatus { get; set; }

            /// <summary>带模式前缀的显示文本，供旧工单兼容判定和 MES 追溯。</summary>
            public string TvInfo { get; set; }

            /// <summary>压力结论；null 表示本轮未测。</summary>
            public bool? PressureResult { get; set; }

            /// <summary>后检拍照是否合格。</summary>
            public bool TakePhoto2 { get; set; }
        }

        /// <summary>
        /// 读取同 SN 最新非 IR 行的全部判定依据。
        /// 与 Check1/Check2 主查询同一行，保证"读到的就是判过的"。
        /// 前置条件：FAILURE_CODE/RISK_LEVEL/FAILURE_NAME 列已由 EnsureSchemaColumns 建好（CheckDataBase 内完成）。
        /// </summary>
        /// <param name="WOCODE">工单号，用于定位工单库。</param>
        /// <param name="PARTNOID">料号，保留与既有接口一致。</param>
        /// <param name="SN">产品序列号。</param>
        /// <param name="row">读取到的判定行；失败时为 null。</param>
        /// <returns>读到行返回 true。</returns>
        public static bool TryLoadNgJudgementRow(string WOCODE, string PARTNOID, string SN, out NgJudgementRow row)
        {
            string failureReason;
            DbQueryState state;
            return TryLoadNgJudgementRowEx(WOCODE, PARTNOID, SN, out row, out state, out failureReason);
        }

        /// <summary>
        /// 判定行读取的三态版本：返回值 false 时由 <paramref name="state"/> 区分
        /// 「真没记录（NoRows）」与「查询失败（QueryFailed，locked/busy 等待耗尽）」，禁止上层混为一谈。
        /// </summary>
        public static bool TryLoadNgJudgementRowEx(string WOCODE, string PARTNOID, string SN,
            out NgJudgementRow row, out DbQueryState state, out string failureReason)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            row = null;
            state = DbQueryState.QueryFailed;
            failureReason = string.Empty;
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(_connstr))
                {
                    failureReason = "工单库连接串为空";
                    return false;
                }

                string sql = $"SELECT ID, FAILURE_CODE, FAILURE_NAME, RISK_LEVEL, TAKEPHOTO1, RES, TVMAXVOLTAGE, TVRESULT, TVInfo, TV_TERMINAL_CODE, PRESSURE_RESULT, TAKEPHOTO2 " +
                             $"FROM BusbarCompressionData WHERE ID=(SELECT max(ID) FROM BusbarCompressionData WHERE sn='{EscapeSqlLiteral(SN)}' AND {NonIrTvInfoCondition})";
                DataTable dt;
                state = ReadByState(sql, _connstr, "TryLoadNgJudgementRow", SN, WOCODE, out dt);
                if (state != DbQueryState.Found)
                {
                    failureReason = state == DbQueryState.QueryFailed
                        ? "非IR行查询失败（数据库锁退避等待耗尽，非记录不存在）"
                        : "当前SN无非IR行（真没记录，未重试）";
                    WriteErrorLog(state == DbQueryState.QueryFailed ? "[数据库异常]TryLoadNgJudgementRow-查询失败" : "[追踪]TryLoadNgJudgementRow",
                        failureReason, SN, WOCODE);
                    return false;
                }

                DataRow r = dt.Rows[0];
                long id;
                long.TryParse(Convert.ToString(r["ID"]), out id);

                string pressureRaw = r["PRESSURE_RESULT"] == DBNull.Value ? null : Convert.ToString(r["PRESSURE_RESULT"]);
                bool? pressure = null;
                if (!string.IsNullOrWhiteSpace(pressureRaw))
                {
                    bool parsed;
                    if (pressureRaw.Trim() == "1") pressure = true;
                    else if (pressureRaw.Trim() == "0") pressure = false;
                    else if (bool.TryParse(pressureRaw, out parsed)) pressure = parsed;
                }

                // 现场机器区域设置可能是中文，InvariantCulture 与 CurrentCulture 各试一次（与 TryGetLatestRes 口径一致）
                float res;
                if (!float.TryParse(Convert.ToString(r["RES"]), NumberStyles.Float, CultureInfo.InvariantCulture, out res) &&
                    !float.TryParse(Convert.ToString(r["RES"]), NumberStyles.Float, CultureInfo.CurrentCulture, out res))
                    res = -1f;

                float tvVoltage;
                if (!float.TryParse(Convert.ToString(r["TVMAXVOLTAGE"]), NumberStyles.Float, CultureInfo.InvariantCulture, out tvVoltage) &&
                    !float.TryParse(Convert.ToString(r["TVMAXVOLTAGE"]), NumberStyles.Float, CultureInfo.CurrentCulture, out tvVoltage))
                    tvVoltage = -1f;

                row = new NgJudgementRow
                {
                    Id = id,
                    FailureCode = r["FAILURE_CODE"] == DBNull.Value ? null : Convert.ToString(r["FAILURE_CODE"]),
                    FailureName = r["FAILURE_NAME"] == DBNull.Value ? null : Convert.ToString(r["FAILURE_NAME"]),
                    RiskLevel = r["RISK_LEVEL"] == DBNull.Value ? null : Convert.ToString(r["RISK_LEVEL"]),
                    TakePhoto1 = TryParseDbBool(r["TAKEPHOTO1"]),
                    TakePhoto1State = ParseNullableBool(r["TAKEPHOTO1"]),
                    Res = res,
                    TvMaxVoltage = tvVoltage,
                    TvResult = TryParseDbBool(r["TVRESULT"]),
                    TerminalStatus = r["TV_TERMINAL_CODE"] as string,
                    TvInfo = r["TVInfo"] == DBNull.Value ? string.Empty : Convert.ToString(r["TVInfo"]),
                    PressureResult = pressure,
                    TakePhoto2 = TryParseDbBool(r["TAKEPHOTO2"])
                };
                state = DbQueryState.Found;
                return true;
            }
            catch (Exception ex)
            {
                state = DbQueryState.QueryFailed;
                failureReason = $"TryLoadNgJudgementRow异常: {ex.Message}";
                WriteErrorLog("[数据库异常]TryLoadNgJudgementRow失败", $"异常: {ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }


        /// <summary>
        /// 写入不良判定三列。failureCode 为空表示合格，三列写 NULL。
        /// 目标行 = 同 SN 最新非 IR 行（与 Check1/Check2/UpdateTakePhoto2 的定位口径完全一致）。
        /// 在同一事务内定位最新非 IR 行。仅确认无行时补建，写锁及更新失败保留原记录。
        /// INSERT 兜底不写 TVMAXVOLTAGE：保持 NULL 即"本轮未形成有效耐压结果"，行为可预期（客户决策 2）。
        /// </summary>
        /// <param name="WOCODE">工单号。</param>
        /// <param name="PARTNOID">料号。</param>
        /// <param name="SN">产品序列号。</param>
        /// <param name="failureCode">不良项目代码；合格传 null。</param>
        /// <param name="riskLevel">分流文本（NG1 至 NG4）；合格传 null。</param>
        /// <param name="failureName">不良项目中文名或 AOI 点位串；合格传 null。</param>
        /// <returns>写入成功返回 true。</returns>
        public static bool UpdateFailureClassification(string WOCODE, string PARTNOID, string SN,
            string failureCode, string riskLevel, string failureName)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            var elapsed = Stopwatch.StartNew();
            try
            {
                string _connstr = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(_connstr))
                {
                    WriteErrorLog("[数据库异常]判定保存失败", $"工单库无法打开，项目={failureCode}，分流={riskLevel}", SN, WOCODE);
                    return false;
                }

                using (var db = new SQLiteConnection(_connstr))
                {
                    ApplyBusyTimeout(db);
                    using (var tx = db.BeginTransaction())
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        cmd.Transaction = tx;
                        cmd.Parameters.AddWithValue("@sn", SN);
                        cmd.Parameters.AddWithValue("@code", (object)failureCode ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@risk", (object)riskLevel ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@name", (object)failureName ?? DBNull.Value);
                        cmd.CommandText = $"SELECT MAX(ID) FROM BusbarCompressionData WHERE SN=@sn AND {NonIrTvInfoCondition}";
                        object id = cmd.ExecuteScalar();
                        if (id == null || id == DBNull.Value)
                        {
                            cmd.CommandText = @"INSERT INTO BusbarCompressionData(PARTNOID,WOCODE,SN,EQUIPMENTID,STATIONCODE,DATETIME,FAILURE_CODE,RISK_LEVEL,FAILURE_NAME)
                                VALUES(@part,@wo,@sn,'','',@stamp,@code,@risk,@name)";
                            cmd.Parameters.AddWithValue("@part", PARTNOID);
                            cmd.Parameters.AddWithValue("@wo", WOCODE);
                            cmd.Parameters.AddWithValue("@stamp", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            // 重复 CHECK 可重放相同结论。另一轮只有独立建账后才能记录新的主因。
                            cmd.CommandText = @"UPDATE BusbarCompressionData SET FAILURE_CODE=@code,RISK_LEVEL=@risk,FAILURE_NAME=@name
                                WHERE ID=@id AND (RISK_LEVEL IS NOT 'NG2' OR (@risk='NG2' AND FAILURE_CODE IS @code))";
                            cmd.Parameters.AddWithValue("@id", id);
                        }
                        if (cmd.ExecuteNonQuery() != 1)
                        {
                            WriteErrorLog("[数据库异常]判定写入被拒绝", $"ID={id}, 保留原隔离证据，待写项目={failureCode}", SN, WOCODE);
                            return false;
                        }
                        tx.Commit();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("UpdateFailureClassification", SN, WOCODE, ex);
                WriteErrorLog("[数据库异常]判定保存失败",
                    $"流程=CHECK归档, 项目={failureCode}, 分流={riskLevel}, 耗时={elapsed.ElapsedMilliseconds}ms, 异常={ex.GetType().Name}, 原因={ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 只读查询电测入口已用次数，供 CHECK1 绕站时识别「次数已满」。
        /// 与 <see cref="CheckAndCountEntry"/> 使用同一张 RetestEntryCounter 表、同一列和同一过滤口径，
        /// 只做 SELECT，绝不新建表或累加计数。工单库不可用或查询异常时返回 false，由调用方保持原判定。
        /// </summary>
        /// <param name="WOCODE">扫码工单，隔离范围限该工单库。</param>
        /// <param name="PARTNOID">工单对应的产品料号。</param>
        /// <param name="SN">本轮产品序列号。</param>
        /// <param name="processScope">持久化统计类别；电测入口为 ELECTRICAL。</param>
        /// <param name="entryCount">已放行次数；查询不可用时为 0。</param>
        /// <returns>成功读到次数时返回 true。</returns>
        public static bool TryGetRetestEntryCount(string WOCODE, string PARTNOID, string SN, string processScope, out int entryCount)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            entryCount = 0;
            if (string.IsNullOrWhiteSpace(WOCODE) || string.IsNullOrWhiteSpace(SN)
                || !File.Exists(Path.Combine(Environment.CurrentDirectory, "数据库", WOCODE + ".db")))
            {
                return false;
            }
            string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
            if (string.IsNullOrEmpty(cs)) return false;
            try
            {
                using (var db = new SQLiteConnection(cs))
                {
                    ApplyBusyTimeout(db);
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='RetestEntryCounter'";
                        if (cmd.ExecuteScalar() == null) return false;
                        cmd.CommandText = "SELECT ENTRY_COUNT FROM RetestEntryCounter WHERE SN=@sn AND PROCESS_SCOPE=@scope";
                        cmd.Parameters.AddWithValue("@sn", SN);
                        cmd.Parameters.AddWithValue("@scope", processScope);
                        object value = cmd.ExecuteScalar();
                        if (value == null || value == DBNull.Value) return true;
                        entryCount = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                entryCount = 0;
                NoteDirectLockFailure("TryGetRetestEntryCount", SN, WOCODE, ex);
                WriteErrorLog("[数据库异常]只读入口次数查询失败", $"类别={processScope}, 异常={ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 登记「已测待落库」持久状态：仪器真测返回电测结果、准备落库时调用，仅真测路径触发。
        /// 仅放行进入口、仪器忙、参数下发/回读失败不调用；登记后即使程序重启，CHECK1 仍可查到。
        /// </summary>
        /// <param name="WOCODE">工单号，用于定位工单库。</param>
        /// <param name="PARTNOID">料号，保持接口一致。</param>
        /// <param name="SN">本轮产品序列号。</param>
        /// <param name="testMode">电测模式（ACW / DCW / IR）。</param>
        /// <param name="attemptRowId">本轮扫码行 ID；无占位行时为 -1。</param>
        /// <param name="stationLabel">工位标签，仅用于追溯日志。</param>
        /// <returns>登记成功返回 true。</returns>
        public static bool RegisterTvResultPendingCommit(string WOCODE, string PARTNOID, string SN,
            string testMode, long attemptRowId, string stationLabel)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (string.IsNullOrWhiteSpace(WOCODE) || string.IsNullOrWhiteSpace(SN)) return false;
            try
            {
                string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(cs)) return false;
                using (var db = new SQLiteConnection(cs))
                {
                    ApplyBusyTimeout(db);
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS TvResultPendingCommit(
                            SN TEXT NOT NULL, WOCODE TEXT NOT NULL, TEST_MODE TEXT NOT NULL,
                            ATTEMPT_ROW_ID INTEGER NOT NULL, REGISTERED_AT TEXT NOT NULL, STATION_LABEL TEXT,
                            PRIMARY KEY(SN, WOCODE, TEST_MODE, ATTEMPT_ROW_ID))";
                        cmd.ExecuteNonQuery();
                        // 双测两个模式共用同一轮起点：若本轮已有待落库记录，沿用其最小的本轮扫码行 ID，
                        // 避免第二项登记时把 attemptRowId 写成第二项新行导致 CHECK1 匹配失配。
                        cmd.CommandText = "SELECT MIN(ATTEMPT_ROW_ID) FROM TvResultPendingCommit WHERE SN=@sn AND WOCODE=@wo AND ATTEMPT_ROW_ID>=0";
                        cmd.Parameters.AddWithValue("@sn", SN);
                        cmd.Parameters.AddWithValue("@wo", WOCODE);
                        object existingAttempt = cmd.ExecuteScalar();
                        long roundAttemptId = attemptRowId;
                        if (existingAttempt != null && existingAttempt != DBNull.Value)
                        {
                            long existingId;
                            if (long.TryParse(Convert.ToString(existingAttempt), out existingId)
                                && existingId > 0 && (roundAttemptId <= 0 || existingId <= roundAttemptId))
                            {
                                roundAttemptId = existingId;
                            }
                        }
                        cmd.CommandText = @"INSERT OR REPLACE INTO TvResultPendingCommit
                            (SN, WOCODE, TEST_MODE, ATTEMPT_ROW_ID, REGISTERED_AT, STATION_LABEL)
                            VALUES(@sn,@wo,@mode,@attempt,@stamp,@station)";
                        cmd.Parameters.AddWithValue("@sn", SN);
                        cmd.Parameters.AddWithValue("@wo", WOCODE);
                        cmd.Parameters.AddWithValue("@mode", testMode ?? string.Empty);
                        cmd.Parameters.AddWithValue("@attempt", roundAttemptId);
                        cmd.Parameters.AddWithValue("@stamp", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                        cmd.Parameters.AddWithValue("@station", (object)stationLabel ?? DBNull.Value);
                        return cmd.ExecuteNonQuery() == 1;
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("RegisterTvResultPendingCommit", SN, WOCODE, ex);
                WriteErrorLog("[告警]RegisterTvResultPendingCommit失败", $"mode={testMode}, attemptRowId={attemptRowId}, 异常={ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 清除「已测待落库」状态：结果成功落到本轮行后调用，或 CHECK1 处理完落库异常后调用。
        /// 不传模式和行 ID 时清除该 SN 的全部待落库状态，避免下一轮误触发。
        /// </summary>
        /// <returns>SQL 执行无异常返回 true；清除失败返回 false，由调用方记告警日志。</returns>
        public static bool ClearTvResultPendingCommit(string WOCODE, string PARTNOID, string SN,
            string testMode = null, long? attemptRowId = null)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (string.IsNullOrWhiteSpace(SN)) return false;
            try
            {
                string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(cs)) return false;
                using (var db = new SQLiteConnection(cs))
                {
                    ApplyBusyTimeout(db);
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS TvResultPendingCommit(
                            SN TEXT NOT NULL, WOCODE TEXT NOT NULL, TEST_MODE TEXT NOT NULL,
                            ATTEMPT_ROW_ID INTEGER NOT NULL, REGISTERED_AT TEXT NOT NULL, STATION_LABEL TEXT,
                            PRIMARY KEY(SN, WOCODE, TEST_MODE, ATTEMPT_ROW_ID))";
                        cmd.ExecuteNonQuery();
                        string sql = "DELETE FROM TvResultPendingCommit WHERE SN=@sn";
                        cmd.Parameters.AddWithValue("@sn", SN);
                        if (!string.IsNullOrWhiteSpace(WOCODE))
                        {
                            sql += " AND WOCODE=@wo";
                            cmd.Parameters.AddWithValue("@wo", WOCODE);
                        }
                        if (!string.IsNullOrWhiteSpace(testMode))
                        {
                            sql += " AND TEST_MODE=@mode";
                            cmd.Parameters.AddWithValue("@mode", testMode);
                        }
                        if (attemptRowId.HasValue)
                        {
                            sql += " AND ATTEMPT_ROW_ID=@attempt";
                            cmd.Parameters.AddWithValue("@attempt", attemptRowId.Value);
                        }
                        cmd.CommandText = sql;
                        cmd.ExecuteNonQuery();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("ClearTvResultPendingCommit", SN, WOCODE, ex);
                WriteErrorLog("[告警]ClearTvResultPendingCommit失败",
                    $"mode={testMode}, attemptRowId={attemptRowId}, 异常={ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 查询本轮是否存在「已测待落库」状态。要求登记时的本轮扫码行 ID 与当前一致，避免上一轮残留误触发；
        /// 无占位行时（attemptRowId &lt;= 0）只匹配同样无占位行的登记。
        /// 状态表不存在或查询异常时返回 false，不影响未测分支原有判定。
        /// </summary>
        public static bool HasTvResultPendingCommit(string WOCODE, string PARTNOID, string SN,
            long attemptRowId, out TvResultPendingCommitRow row)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            row = null;
            if (string.IsNullOrWhiteSpace(SN)) return false;
            try
            {
                string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(cs)) return false;
                using (var db = new SQLiteConnection(cs))
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='TvResultPendingCommit'";
                    if (cmd.ExecuteScalar() == null) return false;
                    cmd.CommandText = @"SELECT SN, WOCODE, TEST_MODE, ATTEMPT_ROW_ID, REGISTERED_AT, STATION_LABEL
                        FROM TvResultPendingCommit WHERE SN=@sn
                          AND ((@attempt<=0 AND ATTEMPT_ROW_ID<=0) OR ATTEMPT_ROW_ID=@attempt)
                        ORDER BY REGISTERED_AT DESC LIMIT 1";
                    cmd.Parameters.AddWithValue("@sn", SN);
                    cmd.Parameters.AddWithValue("@attempt", attemptRowId);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return false;
                        long parsedId;
                        long.TryParse(Convert.ToString(reader["ATTEMPT_ROW_ID"]), out parsedId);
                        row = new TvResultPendingCommitRow
                        {
                            Sn = reader["SN"] == DBNull.Value ? null : Convert.ToString(reader["SN"]),
                            WoCode = reader["WOCODE"] == DBNull.Value ? null : Convert.ToString(reader["WOCODE"]),
                            TestMode = reader["TEST_MODE"] == DBNull.Value ? null : Convert.ToString(reader["TEST_MODE"]),
                            AttemptRowId = parsedId,
                            RegisteredAt = reader["REGISTERED_AT"] == DBNull.Value ? null : Convert.ToString(reader["REGISTERED_AT"]),
                            StationLabel = reader["STATION_LABEL"] == DBNull.Value ? null : Convert.ToString(reader["STATION_LABEL"])
                        };
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("HasTvResultPendingCommit", SN, WOCODE, ex);
                WriteErrorLog("[告警]HasTvResultPendingCommit失败", $"attemptRowId={attemptRowId}, 异常={ex.Message}", SN, WOCODE);
                return false;
            }
            }
        }

        /// <summary>
        /// 读取本轮全部「已测待落库」状态行（含双测各模式），供 CHECK1 逐模式核对缺失项。
        /// 按本轮扫码行 ID 上界过滤：登记行 ID 不大于当前最新非 IR 行 ID 才算本轮；
        /// 新扫码建行时会清除上一轮待落库状态，避免跨轮误触发。
        /// </summary>
        public static List<TvResultPendingCommitRow> GetTvResultPendingCommitRows(string WOCODE, string PARTNOID,
            string SN, long latestRowId)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            var rows = new List<TvResultPendingCommitRow>();
            if (string.IsNullOrWhiteSpace(SN)) return rows;
            try
            {
                string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(cs)) return rows;
                using (var db = new SQLiteConnection(cs))
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandTimeout = 2;
                    ApplyBusyTimeout(db);
                    cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='TvResultPendingCommit'";
                    if (cmd.ExecuteScalar() == null) return rows;
                    cmd.CommandText = @"SELECT SN, WOCODE, TEST_MODE, ATTEMPT_ROW_ID, REGISTERED_AT, STATION_LABEL
                        FROM TvResultPendingCommit WHERE SN=@sn
                          AND ((@latest<=0 AND ATTEMPT_ROW_ID<=0) OR ATTEMPT_ROW_ID<=@latest)
                        ORDER BY ATTEMPT_ROW_ID, TEST_MODE";
                    cmd.Parameters.AddWithValue("@sn", SN);
                    cmd.Parameters.AddWithValue("@latest", latestRowId);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            long parsedId;
                            long.TryParse(Convert.ToString(reader["ATTEMPT_ROW_ID"]), out parsedId);
                            rows.Add(new TvResultPendingCommitRow
                            {
                                Sn = reader["SN"] == DBNull.Value ? null : Convert.ToString(reader["SN"]),
                                WoCode = reader["WOCODE"] == DBNull.Value ? null : Convert.ToString(reader["WOCODE"]),
                                TestMode = reader["TEST_MODE"] == DBNull.Value ? null : Convert.ToString(reader["TEST_MODE"]),
                                AttemptRowId = parsedId,
                                RegisteredAt = reader["REGISTERED_AT"] == DBNull.Value ? null : Convert.ToString(reader["REGISTERED_AT"]),
                                StationLabel = reader["STATION_LABEL"] == DBNull.Value ? null : Convert.ToString(reader["STATION_LABEL"])
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("GetTvResultPendingCommitRows", SN, WOCODE, ex);
                WriteErrorLog("[告警]GetTvResultPendingCommitRows失败", $"latestRowId={latestRowId}, 异常: {ex.Message}", SN, WOCODE);
            }
            return rows;
            }
        }

        /// <summary>
        /// 电测结果落库异常补独立记录行：确认某模式真测丢失后，补一行该模式的过程记录，
        /// 带齐身份字段与 [TV_RESULT_LOST] 标记，电测字段全 NULL，判定三列直接写 NG2/TV_RESULT_LOST。
        /// 幂等：同 SN、同标记、同 FAILURE_CODE 的本轮记录已存在时不重复插入，返回原行 ID。
        /// </summary>
        /// <param name="WOCODE">工单号。</param>
        /// <param name="PARTNOID">料号。</param>
        /// <param name="SN">产品序列号。</param>
        /// <param name="testMode">丢失的电测模式（ACW / DCW），仅用于追溯日志。</param>
        /// <param name="marker">TVInfo 归档标记。</param>
        /// <param name="stationCode">工位代码；空则读取本轮扫码行。</param>
        /// <param name="equipmentId">设备编号；空则读取本轮扫码行。</param>
        /// <param name="roundStartRowId">本轮扫码行 ID，用于幂等范围。</param>
        /// <returns>补写或已存在的行 ID；失败返回 0。</returns>
        public static long InsertLostElectricalResultRow(string WOCODE, string PARTNOID, string SN,
            string testMode, string marker, string stationCode, string equipmentId, long roundStartRowId,
            int expectedLostRowCount = 1)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            if (string.IsNullOrWhiteSpace(WOCODE) || string.IsNullOrWhiteSpace(SN)) return 0;
            try
            {
                string cs = PrepareWorkOrderDatabase(WOCODE, PARTNOID, SN, false);
                if (string.IsNullOrEmpty(cs)) return 0;
                string escapedSn = EscapeSqlLiteral(SN);
                using (var db = new SQLiteConnection(cs))
                {
                    ApplyBusyTimeout(db);
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandTimeout = 2;
                        // 幂等：本轮已有足量 [TV_RESULT_LOST] 补写行则直接复用，避免重复 CHECK1 重复补行
                        cmd.CommandText = @"SELECT COUNT(*) FROM BusbarCompressionData
                            WHERE SN=@sn AND TVInfo=@marker AND FAILURE_CODE=@code AND ID>=@roundStart";
                        cmd.Parameters.AddWithValue("@sn", SN);
                        cmd.Parameters.AddWithValue("@marker", marker);
                        cmd.Parameters.AddWithValue("@code", "TV_RESULT_LOST");
                        cmd.Parameters.AddWithValue("@roundStart", roundStartRowId > 0 ? roundStartRowId : 0);
                        long existingCount = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
                        if (existingCount >= Math.Max(1, expectedLostRowCount))
                        {
                            cmd.CommandText = @"SELECT MAX(ID) FROM BusbarCompressionData
                                WHERE SN=@sn AND TVInfo=@marker AND FAILURE_CODE=@code AND ID>=@roundStart";
                            object existing = cmd.ExecuteScalar();
                            long existingId;
                            if (existing != null && existing != DBNull.Value
                                && long.TryParse(Convert.ToString(existing), out existingId) && existingId > 0)
                                return existingId;
                        }

                        string rowStation = stationCode;
                        string rowEquipment = equipmentId;
                        cmd.CommandText = $"SELECT STATIONCODE, EQUIPMENTID, TAKEPHOTO1, RES, PRESSURE_MAX, PRESSURE_AVERAGE, PRESSURE_MIN, PRESSURE_RESULT "
                            + $"FROM BusbarCompressionData WHERE ID=(SELECT MAX(ID) FROM BusbarCompressionData WHERE sn='{escapedSn}' AND {NonIrTvInfoCondition})";
                        bool takePhoto1 = false;
                        float? res = null;
                        float? pMax = null, pAvg = null, pMin = null;
                        bool? pResult = null;
                        using (var reader = cmd.ExecuteReader())
                        {
                            if (reader.Read())
                            {
                                if (string.IsNullOrWhiteSpace(rowStation) && reader["STATIONCODE"] != DBNull.Value)
                                    rowStation = Convert.ToString(reader["STATIONCODE"]);
                                if (string.IsNullOrWhiteSpace(rowEquipment) && reader["EQUIPMENTID"] != DBNull.Value)
                                    rowEquipment = Convert.ToString(reader["EQUIPMENTID"]);
                                takePhoto1 = TryParseDbBool(reader["TAKEPHOTO1"]);
                                res = ParseNullableFloat(reader["RES"]);
                                pMax = ParseNullableFloat(reader["PRESSURE_MAX"]);
                                pAvg = ParseNullableFloat(reader["PRESSURE_AVERAGE"]);
                                pMin = ParseNullableFloat(reader["PRESSURE_MIN"]);
                                pResult = ParseNullableBool(reader["PRESSURE_RESULT"]);
                            }
                        }

                        cmd.Parameters.Clear();
                        cmd.CommandText = @"INSERT INTO BusbarCompressionData
                            (PARTNOID,WOCODE,SN,EQUIPMENTID,STATIONCODE,DATETIME,TAKEPHOTO1,RES,
                             TVMAXVOLTAGE,DCW_STABLE_MAX_VOLTAGE,TVMAXCURRENT,TVMeterID,TVInfo,TVRESULT,TV_TERMINAL_CODE,
                             PRESSURE_MAX,PRESSURE_AVERAGE,PRESSURE_MIN,PRESSURE_RESULT,FAILURE_CODE,RISK_LEVEL,FAILURE_NAME)
                            VALUES(@part,@wo,@sn,@equip,@station,@stamp,@photo,@res,
                             NULL,NULL,NULL,NULL,@marker,NULL,NULL,
                             @pmax,@pavg,@pmin,@presult,@code,@risk,@name)";
                        cmd.Parameters.AddWithValue("@part", PARTNOID ?? string.Empty);
                        cmd.Parameters.AddWithValue("@wo", WOCODE);
                        cmd.Parameters.AddWithValue("@sn", SN);
                        cmd.Parameters.AddWithValue("@equip", rowEquipment ?? string.Empty);
                        cmd.Parameters.AddWithValue("@station", rowStation ?? string.Empty);
                        cmd.Parameters.AddWithValue("@stamp", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                        cmd.Parameters.AddWithValue("@photo", takePhoto1 ? 1 : 0);
                        cmd.Parameters.AddWithValue("@res", (object)res ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@marker", marker);
                        cmd.Parameters.AddWithValue("@pmax", (object)pMax ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@pavg", (object)pAvg ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@pmin", (object)pMin ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@presult", pResult.HasValue ? (object)(pResult.Value ? 1 : 0) : DBNull.Value);
                        cmd.Parameters.AddWithValue("@code", "TV_RESULT_LOST");
                        cmd.Parameters.AddWithValue("@risk", "NG2");
                        cmd.Parameters.AddWithValue("@name", "电测结果落库异常");
                        if (cmd.ExecuteNonQuery() != 1) return 0;
                        long newId = Convert.ToInt64(cmd.Connection.LastInsertRowId, CultureInfo.InvariantCulture);
                        WriteErrorLog("[告警]InsertLostElectricalResultRow-补写落库异常独立行",
                            $"mode={testMode}, newRowId={newId}, roundStartRowId={roundStartRowId}, TVInfo={marker}", SN, WOCODE);
                        return newId;
                    }
                }
            }
            catch (Exception ex)
            {
                NoteDirectLockFailure("InsertLostElectricalResultRow", SN, WOCODE, ex);
                WriteErrorLog("[告警]InsertLostElectricalResultRow失败", $"mode={testMode}, 异常: {ex.Message}", SN, WOCODE);
                return 0;
            }
            }
        }

        /// <summary>供追溯与离线验证查询隔离状态。生产入口通过 CheckAndCountEntry 区分异常和未命中。</summary>
        /// <param name="WOCODE">本地工单号。</param>
        /// <param name="PARTNOID">工单料号。</param>
        /// <param name="SN">待核验的产品序列号。</param>
        /// <returns>查询成功且存在历史高风险行时为 true。</returns>
        /// <exception cref="InvalidOperationException">工单库不可用，调用方应保留核验失败状态。</exception>
        public static bool HasRiskLevelNg2(string WOCODE, string PARTNOID, string SN)
        {
            using (EnterWorkOrderGate(WOCODE))
            {
            string cs = CheckDataBase(WOCODE, PARTNOID, SN);
            if (string.IsNullOrEmpty(cs)) throw new InvalidOperationException("工单库不可用");
            using (var db = new SQLiteConnection(cs))
            using (var cmd = new SQLiteCommand(RiskLookupSql, db))
            {
                cmd.CommandTimeout = 2;
                ApplyBusyTimeout(db);
                cmd.Parameters.AddWithValue("@sn", SN);
                try
                {
                    return cmd.ExecuteScalar() != null;
                }
                catch (Exception ex)
                {
                    // 与其他直连路径统一：锁失败计数并记日志后原样抛出，判定出口不变（调用方 catch 保持核验失败）。
                    NoteDirectLockFailure("HasRiskLevelNg2", SN, WOCODE, ex);
                    throw;
                }
            }
            }
        }

        #endregion
    }
}
