using System;

internal static class TvProcessUploadFilterSmoke
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Main()
    {
        const string process = "1,1,Ramp Up,100,1,0/1,1,Dwell,200,2,1/1,1,Ramp Down,50,0.5,2/";
        const string terminal = "1,1,PASS,200,2,3/";
        string raw = process + terminal;
        Require(AT9620.AT9620.FilterProcessRecordForUpload(raw) == process, "PASS must be excluded from the curve");
        Require(raw == process + terminal, "raw record must remain intact");
        Require(AT9620.AT9620.FilterProcessRecordForUpload(process + "1,1,SHORT,200,2,3/") == process,
            "instrument NG must be excluded");
        Require(AT9620.AT9620.FilterProcessRecordForUpload(process + "1,1,ng,200,2,3/") == process,
            "NG status must be excluded case-insensitively");
        AT9620.AT9620.ConfigureKnownTerminalStatuses(new[] { "CUSTOM-END", "Dwell" });
        Require(AT9620.AT9620.FilterProcessRecordForUpload(process + "1,1,CUSTOM-END,200,2,3/") == process,
            "configured terminal status must be excluded and process statuses retained");
        Require(AT9620.AT9620.FilterProcessRecordForUpload("1,1,UNKNOWN,1,2,3/malformed/") ==
                "1,1,UNKNOWN,1,2,3/malformed/", "unknown and malformed records must be retained");
        Require(AT9620.AT9620.FilterProcessRecordForUpload(null) == null, "null must be preserved");
        Console.WriteLine("TV process upload filtering passed.");
    }
}
