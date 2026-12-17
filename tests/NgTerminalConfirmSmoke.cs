using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AT9620;

/// <summary>
/// T03 耐压结束态确认冒烟测试（架构文档第 11 章 TC-34 ~ TC-40）。
/// 手法沿用 tests\DcStableVoltageSmoke.cs：用本地 TcpListener 启动"假仪器"，
/// 按脚本逐条应答 Fetch?（null 表示不回应，用来模拟超时/空包）。
/// 需要先有可用的 AT9620.dll（现场 MSBuild 产物），见 Run-NgTerminalConfirmSmoke.ps1。
/// </summary>
internal static class NgTerminalConfirmSmoke
{
    private static int _passed;

    /// <summary>断言：false 即抛出，带用例编号与说明。</summary>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    /// <summary>跑一次完整测试。script 为 Fetch? 的逐条应答；null = 不回应（模拟超时/空包）。</summary>
    /// <param name="script">Fetch? 应答脚本，按顺序消费；用尽后沿用最后一项。</param>
    /// <param name="diagnostics">收集诊断日志行（AT9620.DiagnosticLog 的输出）。</param>
    /// <param name="sn">注入的 DiagnosticSn。</param>
    /// <param name="measureDwell">验证直流稳定段时等待真实保压时间，状态回放可跳过等待。</param>
    /// <param name="mismatch">模拟启动前回读电压与设定不符，并确认仪器未收到启动命令。</param>
    internal static AT9620.Result RunInstrument(IList<string> script, List<string> diagnostics, string sn, bool measureDwell = true, bool mismatch = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        bool started = false;
        Task server = Task.Run(() =>
        {
            try
            {
                using (var client = listener.AcceptTcpClient())
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII))
                {
                    int fetches = 0;
                    string command;
                    while ((command = reader.ReadLine()) != null)
                    {
                        string response;
                        if (command == "FUNC:SOUR:STEP?") response = "STEP-TOTAL 1";
                        else if (command == "rp? 1") response = mismatch ? "DCW,800,6,0,0,0,0,0,0,0" : "DCW,2700,6,0,0,0,0,0,0,0";
                        else if (command == "FUNCtion:STARt")
                        {
                            started = true;
                            continue;
                        }
                        else if (command == "Fetch?")
                        {
                            int index = Math.Min(fetches, script.Count - 1);
                            response = script[index];
                            fetches++;
                            // 第二次采样前等待 2.1s：让 Dwell 达到"保压两秒"口径，DCStableMaxVoltage 才有值
                            if (measureDwell && fetches == 2) Thread.Sleep(2100);
                        }
                        else
                        {
                            // FUNCtion:STARt / FUNCtion:STOP 等无应答指令
                            continue;
                        }

                        if (response == null) continue;                 // 模拟"仪器不回应"
                        byte[] bytes = Encoding.ASCII.GetBytes(response + "\n");
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            }
            catch (Exception)
            {
                // 客户端主动断开属正常收尾
            }
        });

        try
        {
            var meter = new AT9620.AT9620
            {
                IP = "127.0.0.1",
                Port = port,
                delaytime = 0,
                PostSendDelayMs = 0,
                FetchReceiveTimeoutMs = 3000,
                FetchMaxAttempts = 1,
                SetupQueryMaxAttempts = 1,
                DiagnosticSn = sn,
                TVParameter = new AT9620.TVParameter
                {
                    TestMode = AT9620.TestMode.DCW,
                    Voltage = 2700,
                    TestTime = 6,
                    RiseTime = 0,
                    FallTime = 0,
                    High = 0,
                    Low = 0,
                    Arc = 0
                }
            };
            meter.DataReceived += (sender, args) => { };
            meter.DiagnosticLog = line => { lock (diagnostics) { diagnostics.Add(line ?? string.Empty); } };
            AT9620.Result result = meter.Start();
            Require(server.Wait(30000), "假仪器线程未结束");
            Require(!mismatch || !started, "参数不一致仍启动了耐压");
            return result;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>取诊断日志全文，便于做关键词断言。</summary>
    private static string Join(List<string> diagnostics)
    {
        lock (diagnostics) { return string.Join("\n", diagnostics.ToArray()); }
    }

    internal static string Fetch(string status, float voltage, double time)
    {
        return "1,1," + status + "," + voltage.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",1," +
               time.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>TC-34 ~ TC-40：结束态确认规则。</summary>
    private static void TestTerminalConfirm()
    {
        // TC-34 3 次一致 → 采信（PASS）
        var diag34 = new List<string>();
        var seq34 = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("PASS", 2700, 2.2), Fetch("PASS", 2700, 2.3), Fetch("PASS", 2700, 2.4) };
        AT9620.Result r34 = RunInstrument(seq34, diag34, "TC34SN");
        Require(r34.Success, "TC-34 3 次一致 PASS 必须采信为成功，实际 Error=" + r34.Error);
        Require(r34.DCStableMaxVoltage.HasValue && Math.Abs(r34.DCStableMaxVoltage.Value - 2700) < 0.01,
            "TC-34 采信后必须保留 DC 保压电压");
        Require(Join(diag34).Contains("【结束态确认】") && Join(diag34).Contains("3/3"),
            "TC-34 诊断日志应含【结束态确认】与 3/3");
        _passed++;

        // TC-35 3 次内状态不一致 → 判通信异常，且不保留 DC 电压
        var diag35 = new List<string>();
        var seq35 = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("PASS", 2700, 2.2), Fetch("PASS", 2700, 2.3), Fetch("SHORT", 2700, 2.4) };
        AT9620.Result r35 = RunInstrument(seq35, diag35, "TC35SN");
        Require(!r35.Success, "TC-35 状态不一致必须判失败");
        Require((r35.Error ?? string.Empty).Contains("不一致"), "TC-35 Error 应含'不一致'，实际=" + r35.Error);
        Require(!r35.DCStableMaxVoltage.HasValue, "TC-35 结果矛盾时不得保留 DC 保压电压");
        _passed++;

        // TC-36 NG 结束态同样走 3 次确认
        var diag36 = new List<string>();
        var seq36 = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("SHORT", 2700, 2.2), Fetch("SHORT", 2700, 2.3), Fetch("SHORT", 2700, 2.4) };
        AT9620.Result r36 = RunInstrument(seq36, diag36, "TC36SN");
        Require(!r36.Success && r36.Error == "SHORT", "TC-36 应判 SHORT，实际=" + r36.Error);
        Require(r36.DCStableMaxVoltage.HasValue, "TC-36 采信 NG 结论后仍应保留 DC 保压电压");
        _passed++;

        // TC-37 收到 PASS 后仪器不再回应 → 采信首次结果 + 显式警告日志，不判通信异常
        var diag37 = new List<string>();
        var seq37 = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("PASS", 2700, 2.2), null };
        AT9620.Result r37 = RunInstrument(seq37, diag37, "BAR20261211001");
        Require(r37.Success, "TC-37 缺包必须采信首次 PASS（不得升级成通信异常），实际 Error=" + r37.Error);
        string diag37Text = Join(diag37);
        Require(diag37Text.Contains("[耐压结束态确认]"), "TC-37 必须写[耐压结束态确认]警告日志");
        Require(diag37Text.Contains("SN=BAR20261211001"), "TC-37 警告日志必须带 SN");
        Require(diag37Text.Contains("首个结束态=PASS"), "TC-37 警告日志必须带首个结束态");
        Require(r37.DCStableMaxVoltage.HasValue, "TC-37 采信首次结果后应保留 DC 保压电压");
        _passed++;

