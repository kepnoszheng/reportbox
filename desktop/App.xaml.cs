using System.Windows;

namespace ReportApp;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // 自检模式：不弹窗，跑完自己退出（现场验收和自动化测试用）
        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Task.Run(async () =>
            {
                var code = await SelfTest.RunAsync();
                Shutdown(code);
            });
            return;
        }

        base.OnStartup(e);
        new MainWindow().Show();
    }
}
