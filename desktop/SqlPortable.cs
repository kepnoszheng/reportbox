using System.Text.RegularExpressions;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

/// <summary>
/// 把界面里的 SQL 变成"粘到数据库客户端就能跑"的 SQL。
///
/// 程序内部用 @from / @to 这种命名占位，Oracle 执行前会自己改成 :from 再绑定变量，
/// 但实施把 SQL 复制到 PL/SQL Developer 里，@from 是不认的，中文别名也常被嫌。
/// 这里把占位直接换成字面量日期，粘过去就能出结果。
/// </summary>
public static class SqlPortable
{
    public static string ToRunnable(string sql, string provider, IDictionary<string, string?> values)
    {
        return Regex.Replace(sql, @"@([A-Za-z_][A-Za-z0-9_]*)", m =>
        {
            var name = m.Groups[1].Value;
            var v = values.TryGetValue(name, out var x) ? x : null;
            if (string.IsNullOrWhiteSpace(v)) return "NULL";

            if (DateTime.TryParse(v, out var dt))
            {
                // Oracle 不认 '2026-11-01' 这种字符串比较（会按 NLS_DATE_FORMAT 隐式转换），显式 TO_DATE 最稳
                return provider == DbProviders.Oracle
                    ? $"TO_DATE('{dt:yyyy-MM-dd}','YYYY-MM-DD')"
                    : $"'{dt:yyyy-MM-dd}'";
            }
            return "'" + v.Replace("'", "''") + "'";
        });
    }
}
