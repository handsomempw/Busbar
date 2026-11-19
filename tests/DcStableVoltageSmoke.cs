using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLITEDATABASE;

internal static class DcStableVoltageSmoke
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void TestSamples()
    {
        var samples = new AT9620.DcStableVoltageAccumulator();
        samples.AddSample("Ramp Up", 2900, 0);
        samples.AddSample("Dwell", 2700, 1);
        samples.AddSample("Dwell", 2800, 2.999);
        Require(!samples.MaxVoltage.HasValue, "Dwell before two seconds must be empty");
        samples.AddSample("Dwell", 2695, 3);
        samples.AddSample("Dwell", float.NaN, 3.1);
        samples.AddSample("Dwell", float.PositiveInfinity, 3.2);
        samples.AddSample("Dwell", -1, 3.3);
        samples.AddSample("Dwell", 2702, 3.4);
        samples.AddSample("Ramp Down", 3000, 3.5);
        samples.AddSample("Dwell", 3100, 4);
        Require(samples.MaxVoltage == 2702, "Dwell maximum or phase boundary is incorrect");
    }

    private static AT9620.Result RunInstrument(string finalStatus, AT9620.TestMode mode = AT9620.TestMode.DCW)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(() =>
        {
            using (var client = listener.AcceptTcpClient())
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII))
            {
                int fetches = 0;
                string command;
                while ((command = reader.ReadLine()) != null)
                {
                    string response = null;
                    if (command == "FUNC:SOUR:STEP?") response = "STEP-TOTAL 1";
                    else if (command == "rp? 1") response = mode + ",2700,6,0,0,0,0,0,0,0";
                    else if (command == "Fetch?")
                    {
                        fetches++;
                        if (fetches == 1) response = "1,1,Dwell,2700,1,0";
                        else if (fetches == 2)
                        {
                            Thread.Sleep(2200);
                            response = "1,1,Dwell,2702,1,2.2";
                        }
                        else response = "1,1," + (finalStatus == "TIMEOUT" ? "Ramp Up" : finalStatus) + ",2700,1,2.3";
                    }
                    if (response != null)
                    {
                        byte[] bytes = Encoding.ASCII.GetBytes(response + "\n");
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            }
        });

        try
        {
            var meter = new AT9620.AT9620
            {
                IP = "127.0.0.1", Port = port, delaytime = 0, PostSendDelayMs = 0,
                FetchReceiveTimeoutMs = 4000, FetchMaxAttempts = 1, SetupQueryMaxAttempts = 1,
                TVParameter = new AT9620.TVParameter
                {
                    TestMode = mode, Voltage = 2700, TestTime = 6,
                    RiseTime = 0, FallTime = 0, High = 0, Low = 0, Arc = 0
                }
            };
            meter.DataReceived += (sender, args) => { };
            AT9620.Result result = meter.Start();
            Require(server.Wait(5000), "Instrument simulator did not stop");
            return result;
        }
        finally { listener.Stop(); }
    }

    private static void TestInstrument()
    {
        var pass = RunInstrument("PASS");
        Require(pass.Success && pass.DCStableMaxVoltage == 2702, "PASS must retain the stable maximum");
        var ng = RunInstrument("SHORT");
        Require(!ng.Success && ng.Error == "SHORT" && ng.DCStableMaxVoltage == 2702, "Trusted NG must retain the measured maximum");
        var communicationFailure = RunInstrument("InvalidStatus");
        Require(!communicationFailure.Success && communicationFailure.Error.Contains("通信异常") &&
                !communicationFailure.DCStableMaxVoltage.HasValue, "Communication failure must return null");
        var timeout = RunInstrument("TIMEOUT");
        Require(!timeout.Success && timeout.Error.Contains("超时") && !timeout.DCStableMaxVoltage.HasValue,
                "Timeout must return null after receiving a valid stable voltage");
        var acw = RunInstrument("PASS", AT9620.TestMode.ACW);
        Require(acw.Success && !acw.DCStableMaxVoltage.HasValue, "ACW must not return a DC stable voltage");
    }

    private static void Execute(string connection, string sql)
    {
        using (var db = new SQLiteConnection(connection))
        {
            db.Open();
            using (var command = new SQLiteCommand(sql, db)) command.ExecuteNonQuery();
        }
    }

    private static void CreateLegacyDatabase(string path)
    {
        SQLiteConnection.CreateFile(path);
        Execute("Data Source=" + path, "CREATE TABLE BusbarCompressionData (ID INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "PARTNOID TEXT, WOCODE TEXT, SN TEXT, EQUIPMENTID TEXT, STATIONCODE TEXT, DATETIME TEXT, " +
            "TAKEPHOTO1 INTEGER, RES REAL, TVMAXVOLTAGE REAL, TVMAXCURRENT REAL, TVRESULT INTEGER, " +
            "TVMeterID TEXT, TVInfo TEXT, PRESSURE_MAX INTEGER, PRESSURE_AVERAGE INTEGER, PRESSURE_MIN INTEGER, " +
            "PRESSURE_RESULT INTEGER, TAKEPHOTO2 INTEGER)");
    }

    private static void TestDatabases(string root)
    {
        Environment.CurrentDirectory = root;
        string directory = Path.Combine(root, "数据库");
        Directory.CreateDirectory(directory);
        string template = Path.Combine(directory, "default.db");
        string legacy = Path.Combine(directory, "OLD.db");
        CreateLegacyDatabase(template);
        CreateLegacyDatabase(legacy);
        Execute("Data Source=" + legacy, "INSERT INTO BusbarCompressionData(SN,TVMAXVOLTAGE,TVInfo) VALUES('HISTORY',2500,'[DCW]PASS')");

        string oldConnection = sqlite.CheckDataBase("OLD", "P", "HISTORY");
        Require(!string.IsNullOrEmpty(oldConnection), "Legacy migration failed");
        Require(!string.IsNullOrEmpty(sqlite.CheckDataBase("OLD", "P", "HISTORY")), "Migration must be repeatable");
        DataTable historical = sqlite.Read("SELECT TVMAXVOLTAGE, DCW_STABLE_MAX_VOLTAGE FROM BusbarCompressionData WHERE SN='HISTORY'", oldConnection);
        Require(historical.Rows.Count == 1 && Convert.ToSingle(historical.Rows[0][0]) == 2500 && historical.Rows[0].IsNull(1), "Legacy data changed");

        Execute(oldConnection, "INSERT INTO BusbarCompressionData(SN) VALUES('STANDARD')");
        Require(sqlite.UpdateTV("OLD", "P", "STANDARD", 1, 2750, true, 1, "[DCW]PASS", "TV1", 2702), "Standard update failed");
        var standard = sqlite.GetStandardElectricalTestProcessRows("OLD", "P", "STANDARD");
        Require(standard.Count == 1 && standard[0].DCStableMaxVoltage == 2702, "Standard readback failed");
        Require(sqlite.InsertTV_SecondTest("OLD", "P", "STANDARD", "1", "EQ", 1, 2750, true, 1, "[ACW]PASS", "TV1"), "Second test insert failed");
        standard = sqlite.GetStandardElectricalTestProcessRows("OLD", "P", "STANDARD");
        Require(standard.Count == 2 && standard.Exists(x => x.TestMode == "DCW" && x.DCStableMaxVoltage == 2702) &&
                standard.Exists(x => x.TestMode == "ACW" && !x.DCStableMaxVoltage.HasValue), "Standard mode isolation failed");

        Require(!string.IsNullOrEmpty(sqlite.CheckDataBase("NEW", "P", "Y")), "New work order from legacy template failed");
        long dc1 = sqlite.InsertDualYTestAttempt("NEW", "P", "Y", "1", "EQ", 1, 2750, true, 1, "[DCW]PASS", "TV1", DateTime.Now, 2702);
        long dc2 = sqlite.InsertDualYTestAttempt("NEW", "P", "Y", "1", "EQ", 1, 2751, true, 1, "[DCW]PASS", "TV1", DateTime.Now, 2703);
        long ac = sqlite.InsertDualYTestAttempt("NEW", "P", "Y", "1", "EQ", 1, 2752, true, 1, "[ACW]PASS", "TV1", DateTime.Now);
        long otherStation = sqlite.InsertDualYTestAttempt("NEW", "P", "Y2", "1", "EQ", 1, 2750, true, 1, "[DCW]PASS", "TV2", DateTime.Now, 2710);
        Require(dc1 > 0 && dc2 > 0 && ac > 0 && otherStation > 0, "Dual Y inserts failed");
        var rows = sqlite.GetElectricalTestProcessRowsByIds("NEW", "P", "Y", new[] { dc1, dc2, ac });
        Require(rows.Count == 3 && rows[0].DCStableMaxVoltage == 2702 && rows[1].DCStableMaxVoltage == 2703 &&
                !rows[2].DCStableMaxVoltage.HasValue, "Dual Y attempts are not isolated");
        var isolatedRows = sqlite.GetElectricalTestProcessRowsByIds("NEW", "P", "Y2", new[] { dc1, otherStation });
        Require(isolatedRows.Count == 1 && isolatedRows[0].Id == otherStation && isolatedRows[0].DCStableMaxVoltage == 2710,
                "Dual Y product identity isolation failed");
    }

    private static int Main(string[] args)
    {
        try
        {
            TestSamples();
            TestInstrument();
            TestDatabases(args[0]);
            Console.WriteLine("PASS: sample boundaries, PASS/NG/communication failure, legacy/new SQLite, standard and Dual Y attempts");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
