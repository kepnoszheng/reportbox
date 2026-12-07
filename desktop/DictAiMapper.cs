using System.Text;
using System.Text.Json;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

/// <summary>
/// 用本地模型（或任何 OpenAI 兼容接口）读数据字典，判断"标准字段 → 哪个表的哪一列"。
///
/// 分工：
///   · 把 Word 文档拆成 表名/字段/类型/备注  —— 代码干，确定性，错了一眼能看出来
///   · 判断"报告医生姓名"对应哪个列        —— 模型干，尤其是列名毫无规律、备注写法多变的时候
///   · 一句话需求 → 结构化意图 / SQL      —— 模型干（AiService）
///
/// 模型只输出 JSON，不写 SQL；表名和列名都要在字典里真实存在，否则丢掉。
/// </summary>
public static class DictAiMapper
{
    public sealed class Result
    {
        public MappingProfile? Profile { get; set; }
        public List<string> Notes { get; } = new();
        public bool FromAi { get; set; }
    }

    /// <summary>一次最多把几张表喂给模型。7B 级别再多就记不住了。</summary>
    private const int MaxTables = 8;

    public static async Task<Result> MapAsync(DataSourceDef src, List<DictTable> dict,
        MappingProfile? baseProfile, CancellationToken ct = default)
    {
        var res = new Result();
        if (!AppEnv.Ai.Ready)
        {
            res.Profile = baseProfile;
            res.Notes.Add("没配 AI 接口，走的是规则识别（拼音同义词 + 中文备注打分）。");
            return res;
        }

        var picked = PickTables(dict);
        if (picked.Count == 0)
        {
            res.Profile = baseProfile;
            res.Notes.Add("字典里的表和标准字段对不上，没法让模型判断。");
            return res;
        }

        try
        {
            var system = BuildSystemPrompt(src, picked);
            var user = "请输出 JSON。";
            var raw = await AiService.ChatTextAsync(system, user, ct);
            var applied = ApplyJson(raw, picked, baseProfile, res.Notes);
            res.Profile = applied;
            res.FromAi = true;
            res.Notes.Insert(0, $"模型看过 {picked.Count} 张候选表：{string.Join("、", picked.Select(t => t.Name))}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            res.Profile = baseProfile;
            res.Notes.Add("模型调用失败（" + Short(ex.Message) + "），已退回规则识别。");
        }
        return res;
    }

    // ── 挑候选表：按中文表名 + 字段备注跟标准字段的字面重合度打分 ────────────────

    public static List<DictTable> PickTables(List<DictTable> dict, int max = MaxTables)
    {
        var words = LogicalModel.Entities
            .SelectMany(e => e.Fields)
            .SelectMany(f => new[] { f.Label }.Concat(f.Synonyms))
            .Where(w => w.Length >= 2)
            .Distinct()
            .ToList();

        int Score(DictTable t)
        {
            int s = 0;
            if (t.Comment.Length > 0)
                foreach (var w in words)
                    if (t.Comment.Contains(w)) s += 3;
            foreach (var c in t.Columns)
            {
                if (c.Comment.Length == 0) continue;
                foreach (var w in words)
                    if (c.Comment.Contains(w)) { s++; break; }
            }
            // 表名里带 REPORT / EXAM 的加分，这两张是几乎所有报表的必需
            if (t.Name.Contains("REPORT", StringComparison.OrdinalIgnoreCase)) s += 6;
            if (t.Name.Contains("EXAM", StringComparison.OrdinalIgnoreCase)) s += 4;
            return s;
        }

        return dict.Where(t => t.Enabled && t.Columns.Count > 0)
            .Select(t => (Table: t, Score: Score(t)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(max)
            .Select(x => x.Table)
            .ToList();
    }

    // ── 提示词 ────────────────────────────────────────────────────────────

    private static string BuildSystemPrompt(DataSourceDef src, List<DictTable> tables)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是医院 RIS（放射信息系统）的数据字典分析员。任务：把标准字段对应到物理表的列上。");
        sb.AppendLine($"数据库类型：{DbProviders.Label(src.Provider)}");
        sb.AppendLine();
        sb.AppendLine("【标准字段】（只能从这里选，entity / field 原样照抄）");

        foreach (var e in LogicalModel.Entities)
        {
            sb.AppendLine($"· {e.Key} = {e.Label}");
            foreach (var f in e.Fields.Where(x => !x.Derived))
                sb.AppendLine($"    {f.Key} = {f.Label}（{string.Join("/", f.Synonyms.Take(4))}）");
        }

        sb.AppendLine();
        sb.AppendLine("【候选物理表】");
        foreach (var t in tables)
        {
            sb.AppendLine($"表 {t.Name}" + (t.Comment.Length > 0 ? $"（{t.Comment}）" : "") + "：");
            foreach (var c in t.Columns)
                sb.AppendLine($"    {c.Name} {c.Type}" + (c.Comment.Length > 0 ? $"  // {c.Comment}" : ""));
        }

        sb.AppendLine();
        sb.AppendLine("【输出要求】");
        sb.AppendLine("只输出 JSON，不要 markdown，不要解释：");
        sb.AppendLine("""{"entities":[{"entity":"report","table":"物理表名","fields":{"逻辑字段key":"物理列名"}}]}""");
        sb.AppendLine("1. table 和 fields 里的列名必须原样来自上面候选表，不许编。");
        sb.AppendLine("2. 中文备注是最可靠的依据，其次看列名。对不准的字段直接不写，别硬凑。");
        sb.AppendLine("3. 一个逻辑实体只映射一张表。");
        return sb.ToString();
    }

    // ── 解析模型返回的 JSON，并逐条校验它有没有瞎编 ──────────────────────────

    /// <summary>把模型返回的 JSON 合到映射上。自检里就是这么验的（不需要真模型）。</summary>
    public static MappingProfile ApplyJson(string raw, List<DictTable> candidates, MappingProfile? baseProfile, List<string>? notes = null)
    {
        notes ??= new List<string>();
        var profile = baseProfile ?? new MappingProfile();

        var json = ExtractJson(raw);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var items = new List<(string Entity, string Table, Dictionary<string, string> Fields)>();

        if (root.TryGetProperty("entities", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
                items.Add(ReadItem(e));
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            // 也接受 {"report": {"table": "...", "fields": {...}}} 这种写法
            foreach (var p in root.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object)
                {
                    var (_, table, fields) = ReadItem(p.Value);
                    items.Add((p.Name, table, fields));
                }
        }

        if (items.Count == 0)
        {
            notes.Add("模型没给出可用的映射，保持原样。");
            return profile;
        }

        int applied = 0, dropped = 0;
        foreach (var (entityKey, tableName, fields) in items)
        {
            var def = LogicalModel.Get(entityKey);
            var table = FindTable(candidates, tableName);
            if (def == null || table == null)
            {
                if (table == null && tableName.Length > 0)
                {
                    notes.Add($"模型提到的表 {tableName} 不在候选里，已忽略。");
                    dropped++;
                }
                continue;
            }

            var em = profile.Entities.FirstOrDefault(x => x.Entity == def.Key);
            if (em == null)
            {
                em = new EntityMapping { Entity = def.Key };
                profile.Entities.Add(em);
            }
            em.Table = table.Name;
            em.Schema = table.Schema;

            foreach (var (key, col) in fields)
            {
                var f = def.Fields.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                var real = table.Columns.FirstOrDefault(c => string.Equals(c.Name, col, StringComparison.OrdinalIgnoreCase));
                if (f == null || real == null) { dropped++; continue; }
                em.Fields[f.Key] = "{{t}}." + real.Name;
                applied++;
            }
        }

        notes.Add($"模型给出 {applied} 条字段对照" + (dropped > 0 ? $"，丢弃 {dropped} 条（表或列不在字典里）" : "") + "。");
        return profile;
    }

    private static (string Entity, string Table, Dictionary<string, string> Fields) ReadItem(JsonElement e)
    {
        string Str(string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (e.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in f.EnumerateObject())
            {
                var v = p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString() ?? "",
                    JsonValueKind.Object => p.Value.TryGetProperty("column", out var c) ? c.GetString() ?? "" : "",
                    _ => ""
                };
                if (v.Length > 0) fields[p.Name] = v;
            }
        }
        return (Str("entity"), Str("table"), fields);
    }

    private static DictTable? FindTable(List<DictTable> tables, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim();
        return tables.FirstOrDefault(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase))
               ?? tables.FirstOrDefault(t => t.Name.EndsWith("." + n, StringComparison.OrdinalIgnoreCase))
               ?? tables.FirstOrDefault(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>模型爱加 ```json 包裹或前后啰嗦两句，只留最外层那对花括号。</summary>
    public static string ExtractJson(string raw)
    {
        var s = raw.Trim();
        int a = s.IndexOf('{'), b = s.LastIndexOf('}');
        if (a < 0 || b <= a) throw new BusinessException("模型返回的不是 JSON：" + Short(s));
        return s.Substring(a, b - a + 1);
    }

    private static string Short(string s) => s.Length <= 120 ? s : s[..120] + "…";
}
