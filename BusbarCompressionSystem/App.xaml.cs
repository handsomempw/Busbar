/*
 * WPF应用程序入口
 *
 * 这是WPF程序的启动文件，负责：
 * 1. 程序启动时的初始化工作
 * 2. 全局异常处理，防止程序崩溃时丢失数据
 * 3. 错误信息记录到日志文件
 *
 * 核心功能：捕获程序运行中的异常，显示友好的错误提示，并记录详细信息到日志
 */

using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using BusbarCompressionSystem.Utils;

namespace BusbarCompressionSystem
{
    /// <summary>
    /// App.xaml 的交互逻辑
    /// </summary>
    public partial class App : Application
    {
        /// <summary>
        /// 应用程序启动时先读取双Y部署配置，再创建对应主窗口。
        /// 双Y部署直接进入纯电测窗口，标准部署进入包含 AOI、HALCON 和相机控件的主窗口。
        /// </summary>
        /// <param name="e">应用程序启动参数，当前窗口选型不依赖命令行参数。</param>
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 注册全局异常处理器，防止应用程序闪退
            this.DispatcherUnhandledException += App_DispatcherUnhandledException;
            // 非 UI 线程异常与后台任务未观察异常只做落盘取证：
            // .NET Framework 下 AppDomain.UnhandledException 不能阻止进程终止，但能留下工具、线程与堆栈证据。
            AppDomain.CurrentDomain.UnhandledException += AppDomain_UnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

            Window startupWindow = DualYDeploymentBootstrap.ShouldUseDualYWindow()
                ? (Window)new DualYMainWindow()
                : new MainWindow();
            MainWindow = startupWindow;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            startupWindow.Show();
        }

        /// <summary>
        /// 全局异常处理器 - 防止应用程序闪退
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">异常事件参数</param>
        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                // 使用现有的错误日志系统记录异常
                LogExceptionToExistingSystem(e.Exception, "UI线程");

                // 显示简洁的错误消息（符合用户偏好的简洁显示原则）
                MessageBox.Show($"操作未完成，当前配置与在线配方保持不变。\n原因：{e.Exception.Message}\n\n详情已记录到错误日志",
                               "系统异常",
                               MessageBoxButton.OK,
                               MessageBoxImage.Warning);

                // 标记异常已处理，防止应用程序崩溃
                e.Handled = true;
            }
            catch (Exception ex)
            {
                // 如果异常处理本身出错，记录到Windows事件日志
                System.Diagnostics.EventLog.WriteEntry("BusbarCompressionSystem",
                    $"全局异常处理器失败: {ex.Message}",
                    System.Diagnostics.EventLogEntryType.Error);
            }
        }

        /// <summary>非 UI 线程未捕获异常：只记录日志，不阻止 .NET Framework 终止进程。</summary>
        private void AppDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            LogExceptionToExistingSystem(e.ExceptionObject as Exception, "非UI线程未处理异常", e.IsTerminating);
        }

        /// <summary>后台任务未观察异常：记录日志并标记为已观察，避免终结器阶段再抛。</summary>
        private void TaskScheduler_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            LogExceptionToExistingSystem(e.Exception, "后台任务未观察异常", false);
            e.SetObserved();
        }

        /// <summary>
        /// 使用现有日志系统记录异常信息，并同步写入交互治理结构化日志，便于按阶段定位。
        /// </summary>
        /// <param name="exception">异常对象</param>
        /// <param name="stage">异常阶段，如 UI线程、非UI线程、后台任务</param>
        /// <param name="isTerminating">是否导致进程终止</param>
        private void LogExceptionToExistingSystem(Exception exception, string stage = "UI线程", bool isTerminating = false)
        {
            try
            {
                if (exception == null)
                {
                    return;
                }

                int threadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
                string errorContent = $"全局异常捕获[{stage}] Terminating={isTerminating} Thread={threadId} - {exception.GetType().Name}: {exception.Message}";

                // 使用现有的错误日志目录结构：日志\错误\yyyyMMdd.txt
                string filename = $"{Environment.CurrentDirectory}\\日志\\错误\\{DateTime.Now.ToString("yyyyMMdd")}.txt";
                string dir = Path.GetDirectoryName(filename);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // 构建详细日志内容（保持现有格式）
                string logContent = $"[{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.FFF")}]{errorContent}\n" +
                                  $"堆栈跟踪: {exception.StackTrace}\n" +
                                  $"内部异常: {exception.InnerException?.Message ?? "无"}\n" +
                                  $"{"".PadRight(80, '-')}\n";

                using (StreamWriter sw = new StreamWriter(filename, true))
                {
                    sw.WriteLine(logContent);
                }

                string interactionDir = Path.Combine(Environment.CurrentDirectory, "日志", "交互治理");
                Directory.CreateDirectory(interactionDir);
                File.AppendAllText(Path.Combine(interactionDir, $"{DateTime.Now:yyyyMMdd}.txt"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}][类别=EXCEPTION][动作=GLOBAL][阶段={stage}]"
                    + $"[Terminating={isTerminating}][Thread={threadId}][异常={exception.GetType().Name}: {exception.Message}]"
                    + $"[堆栈={exception.StackTrace}]{Environment.NewLine}", Encoding.UTF8);
            }
            catch
            {
                // 如果日志记录失败，忽略错误（避免递归异常）
            }
        }
    }
}
