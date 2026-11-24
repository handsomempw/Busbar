using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusbarCompressionSystem.Utils;

internal static class ElectricalParameterMappingSmoke
{
    private sealed class Parameter
    {
        public string Name { get; set; }
        public int Value { get; set; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static List<Parameter> Find(List<Parameter> parameters, string key, List<string> logs)
    {
        return ElectricalParameterMapper.FindMatches(parameters, key, item => item.Name, logs.Add);
    }

    private static void Main()
    {
        string directory = Path.Combine(Path.GetTempPath(), "BusbarParameterMapping-" + Guid.NewGuid().ToString("N"), "配置");
        string path = Path.Combine(directory, "电测工艺参数字段映射.xml");
        var logs = new List<string>();
        var firstLoad = ConfigXmlSaveHelper.TryLoad(path, ElectricalParameterMappingConfiguration.CreateDefault, logs.Add);
        Require(!firstLoad.LoadFailed && ConfigXmlSaveHelper.TrySave(path, firstLoad.Data, false, logs.Add), "首次部署生成默认 XML");

        var loaded = ConfigXmlSaveHelper.TryLoad(path, ElectricalParameterMappingConfiguration.CreateDefault, logs.Add);
        Require(!loaded.LoadFailed && !loaded.RestoredFromBackup, "默认 XML 可重新读取");
        logs.Clear();
        ElectricalParameterMapper.Reload(loaded.Data, logs.Add);
        Require(logs.Count == 0, "默认映射无告警");

        var parameters = new List<Parameter>
        {
            new Parameter { Name = "压力上限", Value = 110 },
            new Parameter { Name = "极壳压力上限", Value = 120 },
            new Parameter { Name = "直流极壳压力上限", Value = 130 },
            new Parameter { Name = "IR绝缘电阻下限", Value = 5 },
            new Parameter { Name = "IR测试电压上限", Value = 6 }
        };
        Require(Find(parameters, "ACW.PressureMax", logs).Single().Value == 120, "交流默认压力上限");
        Require(Find(parameters, "DCW.PressureMax", logs).Single().Value == 130, "直流默认压力上限独立匹配");
        Require(Find(parameters, "IR.ResistanceLow", logs).Single().Value == 5, "IR 电阻下限包含匹配");
        Require(Find(parameters, "IR.Voltage", logs).Count == 0
            && Find(parameters, "IR.VoltageHigh", logs).Single().Value == 6, "IR 电压排除上下限并识别电压上限");

        ElectricalParameterFieldMapping field = loaded.Data.Fields.Single(item => item.Key == "ACW.PressureMax");
        field.Names.Insert(0, new ElectricalParameterNameMapping { Value = "压力上限" });
        Require(ConfigXmlSaveHelper.TrySave(path, loaded.Data, false, logs.Add), "现场字段映射可保存");
        loaded = ConfigXmlSaveHelper.TryLoad(path, ElectricalParameterMappingConfiguration.CreateDefault, logs.Add);
        logs.Clear();
        ElectricalParameterMapper.Reload(loaded.Data, logs.Add);
        Require(Find(parameters, "ACW.PressureMax", logs).Single().Value == 110
            && logs.Any(item => item.Contains("多个 MES 字段")), "现场候选优先并提示多字段命中");

        parameters.RemoveAt(0);
        logs.Clear();
        Require(Find(parameters, "ACW.PressureMax", logs).Single().Value == 120, "现场名称缺失时读取内置字段");
        loaded.Data.Fields.Single(item => item.Key == "ACW.PressureMax").Names = new List<ElectricalParameterNameMapping>
        {
            new ElectricalParameterNameMapping { Value = "压力上限" }
        };
        ElectricalParameterMapper.Reload(loaded.Data, logs.Add);
        Require(Find(parameters, "ACW.PressureMax", logs).Single().Value == 120, "XML 替换原名称后保留内置字段回退");
        Require(Find(parameters, "ACW.PressureMin", logs).Count == 0, "MES 缺少字段时返回空集合");
        parameters.Add(new Parameter { Name = "极壳压力上限", Value = 140 });
        logs.Clear();
        Require(Find(parameters, "ACW.PressureMax", logs).First().Value == 120
            && logs.Any(item => item.Contains("2 条记录")), "MES 同名记录告警并使用首条");

        loaded.Data.Fields.Single(item => item.Key == "ACW.PressureMax").Names.Clear();
        loaded.Data.Fields.Add(new ElectricalParameterFieldMapping { Key = "错键" });
        logs.Clear();
        ElectricalParameterMapper.Reload(loaded.Data, logs.Add);
        Require(logs.Any(item => item.Contains("未知业务"))
            && Find(parameters, "ACW.PressureMax", logs).First().Value == 120, "未知业务键告警且空映射回退");

        File.WriteAllText(path, "<损坏");
        var recovered = ConfigXmlSaveHelper.TryLoad(path, ElectricalParameterMappingConfiguration.CreateDefault, logs.Add);
        Require(recovered.RestoredFromBackup && !recovered.LoadFailed, "损坏 XML 从配置备份恢复");
        string brokenPath = Path.Combine(directory, "无法恢复.xml");
        File.WriteAllText(brokenPath, "<损坏");
        var broken = ConfigXmlSaveHelper.TryLoad(brokenPath, ElectricalParameterMappingConfiguration.CreateDefault, logs.Add);
        ElectricalParameterMapper.Reload(broken.Data, logs.Add);
        Require(broken.LoadFailed && File.ReadAllText(brokenPath) == "<损坏"
            && Find(parameters, "DCW.PressureMax", logs).Single().Value == 130, "无法恢复时保留损坏文件并使用默认映射");
        Console.WriteLine("配置测试目录：" + directory);
    }
}