        // TC-37b 第二次回读空包 → 立即采信首次结果（第 3 次不再读取）
        var diag37B = new List<string>();
        var seq37B = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("PASS", 2700, 2.2), string.Empty, Fetch("PASS", 2700, 2.5) };
        AT9620.Result r37B = RunInstrument(seq37B, diag37B, "TC37BSN");
        Require(r37B.Success, "TC-37b 空包也必须采信首次 PASS，实际 Error=" + r37B.Error);
        Require(Join(diag37B).Contains("[耐压结束态确认]"), "TC-37b 应写缺包警告日志");
        _passed++;

        // TC-37c NG 结束态缺包同样适用（不得因缺包升级成通信异常 NG2）
        var diag37C = new List<string>();
        var seq37C = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("BREAKDOWN", 2700, 2.2), null };
        AT9620.Result r37C = RunInstrument(seq37C, diag37C, "TC37CSN");
        Require(!r37C.Success && r37C.Error == "BREAKDOWN",
            "TC-37c 缺包时仍应采信首次 BREAKDOWN，实际=" + r37C.Error);
        Require(Join(diag37C).Contains("[耐压结束态确认]"), "TC-37c 应写缺包警告日志");
        _passed++;

        // TC-38 全程无结束态、连续未知码 → 通信异常（回归：未知状态路径一行未改）
        var diag38 = new List<string>();
        var seq38 = new List<string> { Fetch("Dwell", 2700, 0), Fetch("InvalidStatus", 2700, 1), Fetch("InvalidStatus", 2700, 1.1), Fetch("InvalidStatus", 2700, 1.2), Fetch("InvalidStatus", 2700, 1.3) };
        AT9620.Result r38 = RunInstrument(seq38, diag38, "TC38SN");
        Require(!r38.Success && (r38.Error ?? string.Empty).Contains("通信异常"),
            "TC-38 未知状态连 3 次应判通信异常，实际=" + r38.Error);
        Require(!r38.DCStableMaxVoltage.HasValue, "TC-38 通信异常不得保留 DC 保压电压");
        _passed++;

        // TC-38b PASS 之后连续未知码 → 走结束态确认缺包路径（不得走未知状态通信异常路径）
        var diag38B = new List<string>();
        var seq38B = new List<string> { Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("PASS", 2700, 2.2), Fetch("InvalidStatus", 2700, 2.3), Fetch("InvalidStatus", 2700, 2.4) };
        AT9620.Result r38B = RunInstrument(seq38B, diag38B, "TC38BSN");
        Require(r38B.Success, "TC-38b 结束态之后的未知码必须按缺包采信首次 PASS，实际 Error=" + r38B.Error);
        Require(Join(diag38B).Contains("[耐压结束态确认]"), "TC-38b 应写缺包警告日志");
        _passed++;

        // TC-40 已采信即 break，后续过程态不影响结论
        var diag40 = new List<string>();
        var seq40 = new List<string>
        {
            Fetch("Dwell", 2700, 0), Fetch("Dwell", 2700, 2.1), Fetch("PASS", 2700, 2.2),
            Fetch("PASS", 2700, 2.3), Fetch("PASS", 2700, 2.4), Fetch("Dwell", 2700, 2.5), Fetch("Dwell", 2700, 2.6)
        };
        AT9620.Result r40 = RunInstrument(seq40, diag40, "TC40SN");
        Require(r40.Success, "TC-40 采信后结论不应被后续过程态改变，实际 Error=" + r40.Error);
        _passed++;
    }

    /// <summary>TC-39 结束态可能被读到多次 → EndDwell 必须幂等。</summary>
    private static void TestEndDwellIdempotent()
    {
        var samples = new AT9620.DcStableVoltageAccumulator();
        samples.AddSample("Dwell", 2700, 0);
        samples.AddSample("Dwell", 2710, 2.1);
        samples.EndDwell();
        float? first = samples.MaxVoltage;
        samples.EndDwell();
        samples.EndDwell();
        Require(first.HasValue && first.Value == 2710, "TC-39 首次 EndDwell 后应为 2710，实际=" + first);
        Require(samples.MaxVoltage == first, "TC-39 重复 EndDwell 不得改变 MaxVoltage");
        _passed++;
    }

    private static int Main(string[] args)
    {
        try
        {
            TestEndDwellIdempotent();
            TestTerminalConfirm();
            Console.WriteLine("PASS: NG terminal-confirm smoke " + _passed + " cases (TC-34~TC-40)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
