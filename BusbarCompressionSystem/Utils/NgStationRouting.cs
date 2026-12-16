using SQLITEDATABASE;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>标准工位的分流约定。点检与双 Y 由各自的工艺入口处理。</summary>
    public static class NgStationRouting
    {
        /// <summary>机器人等待 CHECK1 时直接给出分流。AOI 超限保留电测合格字段，历史 NG2 仍按高风险处理。</summary>
        /// <param name="entry">本轮 AOI 入口核验结果。</param>
        /// <returns>沿用现有协议。数据库核验失败按 NG2 保守分流，避免误报 AOI 次数已满。</returns>
        public static NgJudgement ResolveAoiEntry(sqlite.EntryDecision entry)
        {
            if (entry == sqlite.EntryDecision.Allowed)
                return new NgJudgement { Risk = RiskLevel.None, Reason = "允许进入AOI" };
            if (entry == sqlite.EntryDecision.Unavailable)
                return new NgJudgement { Risk = RiskLevel.High, FailureCode = "CHECK_FAILED",
                    FailureName = "数据校验失败", Reason = "AOI次数读取失败" };
            string code = entry == sqlite.EntryDecision.Limit ? NgFailureCodes.AoiLimit
                : NgFailureCodes.RetestLimit;
            return NgFailureClassifier.Classify(new NgJudgementInput { PersistedFailureCode = code });
        }

        /// <summary>标准前检留底失败时未启动电测，原 NG1 路径只做本地追溯。</summary>
        /// <param name="protocol">CHECK 最终机器人回包。</param>
        /// <returns>需要执行正常过程上传与报工时为 true。</returns>
        public static bool ShouldReport(string protocol)
        {
            return protocol != NgRiskLevel.PhotoProtocol;
        }
    }
}
