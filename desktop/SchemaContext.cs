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
        var sb = new StringBuilder();
        var names = new List<string>();

        // ① 已经按字典认好的实体主表：直接告诉模型"就用这两张"。
        //    真实字典里 ICNRIS_UIS_EXAM / ICNRIS_EXAM / ICNRIS_PIS_EXAM / ICNRIS_EIS_EXAM_BW
        //    都是"检查表"，光看表名谁也不知道该用哪张，只有映射知道。
        var anchored = new List<string>();
        if (profile != null)
        {
            foreach (var em in profile.Entities.Where(e => !string.IsNullOrWhiteSpace(e.Table)))
            {
                List<string> cols;
                try { cols = reader.Columns(src, em.Table); } catch { continue; }
                if (cols.Count == 0) continue;

                var label = LogicalModel.Get(em.Entity)?.Label ?? em.Entity;
                var tableComment = reader.ColumnComment(src, em.Table, cols[0]);
                var dict = reader as DictSchemaReader;
                var tComment = dict?.Find(em.Table)?.Comment ?? "";

                names.Add(em.Table);
                anchored.Add(em.Table);
                sb.AppendLine($"表 {em.Table}（{label}{(tComment.Length > 0 ? "：" + tComment : "")}，共 {cols.Count} 列）");

                // 已知字段对照是最值钱的信息：它把"报告医生"这种业务词直接绑到 CBGYSXM 上
                var known = new List<string>();
                foreach (var kv in em.Fields)
                {
                    var v = kv.Value ?? "";
                    if (!v.StartsWith("{{t}}.", StringComparison.Ordinal)) continue;   // 表达式/派生字段，不列
                    var cn = LogicalModel.Field(em.Entity, kv.Key)?.Label ?? kv.Key;
                    known.Add($"{cn}={v["{{t}}.".Length..]}");
                }
                if (known.Count > 0)
                    sb.AppendLine("  已认好的字段：" + string.Join("、", known.Take(20)));

                var rest = cols.Except(known.Select(k => k[(k.IndexOf('=') + 1)..]),
                                       StringComparer.OrdinalIgnoreCase).Take(30).ToList();
                if (rest.Count > 0)
                {
                    var withComment = rest.Select(c =>
                    {
                        var cm = reader.ColumnComment(src, em.Table, c);
                        return string.IsNullOrWhiteSpace(cm) ? c : $"{c}({cm})";
                    });
                    sb.AppendLine("  其他列：" + string.Join(", ", withComment));
                }
            }
        }

        // ② 只有认不出主表时才去库里按关键词捞
        var all = new List<SchemaReader.TableInfo>();
        try { all = reader.Tables(src); } catch { /* 连不上就只用已有的 */ }

        if (anchored.Count < 2)
        {
            var wanted = new List<string>();
            foreach (var (words, tables) in Map)
                if (words.Any(w => question.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    wanted.AddRange(tables);

            var picked = new List<SchemaReader.TableInfo>();
            foreach (var t in all)
            {
                if (picked.Count >= 3 || picked.Count + anchored.Count >= 4) break;
                var n = t.Name.ToUpperInvariant();
                if (!wanted.Any(w => n.Contains(w))) continue;
                // 同名的兄弟表（只差子系统前缀）一律不要：那是别的院的库，表有但语义不一样
                if (anchored.Any(a => SameTail(a, t.Name))) continue;
                picked.Add(t);
            }

            foreach (var t in picked)
            {
                List<string> cols;
                try { cols = reader.Columns(src, t.Name); } catch { continue; }
                if (cols.Count == 0) continue;
                names.Add(t.Name);
                var shown = cols.Take(40).ToList();
                sb.AppendLine($"表 {t.Name}（{cols.Count} 列）：{string.Join(", ", shown)}" +
                              (cols.Count > shown.Count ? " ..." : ""));
            }
        }

        return (sb.ToString().TrimEnd(), names);
    }

    /// <summary>
    /// 两张表的"尾巴"是不是同一个词（ICNRIS_UIS_EXAM 和 ICNRIS_EXAM 都是 EXAM）。
    /// 医院里十几个子系统各有一张 EXAM 表，按名字选必错。
    /// </summary>
    private static bool SameTail(string a, string b)
    {
        static string Tail(string s)
        {
            var parts = s.Split(new[] { '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? "" : parts[^1].ToUpperInvariant();
        }
        var ta = Tail(a);
        return ta.Length > 2 && ta == Tail(b);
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
