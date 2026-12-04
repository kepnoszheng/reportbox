using ReportBox.Models;

namespace ReportBox.Services;

/// <summary>
/// 内置报表模板。
/// SQL 按「最常见 RIS 结构」写的，默认能在内置演示库直接跑通；
/// 到现场把表名、字段名换成自己医院的即可 —— 这也是实施导入模板后唯一必做的一步。
/// </summary>
public static class TemplateLibrary
{
    private static List<ReportParam> DateRange() => new()
    {
        new() { Name = "from", Label = "开始日期", Type = "date", Default = "-30" },
        new() { Name = "to", Label = "结束日期", Type = "date", Default = "today" }
    };

    public static List<ReportTemplate> All() => new()
    {
        new ReportTemplate
        {
            Code = "tpl-doctor-workload",
            Name = "医生工作量",
            Category = "工作量",
            Description = "按报告医生统计报告数、阳性数与平均书写时长。改 Doctor/Report 表名即可用于自院。",
            Params = DateRange(),
            SqlText = """
                -- 医生工作量：报告数 / 阳性数 / 平均书写分钟
                SELECT d.Name               AS 报告医生,
                       COUNT(*)             AS 报告数,
                       SUM(r.IsPositive)    AS 阳性数,
                       ROUND(AVG(r.WriteMinutes), 1) AS 平均书写分钟
                FROM Report r
                JOIN Doctor d ON d.Id = r.AuthorId
                WHERE date(r.SubmitTime) BETWEEN @from AND @to
                GROUP BY d.Name
                ORDER BY 报告数 DESC
                """
        },
        new ReportTemplate
        {
            Code = "tpl-auditor-workload",
            Name = "审核医生工作量",
            Category = "工作量",
            Description = "按审核医生统计审核例数，单独统计、不与书写量相加。",
            Params = DateRange(),
            SqlText = """
                SELECT d.Name            AS 审核医生,
                       COUNT(*)          AS 审核数,
                       SUM(r.ModifyCount) AS 退改次数
                FROM Report r
                JOIN Doctor d ON d.Id = r.AuditorId
                WHERE date(r.AuditTime) BETWEEN @from AND @to
                GROUP BY d.Name
                ORDER BY 审核数 DESC
                """
        },
        new ReportTemplate
        {
            Code = "tpl-dept-volume",
            Name = "申请科室开单量",
            Category = "运营",
            Description = "按申请科室统计开单量与急诊占比，用于评估科室检查需求。",
            Params = DateRange(),
            SqlText = """
                SELECT p.Name                     AS 申请科室,
                       COUNT(*)                   AS 开单量,
                       SUM(e.IsEmergency)         AS 急诊数,
                       ROUND(100.0 * SUM(e.IsEmergency) / COUNT(*), 1) AS 急诊占比
                FROM Exam e
                JOIN Dept p ON p.Id = e.DeptId
                WHERE date(e.ExamTime) BETWEEN @from AND @to
                GROUP BY p.Name
                ORDER BY 开单量 DESC
                """
        },
        new ReportTemplate
        {
            Code = "tpl-modality-volume",
            Name = "设备检查量与阳性率",
            Category = "运营",
            Description = "按设备类型统计检查量与阳性率，判断工作难度与设备负荷。",
            Params = DateRange(),
            SqlText = """
                SELECT e.Modality  AS 设备类型,
                       COUNT(*)    AS 检查量,
                       SUM(CASE WHEN r.IsPositive = 1 THEN 1 ELSE 0 END) AS 阳性数,
                       ROUND(100.0 * SUM(CASE WHEN r.IsPositive = 1 THEN 1 ELSE 0 END) / COUNT(*), 1) AS 阳性率
                FROM Exam e
                LEFT JOIN Report r ON r.ExamId = e.Id
                WHERE date(e.ExamTime) BETWEEN @from AND @to
                GROUP BY e.Modality
                ORDER BY 检查量 DESC
                """
        },
        new ReportTemplate
        {
            Code = "tpl-emergency-tat",
            Name = "急诊报告时效",
            Category = "质控",
            Description = "急诊报告的出报告时长与超时（>60 分钟）统计，用于质控考核。",
            Params = DateRange(),
            SqlText = """
                SELECT e.Modality                                              AS 设备类型,
                       SUM(CASE WHEN e.IsEmergency = 1 THEN 1 ELSE 0 END)      AS 急诊量,
                       ROUND(AVG(CASE WHEN e.IsEmergency = 1 THEN r.WriteMinutes END), 1) AS 急诊平均分钟,
                       SUM(CASE WHEN e.IsEmergency = 1 AND r.WriteMinutes > 60 THEN 1 ELSE 0 END) AS 急诊超60分钟
                FROM Exam e
                JOIN Report r ON r.ExamId = e.Id
                WHERE date(e.ExamTime) BETWEEN @from AND @to
                GROUP BY e.Modality
                ORDER BY 急诊量 DESC
                """
        },
        new ReportTemplate
        {
            Code = "tpl-monthly-trend",
            Name = "月度检查量趋势",
            Category = "趋势",
            Description = "按月统计检查量，看业务量涨跌。换 Oracle 时把 substr 换成 TO_CHAR(ExamTime,'YYYY-MM')。",
            Params = DateRange(),
            SqlText = """
                SELECT substr(e.ExamTime, 1, 7) AS 月份,
                       COUNT(*)                 AS 检查量
                FROM Exam e
                WHERE date(e.ExamTime) BETWEEN @from AND @to
                GROUP BY 月份
                ORDER BY 月份
                """
        },
        new ReportTemplate
        {
            Code = "tpl-age-dist",
            Name = "患者年龄段分布",
            Category = "分析",
            Description = "按年龄段统计检查人数，用于体检、筛查类业务的客群分析。",
            Params = DateRange(),
            SqlText = """
                SELECT CASE WHEN Age < 18 THEN '18岁以下'
                            WHEN Age < 40 THEN '18-39岁'
                            WHEN Age < 60 THEN '40-59岁'
                            ELSE '60岁以上' END AS 年龄段,
                       COUNT(*) AS 人数
                FROM Exam
                WHERE date(ExamTime) BETWEEN @from AND @to
                GROUP BY 年龄段
                ORDER BY 人数 DESC
                """
        },
        new ReportTemplate
        {
            Code = "tpl-doctor-detail",
            Name = "报告明细清单",
            Category = "明细",
            Description = "逐条报告明细，可用于抽查、导出给科主任核对。",
            Params = DateRange(),
            SqlText = """
                SELECT e.ExamNo       AS 检查号,
                       e.PatientName  AS 患者,
                       e.Gender       AS 性别,
                       e.Age          AS 年龄,
                       e.Modality     AS 设备,
                       da.Name        AS 报告医生,
                       du.Name        AS 审核医生,
                       CASE WHEN r.IsPositive = 1 THEN '阳性' ELSE '阴性' END AS 结果,
                       r.SubmitTime   AS 提交时间,
                       r.AuditTime    AS 审核时间
                FROM Report r
                JOIN Exam e   ON e.Id = r.ExamId
                LEFT JOIN Doctor da ON da.Id = r.AuthorId
                LEFT JOIN Doctor du ON du.Id = r.AuditorId
                WHERE date(r.SubmitTime) BETWEEN @from AND @to
                ORDER BY r.SubmitTime DESC
                """
        }
    };
}
