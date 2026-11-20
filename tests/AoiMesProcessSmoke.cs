using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Reflection;

internal static class AoiMesProcessSmoke
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static int Main(string[] args)
    {
        try
        {
            string binaries = Path.GetFullPath(args[0]);
            AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
            {
                string path = Path.Combine(binaries, new AssemblyName(eventArgs.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };

            Assembly mesAssembly = Assembly.LoadFrom(Path.Combine(binaries, "MES_ORACLE_DATABASE.dll"));
            Type mesType = mesAssembly.GetType("MES_ORACLE_DATABASE.MES_ORACLE_DATABASE", true);
            MethodInfo buildSql = mesType.GetMethod("BuildAoiProcessInsertSql", BindingFlags.NonPublic | BindingFlags.Static);
            Require(buildSql != null, "AOI insert builder is missing");

            using (var connection = new SQLiteConnection("Data Source=:memory:;Version=3;"))
            {
                connection.Open();
                Execute(connection, "ATTACH DATABASE ':memory:' AS SCADA_MES");
                Execute(connection, "CREATE TABLE SCADA_MES.\"BusbarCompressionData\" (" +
                    "STATIONCODE TEXT, EQUIPMENTID TEXT, PARTNOID TEXT, WOCODE TEXT, SN TEXT, TAKEPHOTO1 INTEGER, " +
                    "RES REAL, TVMAXVOLTAGE REAL, DCW_STABLE_MAX_VOLTAGE REAL, TVMAXCURRENT REAL, TVMETERID TEXT, " +
                    "TVINFO TEXT, TVRESULT INTEGER, PRESSURE_MAX INTEGER, PRESSURE_AVERAGE INTEGER, " +
                    "PRESSURE_MIN INTEGER, PRESSURE_RESULT INTEGER, TAKEPHOTO2 INTEGER, RESULT TEXT)");

                foreach (bool? aoi in new bool?[] { true, false, null })
                {
                    string sql = (string)buildSql.Invoke(null, new object[] { "S'2", "EQ", "P", "WO", "SN'1", aoi, "综合'结果" });
                    Execute(connection, sql);
                }

                using (var command = new SQLiteCommand("SELECT * FROM SCADA_MES.\"BusbarCompressionData\" ORDER BY rowid", connection))
                using (var reader = command.ExecuteReader())
                {
                    string[] expectedInfo = { "[AOI] OK", "[AOI] NG", "[AOI] PENDING" };
                    int index = 0;
                    while (reader.Read())
                    {
                        Require(index < expectedInfo.Length, "Unexpected AOI row");
                        Require(Convert.ToString(reader["TVINFO"]) == expectedInfo[index], "AOI status mismatch");
                        Require(Convert.ToString(reader["SN"]) == "SN'1", "SN escaping mismatch");
                        Require(Convert.ToString(reader["STATIONCODE"]) == "S'2", "Station escaping mismatch");
                        Require(Convert.ToString(reader["RESULT"]) == "综合'结果", "Result escaping mismatch");
                        foreach (string column in new[] { "TAKEPHOTO1", "RES", "TVMAXVOLTAGE", "DCW_STABLE_MAX_VOLTAGE", "TVMAXCURRENT", "TVMETERID", "TVRESULT", "PRESSURE_MAX", "PRESSURE_AVERAGE", "PRESSURE_MIN", "PRESSURE_RESULT" })
                            Require(reader[column] == DBNull.Value, column + " must be NULL");
                        if (index == 2) Require(reader["TAKEPHOTO2"] == DBNull.Value, "Pending AOI must be NULL");
                        else Require(Convert.ToInt32(reader["TAKEPHOTO2"]) == 1 - index, "AOI result mismatch");
                        index++;
                    }
                    Require(index == 3, "Expected three AOI cases");
                }
            }

            Console.WriteLine("PASS: AOI OK, NG, pending, nullable electrical fields and SQL escaping");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Execute(SQLiteConnection connection, string sql)
    {
        using (var command = new SQLiteCommand(sql, connection)) command.ExecuteNonQuery();
    }
}
