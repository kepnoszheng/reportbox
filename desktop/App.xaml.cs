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

        // 预置数据源：--addsource="名称|类型|连接串"（部署时把连接先写进去，打开就能用）
        var addSrc = e.Args.FirstOrDefault(a => a.StartsWith("--addsource=", StringComparison.OrdinalIgnoreCase));
        if (addSrc != null)
        {
            var spec = addSrc["--addsource=".Length..].Trim('"');
            Task.Run(() => Environment.Exit(SelfTest.AddSource(spec)));
            return;
        }

        // 试一份字典文件能不能读：--dictfile="路径"
        var dictFile = e.Args.FirstOrDefault(a => a.StartsWith("--dictfile=", StringComparison.OrdinalIgnoreCase));
        if (dictFile != null)
        {
            var path = dictFile["--dictfile=".Length..].Trim('"');
            Task.Run(() => Environment.Exit(SelfTest.DictFile(path)));
            return;
        }

        // 拿字典试本地模型：--aidict="字典文本.txt"
        var aiDict = e.Args.FirstOrDefault(a => a.StartsWith("--aidict=", StringComparison.OrdinalIgnoreCase));
        if (aiDict != null)
        {
            var path = aiDict["--aidict=".Length..].Trim('"');
            Task.Run(() => Environment.Exit(SelfTest.DictAi(path)));
            return;
        }

        // 拿字典试"一句话 → SQL"：--askdict="字典文件|问题"
        var askDict = e.Args.FirstOrDefault(a => a.StartsWith("--askdict=", StringComparison.OrdinalIgnoreCase));
        if (askDict != null)
        {
            var spec = askDict["--askdict=".Length..].Trim('"');
            var bar = spec.LastIndexOf('|');
            var path = bar > 1 ? spec[..bar] : spec;
            var question = bar > 1 ? spec[(bar + 1)..] : "上个月超声报告医生的工作量";
            Task.Run(() => Environment.Exit(SelfTest.AskDict(path, question)));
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
