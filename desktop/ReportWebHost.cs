using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

/// <summary>
/// 内置的本地网页服务：exe 自带的，不用另装 IIS，也不占固定端口。
/// 医生要看报表时点一下"在浏览器打开"，就到这里渲染成网页。
/// </summary>
public class ReportWebHost
{
    private WebApplication? _app;
    private readonly ReportStore _store;
    private readonly ReportExecutor _exec;
    private readonly ConcurrentDictionary<string, Published> _published = new();

    public int Port { get; private set; }

    private class Published
    {
        public string Id = "";
        public string Name = "";
        public string Sql = "";
        public int SourceId;
        public List<ReportParam> Params = new();
    }

    public ReportWebHost(ReportStore store, ReportExecutor exec)
    {
        _store = store;
        _exec = exec;
    }

    public bool Running => _app != null;

    public void EnsureStarted()
    {
        if (_app != null) return;

        for (int attempt = 0; attempt < 3 && _app == null; attempt++)
        {
            var port = FreePort();
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
                builder.Logging.ClearProviders();

                var app = builder.Build();
                app.MapGet("/", () => Results.Content(IndexHtml(), "text/html; charset=utf-8"));
                app.MapGet("/r/{id}", (string id, HttpRequest req) => Results.Content(ReportHtml(id, req), "text/html; charset=utf-8"));
                app.MapGet("/r/{id}/csv", (string id, HttpRequest req) => CsvResult(id, req));
                app.Start();

                Port = port;
                _app = app;
            }
            catch
            {
                try { _app?.StopAsync().Wait(1000); } catch { }
                _app = null;
            }
        }

        if (_app == null) throw new BusinessException("本地网页服务启动失败，可能被安全软件拦了。");
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>把当前 SQL 发布成一个网页，返回可直接打开的地址。</summary>
    public string Publish(string name, string sql, int sourceId, List<ReportParam> ps)
    {
        EnsureStarted();
        var id = Guid.NewGuid().ToString("N")[..10];
        _published[id] = new Published { Id = id, Name = name, Sql = sql, SourceId = sourceId, Params = ps };
        return $"http://127.0.0.1:{Port}/r/{id}";
    }

    public string Url => $"http://127.0.0.1:{Port}";

    // ---------------- 渲染 ----------------

    private (string Sql, int SourceId, string Name, List<ReportParam> Params)? Find(string id)
    {
        if (_published.TryGetValue(id, out var p)) return (p.Sql, p.SourceId, p.Name, p.Params);

        // 也可能是已保存的报表，用 code 或 id 访问
        var def = _store.Get(id) ?? _store.Reports().FirstOrDefault(r => r.Id.ToString() == id);
        if (def == null) return null;
        return (def.SqlText, def.SourceId, def.Name, _store.Params(def));
    }

    private object CsvResult(string id, HttpRequest req)
    {
        var hit = Find(id);
        if (hit == null) return Results.NotFound();

