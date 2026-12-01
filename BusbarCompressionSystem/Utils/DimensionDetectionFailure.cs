using System;

namespace BusbarCompressionSystem.Utils
{
    /// <summary>
    /// 标识圆心检测失败的复测条件，供 AOI 判断落盘图是否值得再次检测。
    /// 失败说明继续用于界面和诊断日志，复测条件不依赖说明文案。
    /// </summary>
    internal sealed class DimensionCircleDetectionException : Exception
    {
        /// <summary>获取当前失败是否允许使用落盘图复测。</summary>
        internal bool CanRetryFromSavedImage { get; }

        /// <summary>记录圆心检测失败原因及落盘图复测条件。</summary>
        /// <param name="message">供操作员和诊断日志使用的圆心检测失败说明。</param>
        /// <param name="canRetryFromSavedImage">图像检测正常执行但未找到圆时为 true。</param>
        internal DimensionCircleDetectionException(string message, bool canRetryFromSavedImage)
            : base(message)
        {
            CanRetryFromSavedImage = canRetryFromSavedImage;
        }
    }

    /// <summary>按尺寸测量失败类型决定 AOI 是否使用落盘图复测。</summary>
    internal static class DimensionDetectionFailure
    {
        /// <summary>
        /// 圆心检测使用明确的失败类型；既有直线测量继续识别原有找边失败提示。
        /// 工程配置、ROI 和算子异常保持首次失败结果。
        /// </summary>
        /// <param name="exception">尺寸测量异常，允许包含上层包装异常。</param>
        /// <returns>true 表示可使用落盘图再次找边。</returns>
        internal static bool CanRetryFromSavedImage(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is DimensionCircleDetectionException circleFailure)
                {
                    return circleFailure.CanRetryFromSavedImage;
                }
            }

            string message = exception?.ToString() ?? string.Empty;
            return message.Contains("边缘检测失败") || message.Contains("直线检测失败");
        }
    }
}
