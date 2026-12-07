using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

public class AiAnswer
{
    public string Sql { get; set; } = "";
    public string Explain { get; set; } = "";
    public bool FromAi { get; set; }
    public List<string> Tables { get; set; } = new();

    /// <summary>从需求里认出来的参数（主要是日期区间），没认出来就别传，走模板默认值。</summary>
    public Dictionary<string, string?> Raw { get; set; } = new();
}

/// <summary>
/// 一句话 → SQL。走 OpenAI 兼容接口，DeepSeek / 豆包 / Kimi / 通义 / 本地 ollama 都能接。
/// 没配 key 时退回到"关键词匹配内置模板"，至少不会白屏。
/// </summary>
public class AiService
{
    // 本地模型（7B 在 CPU 上跑）第一次要加载权重，首问可能要两三分钟，所以给足超时
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(600) };

    public async Task<AiAnswer> AskAsync(string question, DataSourceDef src, SchemaReader reader,
        MappingProfile? profile, CancellationToken ct = default)
    {
        var answer = await AskCoreAsync(question, src, reader, profile, ct);

        // 最后一道体检：SQL 里残留了别的库的写法，就在说明里挑明，
        // 别让人复制到 PL/SQL Developer 里才发现 ORA 报错。
        var dialect = profile?.Provider ?? src.Provider;
        var foreign = SqlPortable.ForeignWords(answer.Sql ?? "", dialect);
        if (foreign.Count > 0)
            answer.Explain = $"⚠ 这条 SQL 里有 {DbProviders.Label(dialect)} 不认的写法：" +
                             $"{string.Join("、", foreign)}。多半是这份字段对照当初按别的库认的，" +
                             "重新导入一次字典（选对「这份字典是哪种库」）就会换成目标库的写法。\n" + answer.Explain;
        return answer;
    }

    private async Task<AiAnswer> AskCoreAsync(string question, DataSourceDef src, SchemaReader reader,
        MappingProfile? profile, CancellationToken ct = default)
    {
        var (schema, tables) = SchemaContext.Build(src, reader, profile, question);

        // 生成的 SQL 要拿去目标库跑，写法得按"这份映射是哪个库的"来，
        // 不能按当前连着的那个（经常是演示库 SQLite）。
        var dialect = profile?.Provider ?? src.Provider;
        var mismatch = !string.Equals(dialect, src.Provider, StringComparison.OrdinalIgnoreCase);

        // 先看内置模板能不能直接对上。对得上就用模板编译：
        // 表名、列名都来自字典识别结果，是确定的；让模型自由发挥反而会挑错表。
        var (tplCode, strong) = MatchTemplate(question);
        if (profile != null && strong)
        {
            var compiled = Compile(question, profile, tables, dialect);
            if (compiled != null)
            {
                if (mismatch) compiled.Explain += MismatchNote(dialect, src.Provider);
                return compiled;
            }
        }

        if (!AppEnv.Ai.Ready)
            return Fallback(question, profile, dialect, tables);

        var system = $"""
            你是医院 RIS（放射信息系统）的报表 SQL 工程师。根据用户的一句话需求，写一条只读 SQL。

            数据库类型：{DbProviders.Label(dialect)}
            {SchemaContext.DialectHint(dialect)}

            可用表结构（只给了相关表，字段名必须来自这里，不要臆造）：
            {schema}

            硬性要求：
            1. 只输出 SQL 本身，不要 markdown 代码块，不要解释。
            2. 只能是单条 SELECT（可用 WITH），绝不能有 INSERT/UPDATE/DELETE/DDL。
            3. 日期范围用命名参数 @date_from 和 @date_to，不要写死日期。
               （别用 @from —— FROM 是保留字，Oracle 里 :from 会报 ORA-01745）
            4. 结果列用中文别名，医生要直接看得懂。
            5. 比率类用 ROUND(..., 1)，别输出一长串小数。
            6. 表名只能用上面给出的表，一字不差照抄；不要自己换一张"看起来更对"的表。
               给了"已认好的字段"的，优先直接用那几列，别去猜别的列名。
            """;

        try
        {
            var content = await Chat(system, question, ct);
            var sql = SqlPortable.ToBindStyle(SqlPortable.NormalizeParamNames(CleanSql(content)), dialect);
            SqlSafety.Validate(sql);
            return new AiAnswer
            {
                Sql = sql,
                Explain = "AI 已根据需求生成 SQL，可直接试运行。" + (mismatch ? MismatchNote(dialect, src.Provider) : ""),
                FromAi = true,
                Tables = tables
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // AI 出错别把路堵死：退回模板匹配，并说清原因
            var fb = Fallback(question, profile, dialect, tables);
            fb.Explain = "AI 调用失败（" + Short(ex.Message) + "），先按内置模板生成，可在下方改 SQL。";
            return fb;
        }
    }

    /// <summary>对外暴露的通用调用：给「用模型读字典」这类任务复用。</summary>
    /// <param name="jsonMode">要求模型只吐 JSON（字典识别用）。生成 SQL 时不能开，否则会包一层 JSON 被安全校验打死。</param>
    public static Task<string> ChatTextAsync(string system, string user, CancellationToken ct = default,
        bool jsonMode = false)
        => Chat(system, user, ct, jsonMode);

    /// <summary>
    /// 后台预热：程序一打开就把本地模型加载进内存，并让它别 5 分钟就卸载。
    /// 不做这件事的话，用户第一次点"识别"要干等两三分钟，看着像卡死。
    /// 失败也不吭声——没配本地模型的人不该看到任何提示。
    /// </summary>
    public static async Task WarmUpAsync()
    {
        try
        {
            var s = AppEnv.Ai;
            if (!AiSettings.IsLocalUrl(s.BaseUrl)) return;

            await EnsureLocalServerAsync(s.BaseUrl, CancellationToken.None);

            var root = s.BaseUrl.TrimEnd('/');
            if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];

            var body = JsonSerializer.Serialize(new
            {
                model = s.Model,
                prompt = "1+1=",
                stream = false,
                keep_alive = "30m",
                options = new { num_predict = 1 }
            });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(root + "/api/generate", content);
        }
        catch { /* 预热失败不影响正常使用，真出错时正式调用会报出来 */ }
    }

    private static async Task<string> Chat(string system, string user, CancellationToken ct, bool jsonMode = false)
    {
        var s = AppEnv.Ai;
        await EnsureLocalServerAsync(s.BaseUrl, ct);

        object Body(bool json) => json
            ? new
            {
                model = s.Model,
                temperature = 0,
                max_tokens = 600,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user }
                }
            }
            : (object)new
            {
                model = s.Model,
                temperature = 0,
                // 生成 SQL 是逐字往外写，也要限个长度，免得跑飞了等一分钟
                max_tokens = 1200,
                messages = new object[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user }
                }
            };

        var body = Body(jsonMode);

        using var req = new HttpRequestMessage(HttpMethod.Post, s.BaseUrl.TrimEnd('/') + "/chat/completions");
        if (!string.IsNullOrWhiteSpace(s.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ApiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new BusinessException($"接口返回 {(int)resp.StatusCode}：{Short(text)}");

        using var doc = JsonDocument.Parse(text);
        var content = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();

        // 记一下用量：本地模型慢，出问题时得知道是"读得多"还是"写得多"
        try
        {
            if (doc.RootElement.TryGetProperty("usage", out var u))
            {
                var pin = u.TryGetProperty("prompt_tokens", out var p1) ? p1.GetInt32() : 0;
                var pout = u.TryGetProperty("completion_tokens", out var p2) ? p2.GetInt32() : 0;
                LastUsage = $"输入 {pin} / 输出 {pout} token";
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(content)) throw new BusinessException("模型返回了空内容");
        return content!;
    }

    /// <summary>最近一次调用的 token 用量，给日志和自检用。</summary>
    public static string LastUsage { get; private set; } = "";

    /// <summary>
    /// BaseUrl 指向本机 ollama 时，先看看服务在不在；不在就自己拉起来。
    ///
    /// 为什么不指望开机自启：ollama 的托盘程序不是每个机器都装、也可能被安全软件拦掉，
    /// 而实施人员不会去任务管理器里看"服务起没起"。这里自己兜住，最多等半分钟。
    /// </summary>
    private static async Task EnsureLocalServerAsync(string baseUrl, CancellationToken ct)
    {
        if (!AiSettings.IsLocalUrl(baseUrl)) return;
        if (await Ping(baseUrl, ct)) return;

        var exe = FindOllama();
        if (exe == null)
            throw new BusinessException(
                "本地模型服务没在运行，也没找到 ollama。\n" +
                "请在开始菜单里打开 Ollama，或者把「AI 设置」里的地址改成别的接口。");

        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("serve");

        // 模型目录可能被搬到了别的盘，得把环境变量一起带过去
        var models = Environment.GetEnvironmentVariable("OLLAMA_MODELS", EnvironmentVariableTarget.User)
                     ?? Environment.GetEnvironmentVariable("OLLAMA_MODELS");
        if (!string.IsNullOrWhiteSpace(models)) psi.Environment["OLLAMA_MODELS"] = models;

        try { System.Diagnostics.Process.Start(psi); }
        catch (Exception ex)
        {
            throw new BusinessException("本地模型服务没在运行，自动启动失败：" + Short(ex.Message));
        }

        // 等它把端口监听起来，最多 40 秒
        for (int i = 0; i < 80; i++)
        {
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct);
            if (await Ping(baseUrl, ct)) return;
        }

        throw new BusinessException("自动启动了 ollama，但 40 秒内没等到服务就绪（127.0.0.1 端口没通）。");
    }

    private static async Task<bool> Ping(string baseUrl, CancellationToken ct)
    {
        try
        {
            // 从 /v1/chat/completions 往上推一层拿 /api/version
            var root = baseUrl.TrimEnd('/');
            if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await Http.GetAsync(root + "/api/version", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static string? FindOllama()
    {
        var candidates = new[]
        {
            @"D:\Ollama\ollama.exe",
            @"C:\Program Files\Ollama\ollama.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Ollama\ollama.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Ollama\ollama.exe")
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // PATH 里的 ollama（可能是闪电版或 scoop 装的）
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var p = Path.Combine(dir.Trim(), "ollama.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    /// <summary>模型爱加 ```sql 包裹，剥掉；顺带去掉结尾分号。</summary>
    private static string CleanSql(string raw)
    {
        var s = raw.Trim();
        var m = Regex.Match(s, "```(?:sql|SQL)?\\s*([\\s\\S]*?)```");
        if (m.Success) s = m.Groups[1].Value.Trim();
        s = Regex.Replace(s, "^\\s*(SQL|sql)\\s*[:：]", "");
        // 模型常常先写一句"好的，下面是 SQL："，那句人话会让安全校验直接判死，
        // 看起来就像模型没干活。从第一个 SELECT / WITH 开始截。
        var start = Regex.Match(s, @"(?im)^\s*(select|with)\b");
        if (start.Success && start.Index > 0) s = s[start.Index..];
        s = s.TrimEnd().TrimEnd(';');
        return s;
    }

    private static string Short(string s) => s.Length <= 120 ? s : s[..120] + "…";

    /// <summary>没有 AI 时的兜底：按关键词挑一张内置模板，用当前库结构翻译成 SQL。</summary>
    private AiAnswer Fallback(string question, MappingProfile? profile, string provider, List<string> tables)
    {
        var (code, _) = MatchTemplate(question);
        var tpl = TemplateLibrary.All().First(t => t.Code == code);
        return BuildFromTemplate(question, profile, tpl, tables, "未配置 AI 接口，", provider);
    }

    /// <summary>
    /// 需求里有没有明确命中某个报表口径。命中了就按模板编译，不必让模型临场发挥。
    /// 第二个返回值是"有多确定"：只有默认兜底模板算不确定。
    /// </summary>
    private static (string Code, bool Strong) MatchTemplate(string question)
    {
        if (question.Contains("退改") || question.Contains("修改次数")) return ("tpl-modify-rank", true);
        if (question.Contains("超时")) return ("tpl-overtime-detail", true);
        if (question.Contains("急诊")) return ("tpl-emergency-tat", true);
        if (question.Contains("阳性率") && (question.Contains("设备") || question.Contains("机器"))) return ("tpl-modality-volume", true);
        if (question.Contains("科室") && (question.Contains("开单") || question.Contains("申请"))) return ("tpl-dept-volume", true);
        if (question.Contains("科室")) return ("tpl-dept-report", true);
        if (question.Contains("趋势") || question.Contains("每月") || question.Contains("按月")) return ("tpl-monthly-trend", true);
        if (question.Contains("每天") || question.Contains("每日") || question.Contains("按天")) return ("tpl-daily-volume", true);
        if (question.Contains("年龄")) return ("tpl-age-dist", true);
        if (question.Contains("审核")) return ("tpl-auditor-workload", true);
        if (question.Contains("工作量") || question.Contains("医生")) return ("tpl-doctor-workload", true);
        if (question.Contains("报告")) return ("tpl-report-detail", true);
        return ("tpl-report-detail", false);
    }

    /// <summary>
    /// 按模板编译出一条 SQL。缺个别列也照编——编译器会把缺的列留空，报表照样能出，
    /// 总比让模型自由发挥挑错表强。缺了什么会写在说明里。
    /// </summary>
    private static AiAnswer? Compile(string question, MappingProfile profile, List<string> tables, string provider)
    {
        var (code, _) = MatchTemplate(question);
        var tpl = TemplateLibrary.All().FirstOrDefault(t => t.Code == code);
        if (tpl == null) return null;

        // 连实体主表都没认出来的，编出来是空壳，交回给模型
        var hasTable = profile.Entities.Any(e => !string.IsNullOrWhiteSpace(e.Table));
        if (!hasTable) return null;

        return BuildFromTemplate(question, profile, tpl, tables, "按模板", provider);
    }

    private static AiAnswer BuildFromTemplate(string question, MappingProfile? profile,
        ReportTemplate tpl, List<string> tables, string prefix, string provider)
    {
        var missing = new List<string>();
        var sql = profile == null
            ? "-- 还没识别这个库的结构，请先点右上角「库结构」识别一次\n-- 下面是你现在库里的表：\n-- " +
              string.Join("\n-- ", tables)
            : SqlPortable.ToBindStyle(SemanticCompiler.Compile(tpl.SqlText, profile, missing), provider);

        var explain = missing.Count > 0
            ? $"匹配到模板「{tpl.Name}」，但这些字段还没对上：{string.Join("、", missing)}。" +
              "报表能出，缺的那几列会是空的。想补上就重新导入一次字典（会自动补，不用手填）。"
            : $"{prefix}「{tpl.Name}」生成。表名和列名来自数据字典识别结果，不是模型猜的。";
        explain += "\n要贴到 PL/SQL Developer 之类的地方跑，点「复制可执行 SQL」——它会把 :date_from / :date_to 换成 TO_DATE('...') 的日期。";

        // "4月的""上个月""今年"这类说法直接从需求里认，省得人再去点日期
        var raw = new Dictionary<string, string?>();
        var range = ParseRange(question);
        if (range.HasValue)
        {
            raw["date_from"] = range.Value.From.ToString("yyyy-MM-dd");
            raw["date_to"] = range.Value.To.ToString("yyyy-MM-dd");
            explain += $"（统计区间：{raw["date_from"]} ~ {raw["date_to"]}）";
        }

        return new AiAnswer { Sql = sql, Explain = explain, FromAi = false, Tables = tables, Raw = raw };
    }

    /// <summary>
    /// 映射是一个库的、当前连的却是另一个库（常见：守着一份 Oracle 字典，数据源还停在演示库）。
    /// 生成的 SQL 是目标库的写法，在这边试运行必然报"表不存在"。
    /// </summary>
    private static string MismatchNote(string dialect, string current) =>
        $"\n注意：这份 SQL 是 {DbProviders.Label(dialect)} 的写法（映射来自那份字典），" +
        $"而当前数据源是 {DbProviders.Label(current)}。" +
        "直接在这儿点「试运行」会报表不存在，先点「复制可执行 SQL」拿到目标库上跑。";

    /// <summary>把"2024年4月""上个月""今年""昨天"认成具体日期区间。</summary>
    private static (DateTime From, DateTime To)? ParseRange(string q)
    {
        var today = DateTime.Today;

        var m = Regex.Match(q, @"(\d{4})\s*年\s*(\d{1,2})\s*月");
        if (m.Success)
        {
            var y = int.Parse(m.Groups[1].Value);
            var mo = int.Parse(m.Groups[2].Value);
            if (mo is >= 1 and <= 12)
            {
                var f = new DateTime(y, mo, 1);
                return (f, f.AddMonths(1).AddDays(-1));
            }
        }

        // 只写"4月"，按今年算；今年还没到就按下一年
        m = Regex.Match(q, @"(?:^|[^\d])(\d{1,2})\s*月");
        if (m.Success)
        {
            var mo = int.Parse(m.Groups[1].Value);
            if (mo is >= 1 and <= 12)
            {
                var y = mo <= today.Month ? today.Year : today.Year - 1;
                var f = new DateTime(y, mo, 1);
                return (f, f.AddMonths(1).AddDays(-1));
            }
        }

        if (q.Contains("上个月") || q.Contains("上月"))
        {
            var f = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
            return (f, f.AddMonths(1).AddDays(-1));
        }
        if (q.Contains("这个月") || q.Contains("本月") || q.Contains("当月"))
        {
            var f = new DateTime(today.Year, today.Month, 1);
            return (f, f.AddMonths(1).AddDays(-1));
        }
        if (q.Contains("去年"))
        {
            var f = new DateTime(today.Year - 1, 1, 1);
            return (f, f.AddYears(1).AddDays(-1));
        }
        if (q.Contains("今年"))
            return (new DateTime(today.Year, 1, 1), today);
        if (q.Contains("昨天"))
            return (today.AddDays(-1), today.AddDays(-1));
        if (q.Contains("上个星期") || q.Contains("上周"))
            return (today.AddDays(-(int)today.DayOfWeek - 6), today.AddDays(-(int)today.DayOfWeek));

        return null;
    }
}
