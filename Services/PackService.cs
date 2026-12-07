using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReportBox.Models;

namespace ReportBox.Services;

/// <summary>
/// 离线报表包：把"取数 SQL + 版式 + 依赖的表列"打成一个文件，
/// 从能连外网的笔记本带到内网服务器上执行。
///
/// 这样"出 SQL"和"出报表"就可以发生在两台机器上：
///   · 笔记本：问模型、改 SQL、定版式，导出 .rbpack
///   · 内网：导入 .rbpack，校验表在不在，执行、打印
/// </summary>
public class ReportPack
{
    public string Kind { get; set; } = "reportbox.pack";
    public int Version { get; set; } = 1;

    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public string Category { get; set; } = "离线包";

    public string SqlText { get; set; } = "";
    public string LayoutJson { get; set; } = "";
    public string ParamJson { get; set; } = "";

    /// <summary>生成时用的库类型和数据源名，仅供参考，导入端以自己选的库为准。</summary>
    public string Provider { get; set; } = "";
    public string SourceName { get; set; } = "";

    /// <summary>这张报表用到了哪些表、哪些列。导入端拿它跟本地库对照。</summary>
    public List<PackTable> Tables { get; set; } = new();

    public string CreatedAt { get; set; } = "";
    public string Hash { get; set; } = "";
}

public class PackTable
{
    public string Table { get; set; } = "";
    public string Comment { get; set; } = "";
    public List<string> Columns { get; set; } = new();
}

public static class PackService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex TableRef = new(
        @"(?<![@\w.])\b(?:FROM|JOIN)\s+([A-Za-z_][\w$#]*(?:\.[A-Za-z_][\w$#]*)?)",
        RegexOptions.IgnoreCase);

    /// <summary>WITH 子句里起的临时名字（v_report 这类），不是真表。</summary>
    private static readonly Regex CteName = new(
        @"(?:WITH|,)\s+([A-Za-z_]\w*)\s+AS\s*\(",
        RegexOptions.IgnoreCase);

    private static readonly Regex LineComment = new(@"--[^\n]*");
    private static readonly Regex BlockComment = new(@"/\*[\s\S]*?\*/");

    /// <summary>从 SQL 里认出真正被查的表：排除注释、CTE 名、子查询和 @from 这类参数。</summary>
    public static List<string> TablesIn(string sql)
    {
        var text = BlockComment.Replace(LineComment.Replace(sql ?? "", ""), "");

        var ctes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in CteName.Matches(text)) ctes.Add(m.Groups[1].Value);

        var list = new List<string>();
        foreach (Match m in TableRef.Matches(text))
        {
            var name = m.Groups[1].Value;
            var bare = name.Contains('.') ? name.Split('.', 2)[1] : name;
            if (ctes.Contains(bare)) continue;
            if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        }
        return list;
    }

    public static ReportPack Build(string name, string sql, string layoutJson, string paramJson,
        DataSourceDef? src, SchemaReader? reader, string note = "")
    {
        var pack = new ReportPack
        {
            Name = name ?? "",
            Note = note ?? "",
            SqlText = sql ?? "",
            LayoutJson = layoutJson ?? "",
            ParamJson = paramJson ?? "",
            Provider = src?.Provider ?? "",
            SourceName = src?.Name ?? "",
            CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        foreach (var table in TablesIn(sql))
        {
            var bare = table.Contains('.') ? table.Split('.', 2)[1] : table;
            var item = new PackTable { Table = bare };

            // 能连库（或手上有字典）就把列名带上，导入端好核对
            if (reader != null && src != null)
            {
                try
                {
                    item.Columns = reader.Columns(src, table);
                }
                catch { item.Columns = new List<string>(); }
            }
            if (reader is DictSchemaReader drr) item.Comment = drr.Find(table)?.Comment ?? "";

            pack.Tables.Add(item);
        }

        pack.Hash = HashOf(pack);
        return pack;
    }

    /// <summary>把内容压成一个短指纹，用来发现包被改过。</summary>
    public static string HashOf(ReportPack p)
    {
        var raw = p.Name + "\n" + p.SqlText + "\n" + p.LayoutJson;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public static void Save(ReportPack pack, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(pack, Json), new UTF8Encoding(false));

    public static ReportPack Load(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        ReportPack? pack;
        try
        {
            pack = JsonSerializer.Deserialize<ReportPack>(text);
        }
        catch (JsonException)
        {
            throw new BusinessException("这个文件不是报表包（读不出 JSON）。");
        }

        if (pack == null || pack.Kind != "reportbox.pack")
            throw new BusinessException("这个文件不是 ReportBox 报表包。");
        if (pack.Version > 1)
            throw new BusinessException($"报表包版本 {pack.Version} 比当前程序新，升级 ReportBox 再导入。");

        return pack;
    }

    /// <summary>
    /// 导入端自检：包里用到的表、列在本地库里在不在。
    /// 返回问题列表，空表示能直接跑。
    /// </summary>
    public static List<string> Verify(ReportPack pack, SchemaReader? reader, DataSourceDef? src)
    {
        var problems = new List<string>();
        if (reader == null || src == null)
        {
            problems.Add("还没连库，跳过表结构核对。执行前请先确认能连上。");
            return problems;
        }

        List<SchemaReader.TableInfo> tables;
        try
        {
            tables = reader.Tables(src);
        }
        catch (Exception ex)
        {
            problems.Add("读不到本地表结构：" + ex.Message);
            return problems;
        }

        var names = tables.Select(t => t.Name).ToList();

        foreach (var t in pack.Tables)
        {
            var hit = tables.FirstOrDefault(x =>
                string.Equals(x.Name, t.Table, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.Schema + "." + x.Name, t.Table, StringComparison.OrdinalIgnoreCase));

            if (hit == null)
            {
                problems.Add($"缺表 {t.Table}" + (t.Comment.Length > 0 ? $"（{t.Comment}）" : "") + "——本地库里没有这张表");
                continue;
            }

            if (t.Columns.Count == 0) continue;
            try
            {
                var cols = reader.Columns(src, hit.Name);
                var missing = t.Columns
                    .Where(c => !cols.Contains(c, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                if (missing.Count > 0)
                    problems.Add($"表 {hit.Name} 缺列：{string.Join("、", missing.Take(6))}" +
                                 (missing.Count > 6 ? $" 等 {missing.Count} 个" : ""));
            }
            catch { /* 拿不到列就算了，表在就行 */ }
        }

        return problems;
    }
}
