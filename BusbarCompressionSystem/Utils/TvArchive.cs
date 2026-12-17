using AT9620;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>将已结束的 ACW/DCW 测试转换为界面、工单和 MES 共用的状态文本。</summary>
    public static class TvArchive
    {
        /// <summary>
        /// 仅翻译仪器最终采信的原码。结束态矛盾、采样超时等无结论场景统一记录通信异常，
        /// 避免最后一次采样的 PASS 掩盖异常。标准线启动前回读失败单独归档为可复测的参数异常。
        /// </summary>
        /// <param name="result">本轮 Start 的最终结果，包含缺包时采信的首个结束态。</param>
        /// <param name="isAcw">交流耐压传 true，直流耐压传 false，决定工单行的模式前缀。</param>
        /// <param name="standardLine">标准线区分测前回读，双 Y 保留原通信异常处理。</param>
        /// <returns>带模式前缀的显示文本。判级使用同一结果的 TerminalStatus 原码。</returns>
        public static string BuildTvInfo(Result result, bool isAcw, bool standardLine = true)
        {
            if (standardLine && result?.PreStartReadbackFailed == true)
                return TvStatusTranslator.AddTestModePrefix(TvStatusTranslator.ParameterReadbackFailureStatus, isAcw);

            string status = result?.TerminalStatus;
            return TvStatusTranslator.AddTestModePrefix(
                string.IsNullOrWhiteSpace(status) ? TvStatusTranslator.CommunicationFailureStatus
                                                 : TvStatusTranslator.Translate(status), isAcw);
        }
    }
}
