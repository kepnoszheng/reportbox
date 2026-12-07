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

    /// <summary>一次最多把几张表喂给模型。表越多提示词越长，CPU 上读一遍就要几十秒。</summary>
    private const int MaxTables = 3;

    /// <summary>每张表最多列多少列。139 列的表全列出来，光读提示词就一分钟。</summary>
    private const int MaxColsPerTable = 16;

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

        // 规则已经认出来的字段不再喂给模型：模型是逐字往外蹦的，让它少说就快得多。
        // 在 CPU 上跑 7B，输出 300 个 token 要一分多钟，输出 50 个只要十几秒。
        var todo = MissingFields(baseProfile);
        if (todo.Count == 0)
        {
            res.Profile = baseProfile;
            res.Notes.Add("规则识别已经把要用的字段全对上了，没让模型再算一遍。");
            return res;
        }

        try
        {
            var system = BuildSystemPrompt(src, picked, dict, todo, baseProfile);
            var aiTables = OrderByEntityTables(picked, dict, baseProfile, todo.Keys).Select(t => t.Name).ToList();
            var user = "只输出 JSON。";
            var raw = await AiService.ChatTextAsync(system, user, ct, jsonMode: true);
            var applied = ApplyJson(raw, picked, baseProfile, res.Notes);
            res.Profile = applied;
            res.FromAi = true;
            res.Notes.Insert(0, $"模型只看了要补字段的那几张表（{string.Join("、", aiTables)}）" +
                                $"；要它判断的只有 {todo.Count} 个字段");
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

    /// <summary>
    /// 规则还没认出来的字段（按实体分组）。这些才值得问模型。
    /// 派生字段（阳性标记、时长、月份）不问 —— 它们是表达式，模型只能瞎猜。
    /// </summary>
    private static Dictionary<string, List<LogicalField>> MissingFields(MappingProfile? baseProfile)
    {
        var todo = new Dictionary<string, List<LogicalField>>();
        foreach (var e in LogicalModel.Entities)
        {
            var em = baseProfile?.Entity(e.Key);
            var miss = e.Fields
                .Where(f => !f.Derived)
                .Where(f => string.IsNullOrWhiteSpace(em?.Fields.GetValueOrDefault(f.Key)))
                .ToList();
            if (miss.Count > 0) todo[e.Key] = miss;
        }
        return todo;
    }

    private static string BuildSystemPrompt(DataSourceDef src, List<DictTable> picked, List<DictTable> dict,
        Dictionary<string, List<LogicalField>> todo, MappingProfile? baseProfile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("把标准字段对到 RIS 数据库的物理列上。只输出 JSON。");
        sb.AppendLine();
        sb.AppendLine("【要判断的字段】");
        foreach (var (entity, fields) in todo)
        {
            var def = LogicalModel.Get(entity);
            sb.AppendLine($"· {entity}={def?.Label}｜表：{baseProfile?.Entity(entity)?.Table ?? "从下面挑"}");
            foreach (var f in fields)
                sb.AppendLine($"    {f.Key}={f.Label}" + (f.Synonyms.Length > 0 ? $"（常叫 {f.Synonyms[0]}）" : ""));
        }

        sb.AppendLine();
        sb.AppendLine("【候选列】（只能从这里挑，一字不差）");
        var used = UsedColumns(baseProfile);
        var tables = OrderByEntityTables(picked, dict, baseProfile, todo.Keys);
        foreach (var t in tables)
        {
            sb.AppendLine($"表 {t.Name}" + (t.Comment.Length > 0 ? $"（{t.Comment}）" : "") + "：");
            var ordered = t.Columns
                .OrderBy(c => used.Contains(t.Name + "." + c.Name) ? 1 : 0)
                .ThenByDescending(c => c.Comment.Length > 0)
                .ToList();
            int shown = 0;
            foreach (var c in ordered)
            {
                // 没被占用、且带中文备注的列最可能是答案；这些列才是值得模型读的
                sb.AppendLine($"    {c.Name}" + (c.Comment.Length > 0 ? $" // {c.Comment}" : ""));
                if (++shown >= MaxColsPerTable) { sb.AppendLine("    …（其余省略）"); break; }
            }
        }

        sb.AppendLine();
        sb.AppendLine("""格式：{"entities":[{"entity":"report","table":"表名","fields":{"字段key":"列名"}}]}""");
        sb.AppendLine("key 只能用上面列出的；列名必须抄自候选列；拿不准不写（错比空糟）。");
        return sb.ToString();
    }

    /// <summary>
    /// 只把"还缺字段的那几个实体自己的表"交给模型 —— 缺的字段十有八九就在本表里。
    /// 提示词长度直接等于等待时间（CPU 上 7B 读 2000 个 token 要一分钟），
    /// 所以宁可少给表，也不能把 129 张表的列都塞进去。
    /// 实体还没有主表时才退回候选表。
    /// </summary>
    private static List<DictTable> OrderByEntityTables(List<DictTable> picked, List<DictTable> dict,
        MappingProfile? p, IEnumerable<string> todoEntities)
    {
        var owned = new List<DictTable>();
        foreach (var key in todoEntities)
        {
            var name = p?.Entity(key)?.Table;
            if (string.IsNullOrWhiteSpace(name)) continue;
            // 在整本字典里按名字找：本表可能压根没进候选表（比如 EXAM_BG 打分不够高），
            // 但它正是缺字段的那张表，不给模型看就等于让它瞎猜。
            var t = dict.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (t != null && owned.All(o => o.Name != t.Name)) owned.Add(t);
        }

        if (owned.Count > 0) return owned.Take(MaxTables).ToList();

        var names = new HashSet<string>(
            (p?.Entities ?? new List<EntityMapping>())
                .Select(e => e.Table).Where(s => !string.IsNullOrWhiteSpace(s)),
            StringComparer.OrdinalIgnoreCase);

        return picked
            .OrderBy(t => names.Contains(t.Name) ? 0 : 1)
            .Take(MaxTables)
            .ToList();
    }

    private static HashSet<string> UsedColumns(MappingProfile? p)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (p == null) return set;
        foreach (var em in p.Entities)
            foreach (var v in em.Fields.Values)
                if (v.StartsWith("{{t}}.", StringComparison.Ordinal))
                    set.Add(em.Table + "." + v["{{t}}.".Length..]);
        return set;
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

        int applied = 0, dropped = 0, lowConf = 0, keptByRule = 0;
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

                // 规则已经认准的字段，不让模型改 —— 模型只负责补规则没认出来的窟窿
                if (!string.IsNullOrWhiteSpace(baseProfile?.Entity(def.Key)?.Fields.GetValueOrDefault(f.Key)))
                { keptByRule++; continue; }

                // 派生字段（阳性标记/时长/月份）不能直接指一列，那样 SUM 出来是错的，只能由代码生成表达式
                if (f.Derived) { lowConf++; continue; }

                // 备注和这个标准字段对不上，就不信模型这一条 —— 宁可空着，不能让报表数字错
                if (!Confident(f, real)) { lowConf++; continue; }

                em.Fields[f.Key] = "{{t}}." + real.Name;
                applied++;
            }
        }

        notes.Add($"模型给出 {applied} 条新对照" +
                  (keptByRule > 0 ? $"，{keptByRule} 条规则已经对了没让它改" : "") +
                  (dropped > 0 ? $"，丢弃 {dropped} 条（表或列不在字典里）" : "") +
                  (lowConf > 0 ? $"，另有 {lowConf} 条因备注对不上没采纳" : "") + "。");

        if (applied == 0)
        {
            var brief = raw.Replace("\r", " ").Replace("\n", " ").Trim();
            if (brief.Length > 300) brief = brief[..300] + "…";
            notes.Add("模型这次一条也没补上，原话：" + brief);
        }

        Cleanup(profile, baseProfile, candidates, notes);
        return profile;
    }

    /// <summary>
    /// 模型给的这条对照靠不靠得住：备注里得能找到这个标准字段的中文名，或者找到它的常见英文列名。
    /// 没有备注的列无从核对，只好信它。
    /// </summary>
    private static bool Confident(LogicalField f, DictColumn col)
    {
        var c = (col.Comment ?? "").Trim();
        if (c.Length == 0) return true;
        if (f.Label.Length >= 2 && c.Contains(f.Label)) return true;

        foreach (var s in f.Synonyms)
        {
            if (s.Length < 3) continue;
            if (c.Contains(s, StringComparison.OrdinalIgnoreCase)) return true;
            if (col.Name.Contains(s, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 模型常犯两个错：一列塞给好几个标准字段、该填的字段空着。
    /// 这里收拾一下：撞车的按中文备注留一个；空着的用规则识别的结果补上。
    /// </summary>
    private static void Cleanup(MappingProfile profile, MappingProfile? baseProfile,
        List<DictTable> candidates, List<string> notes)
    {
        int conflicts = 0, filled = 0;

        foreach (var em in profile.Entities)
        {
            var table = FindTable(candidates, em.Table);
            if (table == null) continue;

            // ① 同一列被多个标准字段占用：留备注最对得上的那个
            var groups = em.Fields.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .ToList();

            foreach (var g in groups)
            {
                var colName = g.Key.Replace("{{t}}.", "");
                var col = table.Columns.FirstOrDefault(c => string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase));
                var comment = col?.Comment ?? "";

                var best = g.FirstOrDefault(kv =>
                {
                    var f = LogicalModel.Field(em.Entity, kv.Key);
                    return f != null && comment.Length > 0 && comment.Contains(f.Label);
                });

                // 备注里一个都对不上就别硬留一个，空着比填错强
                foreach (var kv in g.ToList())
                {
                    if (best.Key != null && kv.Key == best.Key) continue;
                    em.Fields.Remove(kv.Key);
                    conflicts++;
                }
            }

            // ② 模型没填的，回退到规则识别的结果
            var baseEm = baseProfile?.Entity(em.Entity);
            if (baseEm == null) continue;
            foreach (var f in LogicalModel.Get(em.Entity)?.Fields ?? new List<LogicalField>())
            {
                if (!string.IsNullOrWhiteSpace(em.Fields.GetValueOrDefault(f.Key))) continue;
                var b = baseEm.Fields.GetValueOrDefault(f.Key);
                if (!string.IsNullOrWhiteSpace(b))
                {
                    em.Fields[f.Key] = b;
                    filled++;
                }
            }
        }

        // ③ 模型彻底没给的表（规则认出来了），整张补回去
        if (baseProfile != null)
        {
            foreach (var be in baseProfile.Entities.Where(x => !string.IsNullOrWhiteSpace(x.Table)))
            {
                if (profile.Entities.Any(x => x.Entity == be.Entity && !string.IsNullOrWhiteSpace(x.Table))) continue;
                profile.Entities.Add(be);
                notes.Add($"模型没给 {be.Entity}，沿用规则识别的 {be.QualifiedTable}。");
            }
        }

        if (conflicts > 0) notes.Add($"同一列被重复占用，已按中文备注取舍 {conflicts} 条。");
        if (filled > 0) notes.Add($"模型漏掉的 {filled} 个字段用规则结果补上。");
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
