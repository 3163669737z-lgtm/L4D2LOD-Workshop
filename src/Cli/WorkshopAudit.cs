using System;
using System.IO;
using System.Windows;
using LodStudio.Services;
using LodStudio.Views;

namespace LodStudio.Cli
{
    internal static class WorkshopAudit
    {
        internal static int Run(CommandLine cli)
        {
            string directory = cli.OutDir ?? Path.Combine(AppInfo.TempRoot, "ui-audit");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new WorkshopWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false
            };
            int exitCode = 0;
            window.Loaded += async (sender, args) =>
            {
                try
                {
                    UiCapture.CaptureWindow(window, Path.Combine(directory, "01-empty.png"));
                    if (window.CanGenerate) throw new InvalidOperationException("空队列可以生成");
                    if (cli.Paths.Count == 0) return;
                    window.ApplyCliPaths(cli.Paths);
                    await window.ScanAsync();
                    UiCapture.CaptureWindow(window, Path.Combine(directory, "02-plan.png"));
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                    UiCapture.CaptureWindow(window, Path.Combine(directory, "03-compact.png"));
                    if (!cli.HasFlag("run-copy")) return;
                    if (!window.CanGenerate) throw new InvalidOperationException("测试工程无可生成计划");
                    await window.GenerateAsync();
                    UiCapture.CaptureWindow(window, Path.Combine(directory, "04-result.png"));
                    if (window.LastOutcome?.Ok != true) throw new InvalidOperationException("生成验证失败");
                    Console.WriteLine("报告文件 " + window.LastOutcome.ReportPath);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    exitCode = 1;
                }
                finally { app.Shutdown(exitCode); }
            };
            return app.Run(window);
        }
    }
}
