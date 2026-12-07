using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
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
    /// <summary>
    /// 试一份字典文件（txt / csv / docx / xlsx）：ReportBox.exe --dictfile="路径"
    /// 只走抽取 + 解析，不连库不调模型，用来确认"这个文件能不能读"。
    /// </summary>
    public static int DictFile(string path)
    {
        var log = new StringBuilder();
        log.AppendLine($"文件: {path} ({new FileInfo(path).Length / 1024} KB)");
        try
        {
            string text;
            if (OfficeDictText.CanRead(path))
            {
                text = OfficeDictText.Extract(path);
                log.AppendLine($"抽取: {text.Length} 字 / {text.Split('\n').Count(l => l.Trim().Length > 0)} 行");
            }
            else if (Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".csv")
            {
                text = File.ReadAllText(path, Encoding.UTF8);
                log.AppendLine($"读取: {text.Length} 字");
            }
            else
            {
                // 其余一律走"看文件头"的统一入口：.doc 可能是 RTF / HTML / 真二进制
                DictFileText.Sniff(path, out var why);
                text = DictFileText.Extract(path, out var kind);
                log.AppendLine($"识别: {why} → {kind}；抽出 {text.Length} 字 / {text.Split('\n').Count(l => l.Trim().Length > 0)} 行");
            }

            var res = DictParser.ParseDetailed(text);
            log.AppendLine($"表: {res.Tables.Count} 张 / 字段: {res.ColumnCount} 个 / 识别到表头={res.HeaderFound}");
            foreach (var t in res.Tables)
            {
                log.AppendLine($"  {t.Name}" + (t.Comment.Length > 0 ? $"（{t.Comment}）" : "") +  $" {t.Columns.Count} 字段");
                foreach (var c in t.Columns.Take(4))
                    log.AppendLine($"      {c.Name} {c.Type}" + (c.Comment.Length > 0 ? $"  // {c.Comment}" : ""));
            }
            foreach (var w in res.Warnings) log.AppendLine("  提醒: " + w);

            // 另存一份完整清单，排查"表被合了、字段串了"这种问题用
            var full = new StringBuilder();
            foreach (var t in res.Tables)
            {
                full.AppendLine($"## {t.Name}（{t.Comment}）{t.Columns.Count} 字段");
                foreach (var c in t.Columns)
                    full.AppendLine($"   {c.Name}\t{c.Type}\t{c.Comment}");
            }
            try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "dictfile-full.txt"), full.ToString()); } catch { }
        }
        catch (Exception ex)
        {
            log.AppendLine("失败: " + ex.Message);
        }

        try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "dictfile.log"), log.ToString()); } catch { }
        return 0;
    }

    /// <summary>
    /// 拿一份数据字典试本地模型：ReportBox.exe --aidict="字典文本.txt"
    /// 走的是和界面里「导入字典 → 模型识别」完全一样的那条路，只是不弹窗。
    /// </summary>
    /// <summary>
    /// 拿字典试整条链路：一句话 → 给模型看的表结构 → 生成的 SQL。
    /// ReportBox.exe --askdict="字典文件|上个月超声报告医生的工作量"
    /// </summary>
    public static int AskDict(string path, string question)
    {
        var log = new StringBuilder();
        try
        {
            var text = Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase)
                ? File.ReadAllText(path, Encoding.UTF8)
                : DictFileText.Extract(path, out var kind);
            var parsed = DictParser.ParseDetailed(text);
            var src = new DataSourceDef { Provider = DbProviders.Oracle, Name = "字典测试" };
            var reader = new DictSchemaReader(parsed.Tables);
            var rule = ProfileGuesser.Guess(src, reader, "AI 字典测试", "ai-dict");

            var (ctx, tables) = SchemaContext.Build(src, reader, rule, question);
            log.AppendLine($"问题: {question}");

            // 模拟"旧映射"：把 2.8.1 之前那份缺阳性标记的映射还原出来，看能不能自己补回去
            var stale = ProfileGuesser.Guess(src, reader, "旧映射", "ai-dict");
            foreach (var em in stale.Entities) em.Fields.Remove("positive_flag");
            var (before, _) = stale.Progress();
            var repaired = ProfileRepair.TopUp(stale,
                new SchemaDict { Name = "测试", Tables = parsed.Tables }, src);
            var (after, _) = stale.Progress();
            log.AppendLine($"旧映射修复: 补前 {before}/34，补后 {after}/34，有改动={repaired}");

            // 模板能不能直接编译出完整 SQL（缺哪个字段一眼看到）
            foreach (var em in rule.Entities.Where(e => !string.IsNullOrWhiteSpace(e.Table)))
                log.AppendLine($"识别: {em.Entity} -> {em.Table} | " +
                               string.Join(", ", em.Fields.Select(kv => kv.Key + "=" + kv.Value.Replace("{{t}}.", ""))));
            var miss = new List<string>();
            var tplSql = SemanticCompiler.Compile(
                TemplateLibrary.All().First(x => x.Code == "tpl-doctor-workload").SqlText, rule, miss);
            log.AppendLine($"模板编译缺失字段: {(miss.Count == 0 ? "无" : string.Join("、", miss))}");
            if (miss.Count == 0) { log.AppendLine("— 模板编译的 SQL —"); log.AppendLine(tplSql); }

            log.AppendLine($"给模型的表: {string.Join("、", tables)}");
            log.AppendLine("— 提示词里的库结构 —");
            log.AppendLine(ctx);
            log.AppendLine($"长度: {ctx.Length} 字");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            // 故意用一个连不上的库：模拟"库在家写 SQL、医院内网连不上"的场景，
            // 表结构应该完全由保存的字典兜住。
            var offline = new DataSourceDef
            {
                Provider = DbProviders.Oracle,
                Name = "断网的库",
                ConnectionString = "User Id=x;Password=x;Data Source=127.0.0.1:1/none"
            };
            var chained = new FallbackSchemaReader(new SchemaReader(),
                new SchemaDict { Name = "测试", Tables = parsed.Tables });
            var offlineTables = chained.Tables(offline);
            log.AppendLine($"断网时能从字典拿到表: {offlineTables.Count} 张" +
                           (offlineTables.Count > 0 ? $"（如 {offlineTables[0].Name}）" : ""));

            var answer = new AiService().AskAsync(question, offline, chained, rule).GetAwaiter().GetResult();
            sw.Stop();
            log.AppendLine($"生成: 来自AI={answer.FromAi} 用时={sw.Elapsed.TotalSeconds:F1}秒 ({AiService.LastUsage})");
            log.AppendLine("— SQL —");
            log.AppendLine(answer.Sql);

            // 界面上「复制可执行 SQL」走的就是这一段
            var vals = answer.Raw ?? new Dictionary<string, string?>();
            log.AppendLine("— 复制出去的可执行 SQL（Oracle）—");
            log.AppendLine(SqlPortable.ToRunnable(answer.Sql, DbProviders.Oracle, vals));
        }
        catch (Exception ex)
        {
            log.AppendLine("失败: " + ex);
        }

        try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "askdict.log"), log.ToString()); } catch { }
        return 0;
    }

    public static int DictAi(string path)
    {
        var log = new StringBuilder();
        try
        {
            // .txt 直接读；.doc/.docx/.xlsx 之类先走字典抽取，跟界面上导入是同一条路
            var text = Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase)
                ? File.ReadAllText(path, Encoding.UTF8)
                : DictFileText.Extract(path, out var kind);
            var parsed = DictParser.ParseDetailed(text);
            log.AppendLine($"字典: {parsed.Tables.Count} 张表 / {parsed.ColumnCount} 个字段");
            foreach (var w in parsed.Warnings) log.AppendLine("  提醒: " + w);

            var src = new DataSourceDef { Provider = DbProviders.Oracle, Name = "字典测试" };
            var reader = new DictSchemaReader(parsed.Tables);
            var rule = ProfileGuesser.Guess(src, reader, "AI 字典测试", "ai-dict");
            var (rm, rt) = rule.Progress();
            log.AppendLine($"规则识别: {rm}/{rt}");
            log.AppendLine($"AI 配置: {AppEnv.Ai.BaseUrl} / {AppEnv.Ai.Model} / 就绪={AppEnv.Ai.Ready}");
            log.AppendLine($"候选表: {string.Join("、", DictAiMapper.PickTables(parsed.Tables).Select(t => t.Name))}");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ai = DictAiMapper.MapAsync(src, parsed.Tables, rule).GetAwaiter().GetResult();
            sw.Stop();

            log.AppendLine($"模型返回: {sw.Elapsed.TotalSeconds:F1} 秒，走的是模型={ai.FromAi}" +
                           (AiService.LastUsage.Length > 0 ? $"（{AiService.LastUsage}）" : ""));
            foreach (var n in ai.Notes) log.AppendLine("  · " + n);

            var profile = ai.Profile ?? rule;
            var (m, t) = profile.Progress();
            log.AppendLine($"最终映射: {m}/{t}");
            foreach (var e in profile.Entities.Where(x => !string.IsNullOrWhiteSpace(x.Table)))
                log.AppendLine($"  {e.Entity} -> {e.Table}: " +
                               string.Join(", ", e.Fields.Select(kv => kv.Key + "=" + kv.Value.Replace("{{t}}.", ""))));

            var sql = SemanticCompiler.Compile(
                TemplateLibrary.All().First(x => x.Code == "tpl-doctor-workload").SqlText, profile, new List<string>());
            log.AppendLine("编译出的 SQL:");
            log.AppendLine(sql);
        }
        catch (Exception ex)
        {
            log.AppendLine("失败: " + ex.Message);
        }

        try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "aidict.log"), log.ToString()); } catch { }
        return 0;
    }

    /// <summary>
    /// 只测一条连接串通不通：ReportBox.exe --testconn="Oracle|User Id=..;Password=..;Data Source=host:1521/svc"
    /// 现场排查"连不上"时先跑这个，能省掉一半扯皮。
    /// </summary>
    public static int Conn(string spec)
    {
        var log = new StringBuilder();
        int code = 0;
        try
        {
            var i = spec.IndexOf('|');
            if (i <= 0) throw new BusinessException("格式应为 --testconn=\"类型|连接串\"");

            var provider = spec[..i].Trim();
            var rest = spec[(i + 1)..].Trim();
            // 可选：类型|连接串|开始日期|结束日期，现场想验证某段时间的数据时用
            var seg = rest.Split('|');
            var conn = seg[0].Trim();
            var raw = new Dictionary<string, string?>();
            if (seg.Length >= 3) raw["date_from"] = seg[1].Trim();
            if (seg.Length >= 4) raw["date_to"] = seg[2].Trim();
            var store = new ReportStore(AppEnv.Config);
            var src = new DataSourceDef { Name = "临时测试", Provider = provider, ConnectionString = conn };

            log.AppendLine($"类型: {DbProviders.Label(provider)}");
            log.AppendLine($"连接: {src.MaskedConnection}");

            var r = store.TestSource(src);
            log.AppendLine((r.Ok ? "结果: 通  " : "结果: 不通  ") + r.Message);
            if (r.Ok)
            {
                var reader = new SchemaReader();
                var tables = reader.Tables(src);
                log.AppendLine($"表数量: {tables.Count}");
                foreach (var t in tables.Take(15))
                {
                    var cols = reader.Columns(src, t.Name);
                    log.AppendLine($"  {t.Name}（{cols.Count} 列：" + string.Join(", ", cols.Take(10)) + "）");
                }

                // 连上只是第一步，能不能出报表才是现场真正关心的
                var profile = ProfileGuesser.Guess(src, reader, src.Name + " 库结构", "conn-test");
                var entities = profile.Entities.Where(e => !string.IsNullOrWhiteSpace(e.Table))
                    .Select(e => LogicalModel.Get(e.Entity)?.Label + " -> " + e.QualifiedTable + $"（{e.Fields.Count} 字段）");
                log.AppendLine("识别: " + string.Join("，", entities));

                var tpl = TemplateLibrary.All().First(t => t.Code == "tpl-doctor-workload");
                var missing = new List<string>();
                var sql = SemanticCompiler.Compile(tpl.SqlText, profile, missing);
                if (missing.Count > 0) log.AppendLine("缺少标准字段: " + string.Join("，", missing));
                log.AppendLine("试跑模板: " + tpl.Name);
                log.AppendLine(sql);

                var res = new ReportExecutor().Execute(src, sql, raw, tpl.Params);
                if (res.Rows.Count == 0 && raw.Count == 0)
                {
                    // 默认范围是"本月"，演示库/历史库常常没数据 —— 按全时段再跑一次，
                    // 目的是证明"这个库确实能出报表"，而不是"这个月没病人"
                    log.AppendLine("  （本月范围无数据，按全时段重跑）");
                    res = new ReportExecutor().Execute(src, sql,
                        new Dictionary<string, string?> { ["date_from"] = "1900-01-01", ["date_to"] = "2200-12-31" }, tpl.Params);
                }
                log.AppendLine($"执行: {res.Rows.Count} 行 / {res.Columns.Count} 列 / {res.ElapsedMs} ms");
                foreach (var row in res.Rows.Take(5))
                    log.AppendLine("  " + string.Join(" | ", row.Select(x => x?.ToString() ?? "")));
                if (res.Rows.Count == 0) log.AppendLine("  （0 行不代表失败，可能是时间范围内确实没数据）");
            }
            code = r.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            log.AppendLine("结果: 出错");
            log.AppendLine(ex.ToString());
            code = 1;
        }

        try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "testconn.log"), log.ToString()); } catch { }
        return code;
    }

    /// <summary>
    /// 预置一个数据源并顺手识别库结构：--addsource="医院 RIS 库|Oracle|User Id=..;..."
    /// 给客户部署时可以把连接先写进去，打开就能用，不用现场点"＋"再填一遍。
    /// </summary>
    public static int AddSource(string spec)
    {
        var log = new StringBuilder();
        int code = 0;
        try
        {
            var seg = spec.Split('|');
            if (seg.Length < 3) throw new BusinessException("格式应为 --addsource=\"名称|类型|连接串\"");
            var name = seg[0].Trim();
            var provider = seg[1].Trim();
            var conn = seg[2].Trim();

            var store = new ReportStore(AppEnv.Config);
            store.Init();
            var mappings = new MappingStore(AppEnv.Config);
            mappings.Init();

            var old = store.Sources().FirstOrDefault(s => s.Name == name);
            if (old != null)
            {
                log.AppendLine($"已有同名数据源 #{old.Id}，跳过（想改请用界面）");
                code = 0;
            }
            else
            {
                var id = store.AddSource(new DataSourceDef
                {
                    Name = name,
                    Provider = provider,
                    ConnectionString = conn
                });
                log.AppendLine($"已添加数据源 #{id}：{name}（{DbProviders.Label(provider)}）");

                var src = store.GetSource(id)!;
                var t = store.TestSource(src);
                log.AppendLine((t.Ok ? "连接: 通  " : "连接: 不通  ") + t.Message);
                if (t.Ok)
                {
                    var profile = ProfileGuesser.Guess(src, new SchemaReader(), name + " 库结构", "profile-" + id);
                    mappings.Save(profile);
                    foreach (var em in profile.Entities.Where(x => !string.IsNullOrWhiteSpace(x.Table)))
                        log.AppendLine($"  {LogicalModel.Get(em.Entity)?.Label} -> {em.QualifiedTable}（{em.Fields.Count} 字段）");
                }
                else code = 1;
            }
        }
        catch (Exception ex)
        {
            log.AppendLine("出错: " + ex.Message);
            code = 1;
        }

        try { File.WriteAllText(Path.Combine(AppEnv.DataDir, "addsource.log"), log.ToString()); } catch { }
        return code;
    }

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
            var stale = mappings.All().FirstOrDefault(p => p.SourceId == src.Id);
            var profile = stale;

            // 存着的映射可能是拿别的字典认出来的（表根本不在这个库里），
            // 那 SQL 一定跑不通。先核一遍表还在不在，不在就重新认。
            if (profile != null)
            {
                var live = schema.Tables(src).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var gone = profile.Entities
                    .Where(e => !string.IsNullOrWhiteSpace(e.Table) && !live.Contains(e.Table))
                    .Select(e => e.Table).Distinct().ToList();
                if (gone.Count > 0)
                {
                    L($"存着的映射指向了库里没有的表（{string.Join("、", gone)}），重新按库结构识别");
                    profile = null;
                }
            }

            if (profile == null)
            {
                profile = ProfileGuesser.Guess(src, schema, src.Name + " 库结构", "profile-" + src.Id);
                // 旧的那条还在库里，留着它的 Id/Code 覆盖上去，别新插一条
                if (stale != null) { profile.Id = stale.Id; profile.Code = stale.Code; }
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
                new() { Name = "date_from", Label = "开始日期", Type = "date", Default = "-30" },
                new() { Name = "date_to", Label = "结束日期", Type = "date", Default = "today" }
            };
            var result = exec.Execute(src, answer.Sql, new Dictionary<string, string?>(), ps);
            L($"执行: {result.Rows.Count} 行 / {result.Columns.Count} 列 / {result.ElapsedMs} ms");
            if (result.Rows.Count > 0)
                L("首行: " + string.Join(" | ", result.Rows[0].Select(x => x?.ToString() ?? "")));

            var web = new ReportWebHost(store, exec);
            var url = web.Publish("自检报表", answer.Sql, src.Id, ps);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var html = await http.GetStringAsync(url);
            L($"网页: {url}  长度={html.Length}  含表格={html.Contains("<table")}  含标题={html.Contains("自检报表")}");

            var csv = await http.GetStringAsync(url + "/csv");
            L($"导出: {csv.Length} 字节，首行={csv.Split('\n')[0].Trim()}");

            // 版式这一层单独验一次：保存报表 → 打开设计器 → 预览 → 保存版式 → 再打开看是否生效
            var reportCode = "rpt-selftest";
            var def = store.Get(reportCode);
            if (def != null) store.SaveLayout(def.Id, "");   // 每次从默认版式开始，结果可比
            if (def == null)
            {
                store.Save(new ReportDef
                {
                    Code = reportCode,
                    Name = "版式自检报表",
                    Category = "自检",
                    SourceId = src.Id,
                    SqlText = answer.Sql,
                    ParamJson = store.ParamsJson(ps)
                });
                def = store.Get(reportCode);
            }
            L($"报表: #{def?.Id} {def?.Name}  版式={(string.IsNullOrWhiteSpace(def?.LayoutJson) ? "默认" : "已存")}");

            var designUrl = $"{web.Url}/design/{def!.Id}";
            var designHtml = await http.GetStringAsync(designUrl);
            L($"设计器: 长度={designHtml.Length}  含列配置={designHtml.Contains("col-list")}  含预览={designHtml.Contains("id=\"pv\"")}");

            var previewLayout = ReportLayout.FromResult(result, "版式自检报表");
            previewLayout.SubTitle = "统计区间：{{from}} ~ {{to}}";
            previewLayout.SignText = "制表人：______ 审核人：______";
            previewLayout.SummaryLabel = "总计";
            if (previewLayout.Columns.Count > 0) previewLayout.Columns[0].Title = "医生（改过的表头）";

            var previewBody = new StringContent(JsonSerializer.Serialize(previewLayout,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8);
            var preview = await http.PostAsync($"{web.Url}/design/{def.Id}/preview", previewBody);
            var previewHtml = await preview.Content.ReadAsStringAsync();
            L($"预览: 状态={(int)preview.StatusCode}  含自定义表头={previewHtml.Contains("医生（改过的表头）")}  含签字栏={previewHtml.Contains("制表人")}");

            var saveBody = new StringContent(JsonSerializer.Serialize(previewLayout,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8);
            var saveResp = await http.PostAsync($"{web.Url}/design/{def.Id}/save", saveBody);
            L($"保存版式: {await saveResp.Content.ReadAsStringAsync()}");

            var afterHtml = await http.GetStringAsync($"{web.Url}/r/{def.Id}");
            L($"生效检查: 页面含自定义表头={afterHtml.Contains("医生（改过的表头）")}  含总计={afterHtml.Contains("总计")}");

            var printHtml = await http.GetStringAsync($"{web.Url}/r/{def.Id}/print");
            L($"打印页: 长度={printHtml.Length}  含@page={printHtml.Contains("@page")}");

            // 存一份渲染结果，方便肉眼验收样式（不参与判断）
            try
            {
                File.WriteAllText(Path.Combine(AppEnv.DataDir, "preview.html"), previewHtml, Encoding.UTF8);
                File.WriteAllText(Path.Combine(AppEnv.DataDir, "print.html"), printHtml, Encoding.UTF8);
                File.WriteAllText(Path.Combine(AppEnv.DataDir, "design.html"), designHtml, Encoding.UTF8);
                L("样式样本: preview.html / print.html 已写到数据目录");
            }
            catch { }

            // 数据字典解析：按医院文档的真实版式（逻辑名行 + 表头行 + 字段行）验一遍
            var dictText = """
ICNRIS_DENGJI_RUNPARAM

逻辑名	放射登记基础数据表	物理名	ICNRIS_DENGJI_RUNPARAM	/	/	/	/	/
制作者	胡明星	制作日期	42179	/	/	/	/	/
更新者	/	更新日期	/	/	/	/	/	/
表目录	/	TableList	/	/	/	/	/	/
/	/	/	/	/	/	/	/	/
NO.	字段名	数据类型	长度	整数位	小数位	允许空值	缺省值	备注
1	IID	NUMBER	22	10	0	N	<Long>	自增长ID
2	IPID	NUMBER	22	10	0	Y	<Long>	父ID
3	CPARAMTYPE	VARCHAR2	255	/	/	Y	<Long>	参数类型
4	CPARAMCODE	VARCHAR2	255	/	/	Y	<Long>	参数编码
5	CPARAMDESC	VARCHAR2	255	/	/	Y	<Long>	参数说明
6	COTHER	VARCHAR2	40	/	/	Y	<Long>	某些参数可能有补充信息
7	IORDERNUM	NUMBER	22	10	0	Y	<Long>	排序列

ICNRIS_CHECKROOM

逻辑名	放射检查机房表	物理名	ICNRIS_CHECKROOM	/	/	/	/	/
表目录	/	TableList	/	/	/	/	/	/
/	/	/	/	/	/	/	/	/
NO.	字段名	数据类型	长度	整数位	小数位	允许空值	缺省值	备注
1	IROOMID	NUMBER	22	10	0	N	<Long>	机房ID
2	CZSKSSJ	VARCHAR2	40	/	/	Y	<Long>	早上开始时间
3	CXWJSSJ	VARCHAR2	40	/	/	Y	<Long>	下午结束时间
4	CZQJCRQ	VARCHAR2	200	/	/	Y	<Long>	增强检查日期
""";
            var dictTables = DictParser.Parse(dictText);
            L($"字典解析: {dictTables.Count} 张表 / {dictTables.Sum(t => t.Columns.Count)} 字段");
            var t1 = dictTables.FirstOrDefault(t => t.Name == "ICNRIS_DENGJI_RUNPARAM");
            L($"  {t1?.Name}（{t1?.Comment}）{t1?.Columns.Count} 字段；首列 {t1?.Columns[0].Name} {t1?.Columns[0].Type} 备注「{t1?.Columns[0].Comment}」");
            var t2 = dictTables.FirstOrDefault(t => t.Name == "ICNRIS_CHECKROOM");
            L($"  {t2?.Name}（{t2?.Comment}）{t2?.Columns.Count} 字段；{t2?.Columns[1].Name} {t2?.Columns[1].Type} 备注「{t2?.Columns[1].Comment}」");

            var savedDict = store.SaveDict(new SchemaDict { Name = "自检字典", Source = "selftest", Tables = dictTables });
            L($"字典入库: #{savedDict.Id}，回读 {store.GetDict(savedDict.Id)?.Tables.Count} 张表");

            // 不连库，只用字典能不能认出报告表并出 SQL：
            // 故意用 ZA/ZB/ZC 这种无意义列名，只有中文备注能救回来
            var dictText2 = """
BB_TEST_REPORT
逻辑名	测试报告表	物理名	BB_TEST_REPORT	/	/	/	/	/
NO.	字段名	数据类型	长度	整数位	小数位	允许空值	缺省值	备注
1	ZA	VARCHAR2	50	/	/	Y	<Long>	报告医生姓名
2	ZB	DATE	/	/	/	Y	<Long>	报告时间
3	ZC	VARCHAR2	50	/	/	Y	<Long>	审核医生姓名
4	ZD	DATE	/	/	/	Y	<Long>	审核时间
""";
            var dictReader = new DictSchemaReader(DictParser.Parse(dictText2));
            var fakeSrc = new DataSourceDef { Provider = DbProviders.Oracle, Name = "字典测试" };
            var dictProfile = ProfileGuesser.Guess(fakeSrc, dictReader, "字典测试", "dict-test");
            var repEm = dictProfile.Entity("report");
            L($"字典识别: report -> {repEm?.Table}；报告医生={repEm?.Fields.GetValueOrDefault("author_name")}；报告时间={repEm?.Fields.GetValueOrDefault("report_time")}");
            var dictSql = SemanticCompiler.Compile(
                TemplateLibrary.All().First(t => t.Code == "tpl-doctor-workload").SqlText, dictProfile, new List<string>());
            L($"字典出SQL: 含表={dictSql.Contains("BB_TEST_REPORT")}  含ZA列={dictSql.Contains("ZA")}");

            // 版式不能被写死：换列顺序、没有序号列、冒号写一行、一格一行，都得读得出来
            var altText = """
ICNRIS_APPOINT
逻辑名：预约表
表名：ICNRIS_APPOINT
字段名	备注	数据类型	长度
CAPPID	预约号	NUMBER	22
CPATNAME	患者姓名	VARCHAR2	40
DAPPTIME	预约时间	DATE	/
""";
            var alt = DictParser.ParseDetailed(altText);
            var at = alt.Tables.FirstOrDefault();
            L($"换列序/无序号/冒号行: {at?.Name}（{at?.Comment}）{at?.Columns.Count} 字段；" +
              $"{at?.Columns[1].Name} {at?.Columns[1].Type}「{at?.Columns[1].Comment}」；表头={alt.HeaderFound}");

            // Word 里没框选整块表格，复制出来是"一格一行"
            var flatText = """
ICNRIS_ROOM
逻辑名
检查室
物理名
ICNRIS_ROOM
NO.
字段名
数据类型
长度
备注
1
IROOMID
NUMBER
22
检查室ID
2
CREMARK
VARCHAR2
100
备注文字
""";
            var flat = DictParser.ParseDetailed(flatText);
            var ft = flat.Tables.FirstOrDefault();
            L($"一格一行: {ft?.Name}（{ft?.Comment}）{ft?.Columns.Count} 字段；" +
              $"{ft?.Columns[1].Name} {ft?.Columns[1].Type}「{ft?.Columns[1].Comment}」；判定={flat.CellPerLine}");

            // 真实文档里的另一种版式：标题行写「1.24 超声检查部位表 ICNRIS_UIS_EXAM_BW」，
            // 表头少一列（没有缺省值），备注里还有折行
            var realText = """
1.24 超声检查部位表 ICNRIS_UIS_EXAM_BW
NO.	字段名	数据类型	长度	整数位	小数位	允许空值	备注
1	IID	NUMBER	22	20	0	N	主键iid
2	CBWBM	VARCHAR2	30			N	部位编码
3	CBWBM_PID	VARCHAR2	30			N	部位编码父节点
4	CWMC	VARCHAR2	100			Y	部位名称
5	CHISBWBM	VARCHAR2	30			Y	His 部位编码
6	CHISBWMC	VARCHAR2	100			Y	His 部位名称
7	CBZ	VARCHAR2	500			Y	部位
8	IEXAMBG_IID	NUMBER	22	20	0	Y	
9	IEXAM_IID	NUMBER	22	20	0	N	
10	IEXAMPART_IID	NUMBER	22	20	0	Y	部位iid
11	IPRICE	NUMBER	22	10	2	Y	价格
""";
            var real = DictParser.ParseDetailed(realText);
            var rt = real.Tables.FirstOrDefault();
            L($"标题里带表名/少一列: {rt?.Name}（{rt?.Comment}）{rt?.Columns.Count} 字段；" +
              $"{rt?.Columns[0].Name} {rt?.Columns[0].Type}「{rt?.Columns[0].Comment}」；" +
              $"{rt?.Columns[10].Name} {rt?.Columns[10].Type}「{rt?.Columns[10].Comment}」");

            // 下一张表的标题塞在上一张表最后一格里（真实文档里就有，不抠出来会串表）
            var nestedText = """
            1.35 超声检查房间分组表 ICNRIS_UIS_ROOMGROUP
            NO.	字段名	数据类型	长度	整数位	小数位	允许空值	备注
            1	IID	NUMBER	22	10	0	N	主键iid
            2	CROOMID	VARCHAR2	255			N	机房id
            3	CBM	VARCHAR2	2000			N	机房编码1.36 超声随访表 ICNRIS_UIS_SF
            1	CPID	VARCHAR2	100			N	父节点id
            2	CBRXM	VARCHAR2	50			N	病人姓名
            3	CACCNO	VARCHAR2	30			N	检查号
            """;
            var nested = DictParser.ParseDetailed(nestedText);
            var rg = nested.Tables.FirstOrDefault(t => t.Name == "ICNRIS_UIS_ROOMGROUP");
            var sf = nested.Tables.FirstOrDefault(t => t.Name == "ICNRIS_UIS_SF");
            L($"标题藏在上一格: {nested.Tables.Count} 张；ROOMGROUP {rg?.Columns.Count} 字段、SF {sf?.Columns.Count} 字段" +
              $"（{sf?.Comment}）；CBM 备注=「{rg?.Columns.LastOrDefault()?.Comment}」");


            // 里面故意塞一个不存在的列 NOT_EXIST，必须被丢掉
            var fakeReply = """
            ```json
            {"entities":[{"entity":"report","table":"BB_TEST_REPORT",
              "fields":{"author_name":"ZA","report_time":"ZB","auditor_name":"NOT_EXIST"}}]}
            ```
            """;
            var aiNotes = new List<string>();
            var aiProfile = DictAiMapper.ApplyJson(fakeReply, DictParser.Parse(dictText2), null, aiNotes);
            var airep = aiProfile.Entity("report");
            L($"模型映射: {airep?.Table} 报告医生={airep?.Fields.GetValueOrDefault("author_name")} " +
              $"编的列={airep?.Fields.GetValueOrDefault("auditor_name") ?? "(已丢弃)"}");
            L($"  校验提示: {string.Join(" / ", aiNotes)}");
            var aiSql = SemanticCompiler.Compile(
                TemplateLibrary.All().First(t => t.Code == "tpl-doctor-workload").SqlText, aiProfile, new List<string>());
            L($"模型映射出SQL: 含BB_TEST_REPORT={aiSql.Contains("BB_TEST_REPORT")} 含ZA={aiSql.Contains("ZA")}");

            // Word / Excel 里直接导入：现场造一个 docx 和一个 xlsx，验抽取 + 解析
            var docxPath = Path.Combine(AppEnv.DataDir, "selftest-dict.docx");
            WriteTestDocx(docxPath);
            var docxRes = DictParser.ParseDetailed(OfficeDictText.Extract(docxPath));
            var dt = docxRes.Tables.FirstOrDefault();
            L($"Word 字典: {docxRes.Tables.Count} 张 / {dt?.Name}（{dt?.Comment}）{dt?.Columns.Count} 字段；" +
              $"{dt?.Columns.FirstOrDefault()?.Name}「{dt?.Columns.FirstOrDefault()?.Comment}」");

            var xlsxPath = Path.Combine(AppEnv.DataDir, "selftest-dict.xlsx");
            WriteTestXlsx(xlsxPath);
            var xlsxRes = DictParser.ParseDetailed(OfficeDictText.Extract(xlsxPath));
            var xt = xlsxRes.Tables.FirstOrDefault();
            L($"Excel 字典: {xlsxRes.Tables.Count} 张 / {xt?.Name}（{xt?.Comment}）{xt?.Columns.Count} 字段；" +
              $"{xt?.Columns.FirstOrDefault()?.Name}「{xt?.Columns.FirstOrDefault()?.Comment}」");

            // 医院给的 .doc 常常是 HTML / RTF 改的扩展名，两种情况都要认
            var htmlDoc = Path.Combine(AppEnv.DataDir, "selftest-dict-doc.html.doc");
            WriteTestHtmlAsDoc(htmlDoc);
            DictFileText.Sniff(htmlDoc, out var htmlWhy);
            var htmlRes = DictParser.ParseDetailed(DictFileText.Extract(htmlDoc, out _));
            var ht = htmlRes.Tables.FirstOrDefault();
            L($"伪装成 .doc 的 HTML: 识别={htmlWhy}；{htmlRes.Tables.Count} 张 / {ht?.Name}（{ht?.Comment}）" +
              $"{ht?.Columns.Count} 字段；{ht?.Columns.FirstOrDefault()?.Name}「{ht?.Columns.FirstOrDefault()?.Comment}」");

            var rtfDoc = Path.Combine(AppEnv.DataDir, "selftest-dict.rtf");
            WriteTestRtf(rtfDoc);
            DictFileText.Sniff(rtfDoc, out var rtfWhy);
            var rtfRes = DictParser.ParseDetailed(DictFileText.Extract(rtfDoc, out _));
            var rtfT = rtfRes.Tables.FirstOrDefault();
            L($"RTF 字典: 识别={rtfWhy}；{rtfRes.Tables.Count} 张 / {rtfT?.Name}（{rtfT?.Comment}）" +
              $"{rtfT?.Columns.Count} 字段；{rtfT?.Columns.FirstOrDefault()?.Name}「{rtfT?.Columns.FirstOrDefault()?.Comment}」");

            // 勾选过滤：表没勾就不参与识别，也不该进上下文
            var gatedTables = DictParser.Parse(dictText2);
            gatedTables.ForEach(t => t.Enabled = false);
            var gatedReader = new DictSchemaReader(gatedTables);
            var gatedProfile = ProfileGuesser.Guess(fakeSrc, gatedReader, "勾选测试", "gated");
            L($"勾选过滤: 解析出 {gatedTables.Count} 张，参与识别 {gatedReader.Tables(fakeSrc).Count} 张，" +
              $"报告表={gatedProfile.Entity("report")?.Table ?? "(空)"}");

            var roundTrip = store.SaveDict(new SchemaDict { Name = "勾选回读", Source = "selftest", Tables = gatedTables });
            var back = store.GetDict(roundTrip.Id);
            L($"勾选回读: 存 {back?.Tables.Count} 张，参与 {back?.Tables.Count(t => t.Enabled)} 张");

            // 离线包：这台机器出 SQL + 版式，拷到内网那台机器出报表
            var pack = PackService.Build("医生工作量", aiSql, "", "", fakeSrc, dictReader);
            var packFile = Path.Combine(AppEnv.DataDir, "selftest.rbpack");
            PackService.Save(pack, packFile);
            var packBack = PackService.Load(packFile);
            var same = packBack.Name == pack.Name && packBack.SqlText == pack.SqlText
                       && packBack.Hash == PackService.HashOf(packBack);
            var okHere = PackService.Verify(packBack, dictReader, fakeSrc);
            var okEmpty = PackService.Verify(packBack, new DictSchemaReader(new List<DictTable>()), fakeSrc);
            L($"离线包: 依赖表={string.Join("/", packBack.Tables.Select(t => t.Table))} 往返一致={same}");
            L($"  在字典型库上核对: 问题 {okHere.Count} 个；在空库上核对: 问题 {okEmpty.Count} 个" +
              (okEmpty.Count > 0 ? $"（{okEmpty[0]}）" : ""));

            // 报表集：多张打包，字段对照一起带，单张包也能用同一个入口读
            var pack2 = PackService.Build("审核医生工作量", aiSql, "", "", fakeSrc, dictReader);
            var bundle = PackService.BuildBundle("放射报表集", new[] { pack, pack2 }, null);
            var bundleFile = Path.Combine(AppEnv.DataDir, "selftest-bundle.rbpack");
            PackService.SaveBundle(bundle, bundleFile);

            var bundleBack = PackService.LoadAny(bundleFile);
            var singleBack = PackService.LoadAny(packFile);
            L($"报表集: 张数={bundleBack.Reports.Count} 去重表数={bundleBack.TableCount} " +
              $"往返一致={bundleBack.Hash == PackService.HashOf(bundleBack)}");
            L($"  单张包兼容: {singleBack.Reports.Count} 张；核对问题 {PackService.Verify(bundleBack, dictReader, fakeSrc).Count} 个");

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

    // ── 造两个最小的 Office 文件（不依赖装 Office，zip 里塞 XML 就行）──

    /// <summary>伪装成 .doc 的 HTML（GB2312 编码，医院导出的常见形态）。</summary>
    private static void WriteTestHtmlAsDoc(string path)
    {
        var html = """
        <html><head><meta http-equiv="Content-Type" content="text/html; charset=gb2312"></head><body>
        <p>1.31 放射检查表 ICNRIS_EXAM</p>
        <table border="1">
        <tr><td>NO.</td><td>字段名</td><td>数据类型</td><td>长度</td><td>备注</td></tr>
        <tr><td>1</td><td>IEXAM_IID</td><td>NUMBER</td><td>22</td><td>检查ID</td></tr>
        <tr><td>2</td><td>CACCNO</td><td>VARCHAR2</td><td>20</td><td>检查号</td></tr>
        <tr><td>3</td><td>DEXAMTIME</td><td>DATE</td><td></td><td>检查时间</td></tr>
        </table>
        </body></html>
        """;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        File.WriteAllBytes(path, Encoding.GetEncoding("gb2312").GetBytes(html));
    }

    /// <summary>RTF 里的一张表（控制字 + GBK 十六进制转义）。</summary>
    private static void WriteTestRtf(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        string Esc(string s) => string.Concat(gbk.GetBytes(s).Select(b => $"\\'{b:x2}"));

        var rows = new[]
        {
            new[] { "NO.", "字段名", "数据类型", "备注" },
            new[] { "1", "CBGYSXM", "VARCHAR2", "报告医生姓名" },
            new[] { "2", "DBGSJ", "DATE", "报告时间" },
            new[] { "3", "IXGCS", "NUMBER", "修改次数" }
        };

        var sb = new StringBuilder(@"{\rtf1\ansi\ansicpg936\deff0{\fonttbl{\f0\fnil\fcharset134 SimSun;}}");
        sb.Append(@"\pard ").Append(Esc("1.32 放射报告表 ICNRIS_REPORT")).Append(@"\par ");
        foreach (var r in rows)
        {
            sb.Append(@"\trowd");
            for (int i = 1; i <= r.Length; i++) sb.Append(@"\cellx").Append(i * 1200);
            foreach (var c in r) sb.Append(@"\pard\intbl ").Append(Esc(c)).Append(@"\cell");
            sb.Append(@"\row ");
        }
        sb.Append('}');
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }

    private static void WriteTestDocx(string path)
    {
        const string w = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
        static string P(string t) => $"<w:p><w:r><w:t xml:space=\"preserve\">{t}</w:t></w:r></w:p>";
        static string Row(params string[] cells) =>
            "<w:tr>" + string.Concat(cells.Select(c => "<w:tc>" + P(c) + "</w:tc>")) + "</w:tr>";

        var body = P("1.30 放射报告表 ICNRIS_REPORT")
                   + "<w:tbl>"
                   + Row("NO.", "字段名", "数据类型", "长度", "允许空值", "备注")
                   + Row("1", "CBGYSXM", "VARCHAR2", "50", "Y", "报告医生姓名")
                   + Row("2", "DBGSJ", "DATE", "", "Y", "报告时间")
                   + Row("3", "IXGCS", "NUMBER", "22", "Y", "修改次数")
                   + "</w:tbl>"
                   + P("逻辑名：放射报告表　　物理名：ICNRIS_REPORT");

        var xml = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document {w}><w:body>{body}</w:body></w:document>";

        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var s = zip.CreateEntry("word/document.xml").Open();
        using var w2 = new StreamWriter(s, new UTF8Encoding(false));
        w2.Write(xml);
    }

    private static void WriteTestXlsx(string path)
    {
        const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var shared = new[] { "NO.", "字段名", "数据类型", "备注", "1", "IEXAM_IID", "NUMBER", "检查ID", "2", "CACCNO", "VARCHAR2", "检查号" };
        var sst = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><sst xmlns=\"{ns}\">"
                  + string.Concat(shared.Select(x => $"<si><t>{x}</t></si>")) + "</sst>";

        var rows = new[] { new[] { 0, 1, 2, 3 }, new[] { 4, 5, 6, 7 }, new[] { 8, 9, 10, 11 } };
        var sb = new StringBuilder($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"{ns}\"><sheetData>");
        for (int r = 0; r < rows.Length; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Length; c++)
                sb.Append($"<c r=\"{(char)('A' + c)}{r + 1}\" t=\"s\"><v>{rows[r][c]}</v></c>");
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");

        var wb = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"{ns}\" " +
                 "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                 "<sheets><sheet name=\"1.31 放射检查表 ICNRIS_EXAM\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>";

        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string name, string xml)
        {
            using var s = zip.CreateEntry(name).Open();
            using var w2 = new StreamWriter(s, new UTF8Encoding(false));
            w2.Write(xml);
        }
        Put("xl/workbook.xml", wb);
        Put("xl/sharedStrings.xml", sst);
        Put("xl/worksheets/sheet1.xml", sb.ToString());
    }
}
