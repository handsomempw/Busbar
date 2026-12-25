using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using AT9620;
using BusbarCompressionSystem.Utils;
using SQLITEDATABASE;

// 本离线冒烟独立编译 AT9620.cs，而不加载 GalaSoft.MvvmLight.dll，故以最小桩替代 ObservableObject。
namespace GalaSoft.MvvmLight
{
    public class ObservableObject { }
}

/// <summary>
/// 必修修复离线回归：
/// 1) 标准线 reader 读回 3 个新列有值、双Y reader 恢复原 SELECT/映射不抛异常；
/// 2) 已加压后测满超时 → TV_ACW_TIMEOUT/TV_DCW_TIMEOUT（NG2）；
/// 3) 已加压后长时间无响应/断线 → COMM_FAIL（NG2）；
/// 4) Start() 入口连接失败/仪器实例为空（未加压）→ TV_NO_PRESSURE_CONNECT_FAIL（NG3）；
/// 5) 参数回读失败 → 原 PARAM_READBACK_FAIL（NG3）不变。
///
/// 运行方式见 tests/Run-StartFailureAndColumnSmoke.ps1；返回 0 表示全部通过，1 表示失败。
/// </summary>
internal static class StartFailureAndColumnSmoke
{
    private static int _passed;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        _passed++;
    }

    private static bool Near(float? value, float expected)
    {
        return value.HasValue && Math.Abs(value.Value - expected) < 0.0001f;
    }

    private static void SetResultFlag(Result result, string propertyName, bool value)
    {
        PropertyInfo prop = typeof(Result).GetProperty(propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Require(prop != null, "Result 缺少属性：" + propertyName);
        prop.SetValue(result, value, null);
    }

    private static string ResolveCode(string tvInfo)
    {
        var input = new NgJudgementInput
        {
            TakePhoto1 = true,
            TvInfo = tvInfo,
            TvMaxVoltage = 0,
            TvResult = false
        };
        TvStatusTranslator.ApplyTerminalEvidence(ref input, null);
        var judgement = NgFailureClassifier.Classify(input);
        return judgement.FailureCode + "|" + judgement.ProtocolString + "|" + judgement.MesErrorDesc;
    }

    /// <summary>必修一：两个 reader 的新列读回与双Y结算链回归。</summary>
    private static void TestReaders(string root)
    {
        Environment.CurrentDirectory = root;
        Directory.CreateDirectory(Path.Combine(root, "数据库"));
        File.Copy(Path.Combine(root, "default.db"), Path.Combine(root, "数据库", "default.db"), true);

        string conn = sqlite.CheckDataBase("WO", "P", "SN1");
        Require(!string.IsNullOrEmpty(conn), "R1 工单库初始化失败");

        bool updated = sqlite.UpdateTV("WO", "P", "SN1", 0, 3000, true, 0.42f,
            "[DCW]测试合格", "TV1", 4.23f, "PASS",
            dcStableMaxCurrent: 174.32f, currentHighLimit: 0.4f, currentLowLimit: 0.001f);
        Require(updated, "R1 UpdateTV 写入 DCW 行失败");

        bool inserted = sqlite.InsertTV_SecondTest("WO", "P", "SN1", "ST", "EQ", 0, 3000, true, 0.53f,
            "[ACW]测试合格", "TV1", null, "PASS",
            dcStableMaxCurrent: null, currentHighLimit: 0.53f, currentLowLimit: 0.2f);
        Require(inserted, "R1 InsertTV_SecondTest 写入 ACW 行失败");

        List<sqlite.ElectricalTestProcessRow> stdRows = sqlite.GetStandardElectricalTestProcessRows("WO", "P", "SN1");
        Require(stdRows.Count == 2, "R1 标准线 reader 行数应为 2，实际=" + stdRows.Count);

        sqlite.ElectricalTestProcessRow dcw = stdRows.FirstOrDefault(r => r.TestMode == "DCW");
        Require(dcw != null, "R1 标准线 reader 缺 DCW 行");
        Require(Near(dcw.DCStableMaxVoltage, 4.23f), "R1 DCW 旧电压列应仍为 4.23");
        Require(Near(dcw.DCStableMaxCurrent, 174.32f), "R1 标准线 reader 未读回 DCW_STABLE_MAX_CURRENT");
        Require(Near(dcw.CurrentHighLimit, 0.4f), "R1 标准线 reader 未读回 TV_CURRENT_HIGH_LIMIT");
        Require(Near(dcw.CurrentLowLimit, 0.001f), "R1 标准线 reader 未读回 TV_CURRENT_LOW_LIMIT");

        sqlite.ElectricalTestProcessRow acw = stdRows.FirstOrDefault(r => r.TestMode == "ACW");
        Require(acw != null, "R1 标准线 reader 缺 ACW 行");
        Require(!acw.DCStableMaxCurrent.HasValue, "R1 ACW 行保压电流应为 NULL");
        Require(Near(acw.CurrentHighLimit, 0.53f), "R1 ACW 行电流上限错误");
        Require(Near(acw.CurrentLowLimit, 0.2f), "R1 ACW 行电流下限错误");

        // 双Y reader：按 recordIds 读取，必须不抛 ArgumentException 且返回非空行与正确压力/结果。
        List<long> ids = stdRows.Select(r => r.Id).ToList();
        List<sqlite.ElectricalTestProcessRow> dualRows = sqlite.GetElectricalTestProcessRowsByIds("WO", "P", "SN1", ids);
        Require(dualRows.Count == 2, "R1 双Y reader 应返回 2 行（原 SELECT/映射恢复），实际=" + dualRows.Count);
        Require(dualRows.All(r => r.DCStableMaxCurrent == null && r.CurrentHighLimit == null && r.CurrentLowLimit == null),
            "R1 双Y reader 新列应保持 NULL（双Y本批不改）");
        Require(dualRows.Any(r => r.TestMode == "DCW" && r.TVResult && Near(r.TVMaxVoltage, 3000f)),
            "R1 双Y reader 结算字段 TVRESULT/TVMAXVOLTAGE 异常");
        Require(dualRows.Any(r => r.TestMode == "ACW" && r.TVInfo == "[ACW]测试合格"),
            "R1 双Y reader 电测行 TVInfo 异常");
    }

    private sealed class FakeMeterServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly bool _disconnectAfterFirstFetch;
        private readonly Thread _thread;
        private volatile bool _stopped;

        public int Port { get; private set; }

        public FakeMeterServer(bool disconnectAfterFirstFetch)
        {
            _disconnectAfterFirstFetch = disconnectAfterFirstFetch;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _thread = new Thread(Serve) { IsBackground = true };
            _thread.Start();
        }

        private void Serve()
        {
            try
            {
                using (TcpClient client = _listener.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    bool fetchSeen = false;
                    while (!_stopped)
                    {
                        byte[] buf = new byte[256];
                        int count = stream.Read(buf, 0, buf.Length);
                        if (count <= 0) break;
                        string cmd = Encoding.ASCII.GetString(buf, 0, count).Trim();
                        if (Environment.GetEnvironmentVariable("BCS_SMOKE_TRACE") == "1")
                            Console.Error.WriteLine("[server] " + cmd.Replace("\r", "").Replace("\n", "\\n"));
                        string reply = null;
                        if (cmd.StartsWith("FUNC:SOUR:STEP?", StringComparison.Ordinal))
                        {
                            reply = "1-1TOTAL\n";
                        }
                        else if (cmd.StartsWith("rp?", StringComparison.Ordinal))
                        {
                            reply = "ACW,3000,1,1,1,0.5,0.2,0\n";
                        }
                        else if (cmd.StartsWith("Fetch?", StringComparison.Ordinal))
                        {
                            if (!fetchSeen)
                            {
                                fetchSeen = true;
                                reply = "01,ACW,Ramp Up,3.00,0.42,0.0\n";
                            }
                            else if (_disconnectAfterFirstFetch)
                            {
                                break; // 模拟首帧后断线/死机
                            }
                            else
                            {
                                reply = "01,ACW,Dwell,3.00,0.42,0.5\n";
                            }
                        }
                        // FUNCtion:STARt / FUNCtion:STOP 无应答
                        if (reply != null)
                        {
                            byte[] data = Encoding.ASCII.GetBytes(reply);
                            stream.Write(data, 0, data.Length);
                            stream.Flush();
                        }
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _stopped = true;
            try { _listener.Stop(); } catch { }
        }
    }

    private static AT9620.AT9620 CreateMeter(int port)
    {
        var meter = new AT9620.AT9620
        {
            IP = "127.0.0.1",
            Port = port,
            delaytime = 50,
            intervaltime = 10,
            FetchReceiveTimeoutMs = 50,
            FetchMaxAttempts = 3,
            FetchRetryDelayMs = 20,
            PostSendDelayMs = 10,
            SetupQueryMaxAttempts = 3,
            OtherCommandReceiveTimeoutMs = 500,
            ParameterApplyDelayMs = 10,
            TVParameter = new AT9620.TVParameter
            {
                TestMode = AT9620.TestMode.ACW,
                Voltage = 3000,
                TestTime = 1,
                RiseTime = 1,
                FallTime = 1,
                High = 0.5f,
                Low = 0.2f,
                Freq = 50
            }
        };
        // 生产主程序对 DataReceived 有订阅；离线冒烟必须同样订阅，否则 AT9620 监控循环在
        // DataReceived.Invoke 处抛空引用并被 catch 吞掉，跳过超时判断（既有驱动行为，非本批范围）。
        meter.DataReceived += (sender, e) => { };
        return meter;
    }

    /// <summary>必修二：持续响应测满超时 → 新超时码；首帧后断线 → COMM_FAIL（均 NG2）。</summary>
    private static void TestTimeoutVsDisconnect()
    {
        using (var server = new FakeMeterServer(false))
        {
            var result = CreateMeter(server.Port).Start();
            Require(result.TimedOut, "B1 持续响应测满超时应置 TimedOut=true");
            Require(result.Error == "测试超时未完成", "B1 持续响应超时 Error 文案错误：" + result.Error);
            string tvInfo = TvArchive.BuildTvInfo(result, true, true, true);
            Require(tvInfo == "[ACW]测试超时未完成", "B1 BuildTvInfo 应为 [ACW]测试超时未完成，实际=" + tvInfo);
            Require(ResolveCode(tvInfo) == "TV_ACW_TIMEOUT|NG2|NG2|TV_ACW_TIMEOUT|交流耐压测试超时",
                "B1 超时三处同源文案错误：" + ResolveCode(tvInfo));
        }

        using (var server = new FakeMeterServer(true))
        {
            var result = CreateMeter(server.Port).Start();
            Require(!result.TimedOut, "B2 首帧后断线不应置 TimedOut");
            Require(result.Error != null && result.Error.StartsWith("通信异常", StringComparison.Ordinal),
                "B2 断线 Error 应标明通信异常，实际=" + result.Error);
            string tvInfo = TvArchive.BuildTvInfo(result, true, true, true);
            Require(tvInfo == "[ACW]通信异常", "B2 断线 TVInfo 应仍为 [ACW]通信异常，实际=" + tvInfo);
            Require(ResolveCode(tvInfo) == "COMM_FAIL|NG2|NG2|COMM_FAIL|通讯异常",
                "B2 断线应归 COMM_FAIL/NG2，实际=" + ResolveCode(tvInfo));
        }
    }

    /// <summary>必修三：未加压连接失败/仪器实例为空 → NG3 新码；参数回读失败保持原 NG3 码。</summary>
    private static void TestNoPressureConnectFailure()
    {
        using (var server = new FakeMeterServer(false))
        {
            int unusedPort = server.Port;
            server.Dispose();
            var meter = CreateMeter(unusedPort);
            var result = meter.Start();
            Require(result.StartNotExecuted, "C1 入口连接失败应置 StartNotExecuted=true");
            Require(!result.TimedOut && !result.PreStartReadbackFailed, "C1 不应置 TimedOut 或 PreStartReadbackFailed");
            string tvInfo = TvArchive.BuildTvInfo(result, true, true, true);
            Require(tvInfo == "[ACW]未加压可复测-仪器连接失败", "C1 TVInfo 错误：" + tvInfo);
            Require(ResolveCode(tvInfo) == "TV_NO_PRESSURE_CONNECT_FAIL|NG3|NG3|TV_NO_PRESSURE_CONNECT_FAIL|未加压可复测-仪器连接失败",
                "C1 本地/MES/报工/机器人四处不一致：" + ResolveCode(tvInfo));

            // 双Y与点检隔离：standardLine=false 或 applyTestTimeoutCategory=false 时仍走原通信异常口径
            Require(TvArchive.BuildTvInfo(result, true, false, true) == "[ACW]通信异常", "C1 双Y不应启用新 NG3 分类");
            Require(TvArchive.BuildTvInfo(result, true, true, false) == "[ACW]通信异常", "C1 点检不应启用新 NG3 分类");
        }

        var flags = new Result();
        SetResultFlag(flags, "PreStartReadbackFailed", true);
        string readbackInfo = TvArchive.BuildTvInfo(flags, false, true, true);
        Require(readbackInfo == "[DCW]参数回读失败", "C2 参数回读失败标记错误：" + readbackInfo);
        Require(ResolveCode(readbackInfo) == "PARAM_READBACK_FAIL|NG3|NG3|PARAM_READBACK_FAIL|参数回读失败",
            "C2 参数回读失败原 NG3 码被改变：" + ResolveCode(readbackInfo));
    }

    private static int Main(string[] args)
    {
        try
        {
            Require(args != null && args.Length >= 1, "缺少临时目录参数");
            string root = args[0];
            Directory.CreateDirectory(root);
            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string template = Path.Combine(asmDir, "default.db");
            if (!File.Exists(template)) template = Path.Combine(asmDir, "database-migrations", "default.db");
            Require(File.Exists(template), "冒烟所需的 default.db 模板不存在：" + template);
            string destTemplate = Path.Combine(root, "default.db");
            if (!string.Equals(Path.GetFullPath(template), Path.GetFullPath(destTemplate), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(template, destTemplate, true);
            }

            Console.WriteLine("[stage] readers");
            TestReaders(root);
            Console.WriteLine("[stage] timeout-vs-disconnect");
            TestTimeoutVsDisconnect();
            Console.WriteLine("[stage] no-pressure-connect");
            TestNoPressureConnectFailure();
            Console.WriteLine("PASS: start-failure & columns smoke " + _passed + " assertions");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
