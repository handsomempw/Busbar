using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BusbarCompressionSystem.Utils;

internal static class DimensionCircleContractSmoke
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static string ReadSource(string repository, params string[] parts)
    {
        string path = Path.Combine(new[] { repository }.Concat(parts).ToArray());
        if (!File.Exists(path)) throw new FileNotFoundException("source not found", path);
        return File.ReadAllText(path);
    }

    private static bool HasAll(string text, IEnumerable<string> tokens)
    {
        return tokens.All(token => text.Contains(token));
    }

    private static void Main()
    {
        string repository = Directory.GetCurrentDirectory();
        while (!File.Exists(Path.Combine(repository, "BusbarCompressionSystem.sln")) &&
               repository != Path.GetPathRoot(repository))
        {
            repository = Directory.GetParent(repository).FullName;
        }

        string toolModel = ReadSource(repository, "BusbarCompressionSystem", "Model", "FaraVision", "Tool", "ToolModel.cs");
        string vision = ReadSource(repository, "BusbarCompressionSystem", "ViewModel", "MainViewModel_FaraVision.cs");
        string settings = ReadSource(repository, "BusbarCompressionSystem", "Model", "FaraVision", "SettingForm.xaml.cs");

        Require(toolModel.Contains("public class ToolModel : ObservableObject, IMetrologyLineParameters, IMetrologyCircleParameters"),
            "ToolModel 实现圆参数契约");
        Require(toolModel.Contains("public interface IMetrologyCircleParameters"), "圆参数契约已定义");
        Require(toolModel.Contains("public class DimensionCircleMetrologyParameters : ObservableObject, IMetrologyCircleParameters"),
            "圆参数对象已定义");

        string[] contractMembers =
        {
            "int MetrologyNumMeasures { get; }",
            "double MetrologyMeasureSigma { get; }",
            "int MetrologyMeasureThreshold { get; }",
            "string MetrologyMeasureTransition { get; }",
            "string MetrologyMeasureSelect { get; }",
            "double MetrologyMinScore { get; }",
            "int MetrologyMeasureLength1 { get; }",
            "int MetrologyMeasureLength2 { get; }"
        };
        int interfaceStart = toolModel.IndexOf("public interface IMetrologyCircleParameters", StringComparison.Ordinal);
        int interfaceEnd = toolModel.IndexOf("public class DimensionCircleMetrologyParameters", StringComparison.Ordinal);
        string interfaceBody = toolModel.Substring(interfaceStart, interfaceEnd - interfaceStart);
        Require(HasAll(interfaceBody, contractMembers), "圆契约包含全部8项参数");

        Require(toolModel.Contains("public DimensionCircleMetrologyParameters DimensionCircle1MetrologyParameters"),
            "圆1双侧实例已定义");
        Require(toolModel.Contains("public DimensionCircleMetrologyParameters DimensionCircle2MetrologyParameters"),
            "圆2双侧实例已定义");
        Require(toolModel.Contains("public bool NormalizeDimensionCircleMetrologyParametersForProjectLoad"),
            "圆参数版本迁移已定义");
        Require(toolModel.Contains("public void MirrorDimensionCircle1ParametersToLegacyFields"),
            "圆参数回写已定义");
        Require(toolModel.Contains("public bool ShouldSerializeDimensionCircleMetrologyParameterVersion"),
            "圆参数序列化边界已定义");

        string normalizeLine = toolModel.Substring(
            toolModel.IndexOf("NormalizeDimensionLineMetrologyParametersForProjectLoad(out string adjustmentSummary)", StringComparison.Ordinal));
        normalizeLine = normalizeLine.Substring(0, normalizeLine.IndexOf("return false;", StringComparison.Ordinal));
        Require(normalizeLine.Contains("MeasureType == DimensionMeasureType.直线到圆心"),
            "直线参数迁移适用于直线到圆心");

        int addCircle = vision.IndexOf("HOperatorSet.AddMetrologyObjectCircleMeasure(", StringComparison.Ordinal);
        if (addCircle < 0) throw new Exception("AddMetrologyObjectCircleMeasure not found");
        string circleCall = vision.Substring(addCircle, 900);
        string[] expectedOrder =
        {
            "parameters.MetrologyMeasureLength1",
            "parameters.MetrologyMeasureLength2",
            "parameters.MetrologyMeasureSigma",
            "parameters.MetrologyMeasureThreshold"
        };
        int cursor = 0;
        bool ordered = true;
        foreach (string token in expectedOrder)
        {
            int found = circleCall.IndexOf(token, cursor, StringComparison.Ordinal);
            if (found < 0) { ordered = false; break; }
            cursor = found + token.Length;
        }
        Require(ordered, "圆算子四处传参顺序正确（长度1/长度2/Sigma/阈值）");
        Require(!Regex.IsMatch(circleCall.Substring(0, 700), @"initRadius,\s*tool\.MetrologyTolerance"),
            "圆算子不再传入共享 Tolerance");
        Require(vision.Contains("initRadius <= parameters.MetrologyMeasureLength1"),
            "半径校验改为对径向搜索半长度校验");

        int detectMethod = vision.IndexOf("private bool DetectCircleWithMetrology(", StringComparison.Ordinal);
        int detectBody = vision.IndexOf('{', detectMethod);
        string detectSignature = vision.Substring(detectMethod, detectBody - detectMethod);
        Require(detectSignature.Contains("IMetrologyCircleParameters parameters"), "圆检测接受圆参数契约");
        Require(detectSignature.Contains("out double fitScore"), "圆检测输出拟合分数");

        foreach (string setting in new[] { "num_measures", "measure_sigma", "measure_threshold", "measure_select", "min_score" })
        {
            Require(vision.Contains("\"" + setting + "\", parameters.") ||
                    vision.Contains("\"" + setting + "\",  parameters."),
                "圆对象参数已设置: " + setting);
        }

        Require(vision.Contains("tool.GetDimensionCircleMetrologyParameters(1)") &&
                vision.Contains("tool.GetDimensionCircleMetrologyParameters(2)"),
            "圆检测按对象序号注入参数");
        Require(vision.Contains("DetectEdgeWithMetrology(image, line1Parameters, roi1"),
            "直线到圆心使用直线1独立参数");

        int previewCall = vision.IndexOf("public bool PreviewEdgesForROI(", StringComparison.Ordinal);
        string previewSignature = vision.Substring(previewCall, 700);
        Require(previewSignature.Contains("IMetrologyCircleParameters circleParameters = null"),
            "预览接口支持圆参数注入");

        // 第二轮修正的接入点
        Require(detectSignature.Contains("out string failReason"), "圆检测输出失败原因供精确提示");
        int lineToCirclePreview = vision.IndexOf("if (tool.MeasureType == DimensionMeasureType.直线到圆心)", StringComparison.Ordinal);
        string previewMap = vision.Substring(lineToCirclePreview, 400);
        Require(previewMap.Contains("object2CircleParameters = tool.GetDimensionCircleMetrologyParameters(1)"),
            "直线到圆心预览圆侧使用圆1参数");
        Require(Regex.IsMatch(settings, @"t\.MeasureType\s*==\s*DimensionMeasureType\.直线到圆心\s*\?\s*t\.MeasureObject2ROI"),
            "圆自动阈值按测量类型选正确ROI");
        Require(vision.Contains("t.DimensionCircleMetrologyParameterVersion = tool.DimensionCircleMetrologyParameterVersion"),
            "工具复制包含圆参数版本");
        Require(vision.Contains("DimensionCircleMetrologyParameters.FromSharedParameters(tool.DimensionCircle1MetrologyParameters)"),
            "工具复制包含圆1/圆2参数");
        Require(vision.Contains("Math.Min(parameters.MetrologyNumMeasures, 8)"),
            "圆预览卡尺示意使用注入参数");
        Require(vision.Contains("(radiusValue - radialHalfLength) * sinAngle"),
            "圆预览径向卡尺角度沿半径方向");
        Require(vision.Contains("result >= 0 && tool.DimensionK > 0"),
            "零距离参与毫米换算");
        Require(ReadSource(repository, "BusbarCompressionSystem", "Model", "FaraVision", "SettingForm.xaml")
                    .Contains("x:Name=\"DimensionLine2Tab\""),
            "高级设置页签可按需收敛");
        Require(ReadSource(repository, "BusbarCompressionSystem", "Model", "FaraVision", "SettingForm.xaml.cs")
                    .Contains("DimensionCircle2Tab.Visibility = circleToCircle ? Visibility.Visible : Visibility.Collapsed"),
            "圆心到圆心之外隐藏圆2页签");

        var imageFailure = new DimensionCircleDetectionException("圆心检测失败：未找到圆", true);
        var configurationFailure = new DimensionCircleDetectionException("圆心检测失败：圆半径过小", false);
        Require(DimensionDetectionFailure.CanRetryFromSavedImage(new Exception("测量失败", imageFailure)),
            "圆图像找边失败经包装后允许复测");
        Require(!DimensionDetectionFailure.CanRetryFromSavedImage(new Exception("测量失败", configurationFailure)),
            "圆参数错误经包装后保持失败且不复测");
        Require(!DimensionDetectionFailure.CanRetryFromSavedImage(new Exception("圆心检测失败：算子异常")),
            "未标记的圆检测异常不复测");
        Require(DimensionDetectionFailure.CanRetryFromSavedImage(new Exception("测量对象1边缘检测失败")) &&
                DimensionDetectionFailure.CanRetryFromSavedImage(new Exception("直线检测失败")),
            "既有直线找边失败仍可复测");
        Require(!DimensionDetectionFailure.CanRetryFromSavedImage(new Exception("ROI无效")) &&
                !DimensionDetectionFailure.CanRetryFromSavedImage(null),
            "ROI无效及空异常不复测");
        int radiusCheck = vision.IndexOf("if (initRadius <= parameters.MetrologyMeasureLength1)", detectBody, StringComparison.Ordinal);
        int addCircleAfterRadius = vision.IndexOf("HOperatorSet.AddMetrologyObjectCircleMeasure(", radiusCheck, StringComparison.Ordinal);
        string radiusFailure = vision.Substring(radiusCheck, addCircleAfterRadius - radiusCheck);
        Require(radiusFailure.Contains("return false;") && !radiusFailure.Contains("canRetryFromSavedImage = true"),
            "圆半径错误保持不可复测");
        int emptyCircle = vision.IndexOf("if (circleParameter == null || circleParameter.Length < 3)", addCircleAfterRadius, StringComparison.Ordinal);
        string emptyCircleBranch = vision.Substring(emptyCircle, vision.IndexOf('}', emptyCircle) - emptyCircle);
        Require(emptyCircleBranch.Contains("canRetryFromSavedImage = true") && emptyCircleBranch.Contains("return false;"),
            "圆拟合无结果标记为可复测");

        // 只读态与页签收敛回归：
        // 参数页签内容来自 ContentTemplate，只有选中时才生成 Slider/ComboBox，
        // 因此每个参数页签 TabControl 都必须挂接同一个 SelectionChanged 处理器，
        // 否则只读会话切换页签后可拖动参数，绕过动态密码编辑权限。
        string settingsXaml = ReadSource(repository, "BusbarCompressionSystem", "Model", "FaraVision", "SettingForm.xaml");
        string settingsCode = ReadSource(repository, "BusbarCompressionSystem", "Model", "FaraVision", "SettingForm.xaml.cs");

        foreach (string tabControl in new[] { "DimensionLineMetrologyTabs", "DimensionCircleMetrologyTabs" })
        {
            int declaration = settingsXaml.IndexOf("x:Name=\"" + tabControl + "\"", StringComparison.Ordinal);
            Require(declaration >= 0, "参数页签存在: " + tabControl);
            if (declaration < 0) continue;

            // 取该 TabControl 起始标签的完整片段，确认 SelectionChanged 挂在同一元素上。
            int tagEnd = settingsXaml.IndexOf('>', declaration);
            string tag = settingsXaml.Substring(declaration, tagEnd - declaration);
            Require(tag.Contains("SelectionChanged=\"DimensionMetrologyTabs_SelectionChanged\""),
                "只读态补禁用钩子已挂接: " + tabControl);
        }

        Require(settingsCode.Contains("private void DimensionMetrologyTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)"),
            "只读态补禁用处理器已定义");

        // 处理器必须在只读会话下延后到 Loaded 优先级重扫视觉树；
        // 同步重扫时新页签模板尚未展开，禁用会落空。
        int handlerStart = settingsCode.IndexOf("private void DimensionMetrologyTabs_SelectionChanged(", StringComparison.Ordinal);
        int handlerEnd = settingsCode.IndexOf("DispatcherPriority.Loaded", handlerStart, StringComparison.Ordinal);
        Require(handlerStart >= 0 && handlerEnd > handlerStart, "页签切换后延后重扫视觉树");
        string handlerBody = settingsCode.Substring(handlerStart, handlerEnd - handlerStart);
        Require(handlerBody.Contains("if (!_isReadOnly)") && handlerBody.Contains("ApplyReadOnlyToElement(ToolParameterPanel)"),
            "仅在只读会话重扫工具参数面板");

        // 隐藏当前选中页签会让内容区空白，收敛可见性后必须回退选中项。
        Require(settingsCode.Contains("private static void EnsureSelectedTabVisible(TabControl tabs)"),
            "隐藏选中页签后的选中项回退已实现");
        Require(settingsCode.Contains("EnsureSelectedTabVisible(DimensionLineMetrologyTabs)") &&
                settingsCode.Contains("EnsureSelectedTabVisible(DimensionCircleMetrologyTabs)"),
            "两条参数页签均执行选中项回退");

        Console.WriteLine("ALL DIMENSION CIRCLE CONTRACT CHECKS PASSED");
    }
}
