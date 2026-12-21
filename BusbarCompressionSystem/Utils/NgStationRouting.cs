using SQLITEDATABASE;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>标准工位的分流约定。点检与双 Y 由各自的工艺入口处理。</summary>
    public static class NgStationRouting
    {
        /// <summary>
        /// 机器人等待 CHECK1 时直接给出分流。AOI 超限保留电测合格字段，历史 NG2 仍按高风险处理。
        /// 核验失败走 NG1，保留已有电测证据，恢复后可重新扫码。
        /// </summary>
        /// <param name="entry">本轮 AOI 入口核验结果。</param>
        /// <returns>只有已提交入口计数的产品可以进入 AOI。</returns>
        public static NgJudgement ResolveAoiEntry(sqlite.EntryDecision entry)
        {
            if (entry == sqlite.EntryDecision.Allowed)
                return new NgJudgement { Risk = RiskLevel.None, Reason = "允许进入AOI" };
            if (entry == sqlite.EntryDecision.Unavailable)
                return NgFailureClassifier.Classify(new NgJudgementInput { PersistedFailureCode = NgFailureCodes.CheckFailed });
            string code = entry == sqlite.EntryDecision.Limit ? NgFailureCodes.AoiLimit
                : NgFailureCodes.RetestLimit;
            return NgFailureClassifier.Classify(new NgJudgementInput { PersistedFailureCode = code });
        }

        /// <summary>
        /// CHECK 出口一律尝试过程数据上传，NG1 不再跳过。
        /// 本轮边界由 SaveStandardElectricalProcessDataToMes 的“本轮最新尝试记录ID”保证：
        /// 本轮没有电测行时直接返回失败并写专用日志，不会误取历史行。
        /// </summary>
        /// <param name="protocol">CHECK 最终回包，保留参数以兼容现有调用点。</param>
        /// <param name="reachedAoiEntry">是否进入 AOI 入口，保留参数以兼容现有调用点。</param>
        /// <returns>恒为 true。</returns>
        public static bool ShouldUploadProcess(string protocol, bool reachedAoiEntry)
        {
            return true;
        }
    }
}