        try
        {
            var src = _store.GetSource(hit.Value.SourceId) ?? _store.DefaultSource();
            var r = _exec.Execute(src, hit.Value.Sql, Query(req), hit.Value.Params);
            var bytes = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(_exec.ToCsv(r))).ToArray();
            return Results.File(bytes, "text/csv", $"{hit.Value.Name}_{DateTime.Now:yyyyMMddHHmm}.csv");
        }
        catch (Exception ex)
        {
            return Results.Content("<pre>导出失败：" + WebUtility.HtmlEncode(ex.Message) + "</pre>", "text/html; charset=utf-8");
        }
    }

    private static Dictionary<string, string?> Query(HttpRequest req)
    {
        var d = new Dictionary<string, string?>();
        foreach (var kv in req.Query)
            if (!kv.Key.StartsWith("__")) d[kv.Key] = kv.Value.ToString();
        return d;
    }

    private string ReportHtml(string id, HttpRequest req)
    {
        var hit = Find(id);
        if (hit == null) return Shell("报表不存在", "<p class='muted'>这个链接已失效，回程序里重新点一次「在浏览器打开」。</p>");

        var (sql, sourceId, name, ps) = hit.Value;
        var src = _store.GetSource(sourceId) ?? _store.DefaultSource();

        var sb = new StringBuilder();
        sb.Append("<div class='bar'><form method='get'>");
        foreach (var p in ps)
        {
            var cur = req.Query.ContainsKey(p.Name) ? req.Query[p.Name].ToString() : (SqlSafety.ResolveDefault(p.Default) ?? "");
            sb.Append("<label>").Append(WebUtility.HtmlEncode(p.Label.Length > 0 ? p.Label : p.Name)).Append("</label>");
            sb.Append("<input type='").Append(p.Type == "date" ? "date" : "text")
              .Append("' name='").Append(WebUtility.HtmlEncode(p.Name))
              .Append("' value='").Append(WebUtility.HtmlEncode(cur)).Append("' />");
        }
        sb.Append("<button type='submit' class='btn'>查询</button>");
        sb.Append("<a class='btn ghost' href='/r/").Append(id).Append("/csv?").Append(req.QueryString.Value?.TrimStart('?')).Append("'>导出 Excel(CSV)</a>");
        sb.Append("</form></div>");

        try
        {
            var r = _exec.Execute(src, sql, Query(req), ps);
            sb.Append("<div class='meta'>共 ").Append(r.Rows.Count).Append(" 行 · ")
              .Append(r.ElapsedMs).Append(" ms")
              .Append(r.Truncated ? "（已截断至 5000 行）" : "").Append("</div>");
            sb.Append("<div class='wrap'><table><thead><tr>");
            foreach (var c in r.Columns)
                sb.Append("<th>").Append(WebUtility.HtmlEncode(c)).Append("</th>");
            sb.Append("</tr></thead><tbody>");
            foreach (var row in r.Rows)
            {
                sb.Append("<tr>");
                foreach (var cell in row)
                    sb.Append("<td>").Append(WebUtility.HtmlEncode(cell?.ToString() ?? "")).Append("</td>");
                sb.Append("</tr>");
            }
            sb.Append("</tbody></table></div>");
        }
        catch (Exception ex)
        {
            sb.Append("<div class='err'>查询失败：").Append(WebUtility.HtmlEncode(ex.Message)).Append("</div>");
        }

        sb.Append("<details class='sql'><summary>看这条报表的 SQL</summary><pre>")
          .Append(WebUtility.HtmlEncode(sql)).Append("</pre></details>");

        return Shell(name, sb.ToString());
    }

    private string IndexHtml()
    {
        var sb = new StringBuilder("<h2>报表</h2><div class='list'>");
        foreach (var r in _store.Reports())
            sb.Append("<a class='item' href='/r/").Append(r.Id).Append("'><b>")
              .Append(WebUtility.HtmlEncode(r.Name)).Append("</b><span>")
              .Append(WebUtility.HtmlEncode(r.Category)).Append("</span></a>");
        sb.Append("</div>");
        return Shell("报表目录", sb.ToString());
    }

    private static string Shell(string title, string body) => """
        <!DOCTYPE html>
        <html lang="zh-CN"><head><meta charset="utf-8" />
        <meta name="viewport" content="width=device-width,initial-scale=1" />
        <title>TITLE · ReportBox</title>
        <style>
          * { box-sizing: border-box; }
          body { margin:0; font-family:-apple-system,"Segoe UI","Microsoft YaHei",sans-serif;
                 background:#F6F8FB; color:#1E293B; font-size:13.5px; }
          header { background:#0F172A; color:#fff; padding:14px 22px; }
          header b { font-size:15px; }
          header span { color:#94A3B8; font-size:11.5px; margin-left:8px; }
          main { padding:18px 22px 40px; }
          h1 { font-size:17px; margin:0 0 14px; }
          .bar { background:#fff; border:1px solid #E5E9F0; border-radius:10px; padding:12px 14px; margin-bottom:12px;
                 display:flex; gap:10px; align-items:center; flex-wrap:wrap; }
          .bar label { font-size:12px; color:#64748B; }
          .bar input { padding:6px 9px; border:1px solid #E5E9F0; border-radius:6px; font-size:13px; }
          .btn { background:#2563EB; color:#fff; border:none; border-radius:6px; padding:7px 14px;
                 font-size:13px; cursor:pointer; text-decoration:none; display:inline-block; }
          .btn.ghost { background:#fff; color:#475569; border:1px solid #E5E9F0; }
          .meta { color:#64748B; font-size:12px; margin-bottom:8px; }
          .wrap { background:#fff; border:1px solid #E5E9F0; border-radius:10px; overflow:auto; max-height:70vh; }
          table { border-collapse:collapse; width:100%; font-size:13px; }
          th { position:sticky; top:0; background:#F8FAFC; text-align:left; padding:9px 12px;
               border-bottom:1px solid #E5E9F0; font-weight:600; color:#475569; white-space:nowrap; }
          td { padding:8px 12px; border-bottom:1px solid #F1F5F9; white-space:nowrap; }
          tbody tr:hover { background:#F8FAFC; }
          .err { background:#FEF2F2; border:1px solid #FECACA; color:#B91C1C;
                 padding:10px 14px; border-radius:8px; margin-bottom:12px; }
          .muted { color:#64748B; }
          .sql { margin-top:14px; }
          .sql summary { color:#64748B; font-size:12px; cursor:pointer; }
          .sql pre { background:#0F172A; color:#E2E8F0; padding:14px; border-radius:8px;
                     font-size:12px; overflow:auto; white-space:pre-wrap; }
          .list { display:grid; grid-template-columns:repeat(auto-fill,minmax(240px,1fr)); gap:12px; }
          .item { background:#fff; border:1px solid #E5E9F0; border-radius:10px; padding:14px;
                  text-decoration:none; color:inherit; display:flex; flex-direction:column; gap:6px; }
          .item:hover { border-color:#2563EB; }
          .item span { color:#94A3B8; font-size:11.5px; }
        </style></head>
        <body>
        <header><b>ReportBox</b><span>本地报表查看</span></header>
        <main><h1>TITLE</h1>BODY</main>
        </body></html>
        """
        .Replace("TITLE", WebUtility.HtmlEncode(title))
        .Replace("BODY", body);
}
