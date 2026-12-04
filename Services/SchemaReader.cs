using System.Data.Common;
using ReportBox.Models;

namespace ReportBox.Services;

/// <summary>
/// 读取目标库的表与字段，供可视化构建器用。
/// 各库没有统一的 Schema API，这里按 provider 写了几段等价的元数据查询。
/// </summary>
public class SchemaReader
{
    public record TableInfo(string Schema, string Name);

    public List<TableInfo> Tables(DataSourceDef src)
    {
        var sql = src.Provider switch
        {
            DbProviders.SqlServer =>
                "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='BASE TABLE' ORDER BY TABLE_NAME",
            DbProviders.Oracle =>
                "SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE OWNER NOT IN ('SYS','SYSTEM') ORDER BY TABLE_NAME",
            DbProviders.MySql =>
                "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() ORDER BY TABLE_NAME",
            DbProviders.PostgreSql =>
                "SELECT table_schema, table_name FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY table_name",
            _ => "SELECT 'main', name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name"
        };

        var list = new List<TableInfo>();
        using var conn = DbFactory.Create(src);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 15;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new TableInfo(r.IsDBNull(0) ? "" : r.GetString(0), r.GetString(1)));
        return list;
    }

    public List<string> Columns(DataSourceDef src, string table)
    {
        var sql = src.Provider switch
        {
            DbProviders.Oracle =>
                "SELECT COLUMN_NAME FROM ALL_TAB_COLUMNS WHERE TABLE_NAME = :t ORDER BY COLUMN_ID",
            DbProviders.SqlServer =>
                "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
            DbProviders.MySql =>
                "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
            DbProviders.PostgreSql =>
                "SELECT column_name FROM information_schema.columns WHERE table_name = @t ORDER BY ordinal_position",
            _ =>
                "SELECT name FROM pragma_table_info(@t)"
        };

        var list = new List<string>();
        using var conn = DbFactory.Create(src);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 15;
        DbFactory.CreateParameter(cmd, "t", table, src.Provider);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }
}
