using System;
using System.IO;
using Avalonia;
using GeneralZip.Shell.Core;

namespace GeneralZip.Shell;

internal static class Program
{
    /// <summary>App.OnFrameworkInitializationCompleted 消费的启动请求（Parse 在 UI 启动前完成）。</summary>
    internal static LaunchRequest? Request;

    [STAThread]
    public static void Main(string[] args)
    {
        // WinExe 无控制台：参数错误也要可见，落盘 crash.log 兜底未处理异常
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrashLog(e.ExceptionObject.ToString());

        Request = LaunchRequest.Parse(args);
        UiFlow.Request = Request;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex.ToString());
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions())
            .LogToTrace();

    private static void WriteCrashLog(string text)
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            File.WriteAllText(Path.Combine(dir, "shell-crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{text}");
        }
        catch
        {
            // 尽力而为
        }
    }
}
