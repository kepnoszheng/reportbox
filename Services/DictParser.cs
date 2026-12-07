using System.Text;
using System.Text.RegularExpressions;
using ReportBox.Models;

namespace ReportBox.Services;

/// <summary>
/// 解析医院给的《数据字典》文档（从 Word 里全选复制出来的制表符文本，或 CSV）。
///
/// 每张表的版式是固定的：
///     ICNRIS_DENGJI_RUNPARAM            ← 标题：物理表名
///     逻辑名 | 放射登记基础数据表 | 物理名 | ICNRIS_DENGJI_RUNPARAM | / | ...
///     制作者 | 胡明星 | 制作日期 | 42179 | / ...
///     更新者 | / | 更新日期 | / | ...
///     表目录 | / | TableList | / | ...
///     / | / | / | ...
///     NO. | 字段名 | 数据类型 | 长度 | 整数位 | 小数位 | 允许空值 | 缺省值 | 备注
///     1 | IID | NUMBER | 22 | 10 | 0 | N | &lt;Long&gt; | 自增长ID
///
/// 这套文档比连库扫元数据还值钱：它带中文逻辑名和字段备注，语义是确定的，不用猜。
/// </summary>
public static class DictParser
{
    private static readonly Regex NumberCell = new(@"^\d+$");
    private static readonly Regex TitleLike = new(@"^[A-Z][A-Z0-9_$#]{2,}$");

    public static List<DictTable> Parse(string text)
    {
        var tables = new List<DictTable>();
        if (string.IsNullOrWhiteSpace(text)) return tables;

        DictTable? cur = null;
        bool inColumns = false;
        string pendingTitle = "";

        foreach (var rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.Trim().Length == 0) { inColumns = false; continue; }

            var cells = line.Split('\t');
            for (int i = 0; i < cells.Length; i++) cells[i] = Clean(cells[i]);

            // 单格行：多半是表标题（物理表名），先记着，等 逻辑名 行来了对上
            if (cells.Length <= 1)
            {
                var t = cells[0];
                if (TitleLike.IsMatch(t)) pendingTitle = t;
                inColumns = false;
                continue;
            }

            var first = cells[0];

            // 逻辑名行：这张表的表头信息
            if (first == "逻辑名")
            {
                cur = NewTable(cells, pendingTitle);
                tables.Add(cur);
                inColumns = false;
                pendingTitle = "";
                continue;
            }

            // 列表头行：从这里开始是字段
            if (first == "NO." || first == "NO" || first == "序号")
            {
                inColumns = true;
                continue;
            }

            if (inColumns && NumberCell.IsMatch(first))
            {
                var col = NewColumn(cells);
                if (col != null)
                {
                    cur ??= CreateOrphan(pendingTitle, tables);
                    cur.Columns.Add(col);
                }
            }
        }

        // 去掉没解析出字段的空表（文档里偶尔有只写了表名的孤立标题）
        return tables.Where(t => t.Columns.Count > 0).ToList();
    }

    /// <summary>从 CSV 文件读：逗号分隔，支持双引号包裹和 "" 转义。</summary>
    public static List<DictTable> ParseCsv(string csv)
    {
        var sb = new StringBuilder();
        bool inQuote = false;
        var field = new StringBuilder();
        var line = new List<string>();

        void EndField()
        {
            line.Add(field.ToString());
            field.Clear();
        }
        void EndLine()
        {
            EndField();
            sb.Append(string.Join('\t', line)).Append('\n');
            line.Clear();
        }

        foreach (var ch in csv.Replace("\r\n", "\n"))
        {
            if (inQuote)
            {
                if (ch == '"') inQuote = false;
                else field.Append(ch);
                continue;
            }

            switch (ch)
            {
                case '"': inQuote = true; break;
                case ',': EndField(); break;
                case '\n': EndLine(); break;
                default: field.Append(ch); break;
            }
        }
        if (field.Length > 0 || line.Count > 0) EndLine();

        return Parse(sb.ToString());
    }

    private static DictTable NewTable(string[] cells, string pendingTitle)
    {
        var comment = cells.Length > 1 ? cells[1] : "";
        var name = cells.Length > 3 ? cells[3] : "";

        // 物理名没写时退回标题行；都没有就先用逻辑名占位，后面人工改
        if (name.Length == 0) name = pendingTitle;
        if (name.Length == 0) name = comment;

        var t = new DictTable { Name = name, Comment = comment };

        // 有的文档写成 schema.TABLE
        if (name.Contains('.'))
        {
            var parts = name.Split('.', 2);
            t.Schema = parts[0];
            t.Name = parts[1];
        }
        return t;
    }

    private static DictTable CreateOrphan(string pendingTitle, List<DictTable> tables)
    {
        var t = new DictTable { Name = pendingTitle, Comment = "" };
        tables.Add(t);
        return t;
    }

    private static DictColumn? NewColumn(string[] cells)
    {
        var name = cells.Length > 1 ? cells[1] : "";
        if (name.Length == 0 || name == "/") return null;

        var type = BuildType(cells);
        var nullable = cells.Length > 6 ? cells[6].ToUpperInvariant() != "N" : true;

        // 备注在最后一列；有的文档列数不齐，从后往前找一个不是占位符的
        var comment = "";
        for (int i = cells.Length - 1; i >= 7; i--)
        {
            var v = cells[i];
            if (v.Length > 0 && v != "/" && v != "<Long>") { comment = v; break; }
        }

        return new DictColumn { Name = name, Type = type, Nullable = nullable, Comment = comment };
    }

    /// <summary>数据类型 + 长度 + 整数位 + 小数位 拼回完整类型。</summary>
    private static string BuildType(string[] cells)
    {
        string At(int i) => cells.Length > i ? cells[i] : "";

        var baseType = At(2);
        var len = At(3);
        var scale = At(5);

        if (baseType.Length == 0) return "";

        var isNumeric = baseType is "NUMBER" or "NUMERIC" or "DECIMAL" or "INTEGER" or "INT";

        if (isNumeric)
        {
            if (len.Length > 0 && NumberCell.IsMatch(len))
            {
                var s = scale.Length > 0 && NumberCell.IsMatch(scale) && scale != "0" ? "," + scale : "";
                return baseType + "(" + len + s + ")";
            }
            return baseType;
        }

        if (baseType is "DATE" or "TIMESTAMP" or "CLOB" or "BLOB" or "TEXT" or "LONG") return baseType;

        if (len.Length > 0 && NumberCell.IsMatch(len) && len != "0")
            return baseType + "(" + len + ")";

        return baseType;
    }

    private static string Clean(string s) => s.Trim().Trim('\u00A0').Trim();

    /// <summary>给界面看的摘要：前几张表是什么样。</summary>
    public static string Summary(List<DictTable> tables, int max = 5)
    {
        if (tables.Count == 0) return "没解析出任何表";
        var sb = new StringBuilder();
        sb.Append($"解析出 {tables.Count} 张表、{tables.Sum(t => t.Columns.Count)} 个字段");
        foreach (var t in tables.Take(max))
            sb.Append($"\n· {t.Name}（{t.Comment}）{t.Columns.Count} 个字段");
        if (tables.Count > max) sb.Append($"\n… 还有 {tables.Count - max} 张");
        return sb.ToString();
    }
}
