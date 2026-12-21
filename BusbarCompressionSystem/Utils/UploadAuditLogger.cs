using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// CHECK1 / CHECK2 / 点检的上传专用日志。
    /// 与现有操作日志、错误日志分开，按天写入“日志\上传记录\yyyy-MM-dd.log”。
    /// 设备线程只做入队（非阻塞、有界队列），独立后台线程负责写文件；
    /// 目录创建、文件写入、队列异常全部吞掉，任何失败都不影响生产流程。
    /// </summary>
    internal static class UploadAuditLogger
    {
        /// <summary>队列上限，防止磁盘异常时无界占用内存。</summary>
        private const int MaxQueueLength = 4096;

        private static readonly BlockingCollection<string> Queue =
            new BlockingCollection<string>(new ConcurrentQueue<string>(), MaxQueueLength);

        private static readonly Thread Writer;
        private static readonly object DirectoryLock = new object();

        static UploadAuditLogger()
        {
            Writer = new Thread(WriteLoop)
            {
                IsBackground = true,
                Name = "上传专用日志"
            };
            Writer.Start();
        }

        /// <summary>
        /// 追加一条上传审计记录。
        /// </summary>
        /// <param name="stage">CHECK1 / CHECK2 / 点检CHECK1 / 点检CHECK2 / IR点检。</param>
        /// <param name="sn">产品序列号。</param>
        /// <param name="woCode">工单号。</param>
        /// <param name="kind">本地落库 / MES过程上传 / 报工。</param>
        /// <param name="success">true 成功、false 失败、null 表示按设计跳过或未取得明确结果。</param>
        /// <param name="detail">失败原因、返回值或跳过说明。</param>
        /// <param name="resultText">本次 CHECK 的报文文案，用于记录长度。</param>
        /// <param name="aoiPoints">AOI 点位串（逗号分隔），用于记录点位数。</param>
        public static void Log(string stage, string sn, string woCode, string kind,
            bool? success, string detail, string resultText = null, string aoiPoints = null)
        {
            try
            {
                string line = string.Format(
                    "{0}|stage={1}|SN={2}|WO={3}|kind={4}|result={5}|detail={6}|msgLen={7}|aoiPoints={8}",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    Sanitize(stage),
                    Sanitize(sn),
                    Sanitize(woCode),
                    Sanitize(kind),
                    success.HasValue ? (success.Value ? "OK" : "FAIL") : "N/A",
                    Sanitize(detail),
                    resultText == null ? 0 : resultText.Length,
                    CountAoiPoints(aoiPoints));

                Queue.TryAdd(line);
            }
            catch { }
        }

        /// <summary>AOI 点位串中的点位个数；空串返回 0。</summary>
        private static int CountAoiPoints(string aoiPoints)
        {
            if (string.IsNullOrWhiteSpace(aoiPoints)) return 0;
            int count = 0;
            foreach (string point in aoiPoints.Split(','))
            {
                if (!string.IsNullOrWhiteSpace(point)) count++;
            }
            return count;
        }

        /// <summary>去掉会破坏竖线分隔结构的字符。</summary>
        private static string Sanitize(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Replace("\r", " ").Replace("\n", " ").Replace("|", "/");
        }

        /// <summary>后台落盘线程；按当前日期分文件，UTF-8 追加。</summary>
        private static void WriteLoop()
        {
            foreach (string line in Queue.GetConsumingEnumerable())
            {
                try
                {
                    string directory = Path.Combine(Environment.CurrentDirectory, "日志", "上传记录");
                    lock (DirectoryLock)
                    {
                        if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                    }
                    string path = Path.Combine(directory,
                        DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                    File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }
    }
}
