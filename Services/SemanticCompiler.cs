using System.Text.RegularExpressions;
using ReportBox.Models;

namespace ReportBox.Services;

/// <summary>
/// 语义层编译器：把模板里的 {exam.patient_name} 换成医院库真实的 SQL 表达式。
///
/// 规则：
///   {exam}                → 物理表（含 schema）
///   {exam.patient_name}   → 该字段配置的表达式，{{t}} 代表本表
/// 展开后的 SQL 是标准 SQL，能直接在目标库跑，也还能手改。
/// </summary>
public static class SemanticCompiler
{
    private static readonly Regex FieldRef = new(@"\{\s*([a-z_]+)\s*\.\s*([a-z_0-9]+)\s*\}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EntityRef = new(@"\{\s*([a-z_]+)\s*\}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool HasTokens(string sql) => !string.IsNullOrEmpty(sql) && sql.Contains('{');

    /// <summary>编译。missing 收集缺失的字段中文名，用于给实施一句人话提示。</summary>
    public static string Compile(string sql, MappingProfile? profile, List<string> missing)
    {
        if (!HasTokens(sql)) return sql;

        if (profile == null)
        {
            missing.Add("尚未选择映射配置");
            return sql;
        }

        // 先处理 {entity.field}
        sql = FieldRef.Replace(sql, m =>
        {
            var entity = m.Groups[1].Value.ToLowerInvariant();
            var field = m.Groups[2].Value.ToLowerInvariant();
            var def = LogicalModel.Field(entity, field);
            var expr = profile.Entity(entity)?.Expr(field);
            if (string.IsNullOrWhiteSpace(expr))
            {
                var label = def?.Label ?? (entity + "." + field);
                if (!missing.Contains(label)) missing.Add(label);
                return "NULL";
            }
            return "(" + expr + ")";
        });

        // 再处理 {entity}
        sql = EntityRef.Replace(sql, m =>
        {
            var entity = m.Groups[1].Value.ToLowerInvariant();
            var em = profile.Entity(entity);
            if (em == null || string.IsNullOrWhiteSpace(em.Table))
            {
                var label = "实体 " + (LogicalModel.Get(entity)?.Label ?? entity);
                if (!missing.Contains(label)) missing.Add(label);
                return "/* 未映射 */ NULL";
            }
            return em.QualifiedTable;
        });

        return sql;
    }

    /// <summary>编译，缺字段直接抛业务异常，给实施一句人话。</summary>
    public static string CompileOrThrow(string sql, MappingProfile? profile)
    {
        var missing = new List<string>();
        var compiled = Compile(sql, profile, missing);
        if (missing.Count > 0)
            throw new BusinessException("以下字段还没有映射：" + string.Join("、", missing) +
                                        "。请到「映射配置」里补上，或改用原生 SQL。");
        return compiled;
    }

    /// <summary>检查某段逻辑 SQL 用到了哪些逻辑字段（模板详情页展示"需要哪些字段"）。</summary>
    public static List<string> Required(string sql)
    {
        var list = new List<string>();
        foreach (Match m in FieldRef.Matches(sql))
        {
            var label = LogicalModel.Field(m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.ToLowerInvariant())?.Label
                        ?? m.Value;
            if (!list.Contains(label)) list.Add(label);
        }
        return list;
    }
}
