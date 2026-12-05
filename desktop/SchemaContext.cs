using System.Text;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

/// <summary>
/// 给 AI 准备"上下文"：不能把几百张表全丢进去（超长且不准），
/// 先按需求里的业务词筛出相关表，只把这些表的字段给模型。
/// </summary>
public static class SchemaContext
{
    /// <summary>业务词 → 表名关键词。医院里的糙表名靠这个兜。</summary>
    private static readonly (string[] Words, string[] Tables)[] Map =
    {
        (new[] { "报告", "工作量", "阳性", "阴性", "审核", "书写", "退改", "修改", "报告医生" }, new[] { "REPORT", "DIAG" }),
        (new[] { "检查", "开单", "申请", "设备", "部位", "急诊", "检查量", "例数" }, new[] { "EXAM", "STUDY", "CHECK", "APPLY" }),
        (new[] { "科室", "开单科室", "申请科室" }, new[] { "DEPT", "DEPARTMENT", "KS" }),
        (new[] { "医生", "医师", "人员", "技师" }, new[] { "DOCTOR", "USER", "STAFF", "EMPLOYEE", "YS" })
    };

    public static (string Text, List<string> Tables) Build(DataSourceDef src, SchemaReader reader,
        MappingProfile? profile, string question)
    {
        var picked = new List<SchemaReader.TableInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(SchemaReader.TableInfo t)
        {
            var key = (t.Schema + "." + t.Name).ToUpperInvariant();
            if (seen.Add(key)) picked.Add(t);
        }

        // 1. 库结构识别过的两张主表最相关，优先给
        if (profile != null)
        {
            foreach (var em in profile.Entities)
            {
                if (!string.IsNullOrWhiteSpace(em.Table))
                    Add(new SchemaReader.TableInfo(em.Schema, em.Table));
            }
        }

        // 2. 再按问题里的词去表清单里找
        var all = new List<SchemaReader.TableInfo>();
        try { all = reader.Tables(src); } catch { /* 连不上就只用已有的 */ }

        var wanted = new List<string>();
        foreach (var (words, tables) in Map)
            if (words.Any(w => question.Contains(w, StringComparison.OrdinalIgnoreCase)))
                wanted.AddRange(tables);

        foreach (var t in all)
        {
            if (picked.Count >= 6) break;
            var n = t.Name.ToUpperInvariant();
            if (wanted.Any(w => n.Contains(w))) Add(t);
        }

        // 3. 还不够就补最像业务表的几张
        if (picked.Count < 2)
        {
            foreach (var t in all)
            {
                if (picked.Count >= 3) break;
                var n = t.Name.ToUpperInvariant();
                if (n.Contains("REPORT") || n.Contains("EXAM") || n.Contains("DEPT")) Add(t);
            }
        }

        var sb = new StringBuilder();
        var names = new List<string>();
        foreach (var t in picked)
        {
            List<string> cols;
            try { cols = reader.Columns(src, t.Name); } catch { continue; }
            if (cols.Count == 0) continue;

            var label = string.IsNullOrWhiteSpace(t.Schema) ? t.Name : t.Schema + "." + t.Name;
            names.Add(t.Name);
            // 列太多的表只给前 40 个，避免把上下文撑爆
            var shown = cols.Take(40).ToList();
            sb.AppendLine($"表 {label}（{cols.Count} 列）：{string.Join(", ", shown)}" +
                          (cols.Count > shown.Count ? " ..." : ""));
        }

        return (sb.ToString().TrimEnd(), names);
    }

    /// <summary>各库的写法差异，直接告诉模型，省得它写出 SQLite 才有的函数。</summary>
    public static string DialectHint(string provider) => provider switch
    {
        DbProviders.Oracle =>
            "Oracle 语法：截月份用 TO_CHAR(col,'YYYY-MM')，日期差用 (a-b)*24*60，取整用 ROUND/NVL。",
        DbProviders.SqlServer =>
            "SQL Server 语法：截月份用 CONVERT(varchar(7), col, 120)，日期差用 DATEDIFF(minute,a,b)，空值用 ISNULL。",
        DbProviders.MySql =>
            "MySQL 语法：截月份用 DATE_FORMAT(col,'%Y-%m')，日期差用 TIMESTAMPDIFF(MINUTE,a,b)，空值用 IFNULL。",
        DbProviders.PostgreSql =>
            "PostgreSQL 语法：截月份用 TO_CHAR(col,'YYYY-MM')，日期差用 EXTRACT(EPOCH FROM (a-b))/60，空值用 COALESCE。",
        _ =>
            "SQLite 语法：截月份用 strftime('%Y-%m', col)，日期差用 (julianday(b)-julianday(a))*1440，空值用 IFNULL。"
    };
}
