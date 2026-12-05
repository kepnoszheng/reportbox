using System.Windows;

namespace ReportApp;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // 只测一条连接串：--testconn="Oracle|User Id=..;Password=..;Data Source=host:1521/svc"
        var testConn = e.Args.FirstOrDefault(a => a.StartsWith("--testconn=", StringComparison.OrdinalIgnoreCase));
        if (testConn != null)
        {
            var spec = testConn["--testconn=".Length..].Trim('"');
            // 命令行模式没有窗口，Shutdown() 关不掉消息循环，直接 Exit 才干净
            Task.Run(() => Environment.Exit(SelfTest.Conn(spec)));
            return;
        }

        // 自检模式：不弹窗，跑完自己退出（现场验收和自动化测试用）
        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            Task.Run(async () =>
            {
                var code = await SelfTest.RunAsync();
                Environment.Exit(code);
            });
            return;
        }

        base.OnStartup(e);
        new MainWindow().Show();
    }
}
