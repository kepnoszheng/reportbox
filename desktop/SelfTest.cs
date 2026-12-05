using System.Text;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

/// <summary>
/// 命令行自检：ReportBox.exe --selftest
/// 不弹窗，把「建库 → 认结构 → 生成 SQL → 执行 → 起网页 → 抓页面」跑一遍，结果写到 selftest.log。
/// 拿去现场前先跑一次，能省很多"到客户那儿打不开"的尴尬。
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var log = new StringBuilder();
        void L(string s) => log.AppendLine(s);
        int code = 0;

        try
        {
            L($"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            L($"数据目录: {AppEnv.DataDir}");

            var store = new ReportStore(AppEnv.Config);
            var mappings = new MappingStore(AppEnv.Config);
            store.Init();
            mappings.Init();

            var src = store.DefaultSource();
            L($"数据源: {src.Name} / {src.Provider} / {src.MaskedConnection}");

            var schema = new SchemaReader();
            var profile = mappings.All().FirstOrDefault(p => p.SourceId == src.Id);
            if (profile == null)
            {
                profile = ProfileGuesser.Guess(src, schema, src.Name + " 库结构", "profile-" + src.Id);
                mappings.Save(profile);
                L("库结构: 自动识别完成");
            }
            foreach (var em in profile.Entities)
                L($"  {em.Entity} -> {em.QualifiedTable}（{em.Fields.Count} 个字段）");

            var ai = new AiService();
            var answer = await ai.AskAsync("这个月各医生的报告工作量", src, schema, profile);
            L($"生成: 来自AI={answer.FromAi}  说明={answer.Explain}");
            L("SQL:");
            L(answer.Sql);

            var exec = new ReportExecutor();
            var ps = new List<ReportParam>
            {
                new() { Name = "from", Label = "开始日期", Type = "date", Default = "-30" },
                new() { Name = "to", Label = "结束日期", Type = "date", Default = "today" }
            };
            var result = exec.Execute(src, answer.Sql, new Dictionary<string, string?>(), ps);
            L($"执行: {result.Rows.Count} 行 / {result.Columns.Count} 列 / {result.ElapsedMs} ms");
            if (result.Rows.Count > 0)
                L("首行: " + string.Join(" | ", result.Rows[0].Select(x => x?.ToString() ?? "")));

            var web = new ReportWebHost(store, exec);
            var url = web.Publish("自检报表", answer.Sql, src.Id, ps);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var html = await http.GetStringAsync(url);
            L($"网页: {url}  长度={html.Length}  含表格={html.Contains("<table>")}  含标题={html.Contains("自检报表")}");

            var csv = await http.GetStringAsync(url + "/csv");
            L($"导出: {csv.Length} 字节，首行={csv.Split('\n')[0].Trim()}");

            L("结果: 通过");
        }
        catch (Exception ex)
        {
            L("结果: 失败");
            L(ex.ToString());
            code = 1;
        }

        try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "selftest.log"), log.ToString()); } catch { }
        return code;
    }
}
