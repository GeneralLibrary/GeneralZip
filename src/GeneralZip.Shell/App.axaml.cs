using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace GeneralZip.Shell;

public class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 启动流程由 UiFlow 驱动（注册表命令行 → 参数对话框 → 进度窗）；
            // OnExplicitShutdown：对话框关闭→进度窗切换期间应用不退出，流程结束显式 Shutdown
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var request = UiFlow.Request ?? throw new InvalidOperationException("missing launch request");
            _ = UiFlow.RunAsync(desktop, request);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
