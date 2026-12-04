# ReportBox · 医院报表工具（独立版）

一个能带到医院现场部署的独立报表工具：实施连上医院数据库，写 SQL 或用可视化拖字段，保存成报表，之后网页打开就是表格，能导出 Excel。

不依赖 RIS/HIS 主程序，单独一个 exe，自带元数据库。

## 它解决什么问题

医院里「临时统计个数据」的需求永远有：科主任想看本月各医生工作量、院长想看设备利用率、质控科想看急诊超时。这类需求走研发排期要几周，写死在产品里又不灵活。

ReportBox 的思路是把定义报表的能力交给实施：

- **会写 SQL 的实施**：直接写、试运行、保存；
- **不会写 SQL 的实施**：选表 → 勾字段 → 设条件 → 自动生成 SQL，生成后还能手改；
- **完全不想动脑的**：从模板库导入，改表名就能用。

## 快速开始

```bash
dotnet run --urls http://localhost:5020
```

打开 http://localhost:5020 ，账号 `admin` / `admin123`（在 `appsettings.json` 里改）。

首次启动会做两件事：

1. 建立自带元数据库 `reportbox.db`（存数据源配置和报表定义）；
2. 生成演示库 `demo.db` 并导入 4 张报表，**没有医院库也能跑通全流程**。

## 支持的数据库

| 类型 | 驱动 | 连接串示例 |
|---|---|---|
| SQL Server | Microsoft.Data.SqlClient | `Server=10.0.0.10;Database=RIS;User Id=ris_reader;Password=***;TrustServerCertificate=True` |
| Oracle | Oracle.ManagedDataAccess.Core | `User Id=ris_reader;Password=***;Data Source=10.0.0.10:1521/ORCL` |
| MySQL | MySqlConnector | `Server=10.0.0.10;Port=3306;Database=ris;User ID=ris_reader;Password=***` |
| PostgreSQL | Npgsql | `Host=10.0.0.10;Port=5432;Database=ris;Username=ris_reader;Password=***` |
| SQLite | Microsoft.Data.Sqlite | `Data Source=demo.db` |

驱动是分开引用的，用不到哪个库也不影响其他库。加一个新库只需要在 `DbFactory` 里加一个分支。

## 三种建报表的方式

### 1. 写 SQL

左侧编辑器写语句，参数用 `@from`、`@to`，右侧立刻出现参数输入框（默认值支持 `today`、`-30`、`2026-01-01`）。

```sql
SELECT d.Name                        AS 报告医生,
       COUNT(*)                      AS 报告数,
       SUM(r.IsPositive)             AS 阳性数,
       ROUND(AVG(r.WriteMinutes), 1) AS 平均书写分钟
FROM Report r
JOIN Doctor d ON d.Id = r.AuthorId
WHERE date(r.SubmitTime) BETWEEN @from AND @to
GROUP BY d.Name
ORDER BY 报告数 DESC
```

中文别名直接就是表头，导出 CSV 也是中文。

### 2. 可视化拖字段

切到「可视化拖字段」页签：

1. 选表（工具会去目标库读表清单）；
2. 勾字段，填想要的表头别名，需要汇总就选 SUM/COUNT/AVG/MAX/MIN；
3. 加条件，支持 `=`、`≠`、`>`、`<`、包含、日期区间（日期区间会自动生成 `@from`/`@to` 两个参数）；
4. 点「生成 SQL」——SQL 会写回编辑器，可以继续手改。

生成的不是黑盒：SQL 就在编辑器里，看得见、改得动。这一点比纯图形化工具更实用，因为现场表结构千奇百怪，总要微调。

### 3. 模板库

内置 8 个医院常见报表：

| 模板 | 说明 |
|---|---|
| 医生工作量 | 报告数 / 阳性数 / 平均书写时长 |
| 审核医生工作量 | 审核例数、退改次数（不与书写量相加） |
| 申请科室开单量 | 开单量、急诊数、急诊占比 |
| 设备检查量与阳性率 | 检查量 + 阳性率 |
| 急诊报告时效 | 急诊量、平均分钟、超 60 分钟数 |
| 月度检查量趋势 | 按月看业务量 |
| 患者年龄段分布 | 客群结构 |
| 报告明细清单 | 逐条明细，抽查用 |

模板 SQL 按最常见的 RIS 结构（`Exam` / `Report` / `Doctor` / `Dept`）写，默认能在演示库跑通。到现场改表名字段名即可——**这是导入模板后唯一必做的事**。

## 安全设计

报表工具必然要放开 SQL，所以护栏要清楚：

| 风险 | 处理 |
|---|---|
| 非查询语句 | 剥注释和字符串字面量后，只允许 `SELECT`/`WITH` 开头、禁止分号串联，拦 `insert/update/delete/drop/alter/create/truncate/exec/attach/pragma/merge` 等 |
| 慢查询拖垮生产库 | 20 秒超时；读满 5000 行即停 |
| 注入 | 参数全部走驱动参数绑定，不拼字符串 |
| 权限过大 | **建议给报表单独开只读账号（只有 SELECT）**，这是比任何代码校验都可靠的一道防线 |

最后一条最重要。程序里的校验是防手滑，不是防恶意；真正的边界应该是数据库账号权限。

## 部署到现场

```bash
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

产出单个 exe（约 80–100 MB，自带运行时），拷到现场机器双击即可，目标机器不需要装 .NET。

带到现场需要一起带走的只有两个文件：`appsettings.json`（改账号密码）和 `reportbox.db`（已有报表定义时）。

## 目录结构

```
reportbox/
├── Program.cs                 DI、认证、启动初始化
├── Models/ReportDef.cs        实体：数据源、报表、参数
├── Services/
│   ├── DbFactory.cs           按类型建连接、Oracle 参数改写
│   ├── ReportStore.cs         元数据库 CRUD（SQLite）
│   ├── ReportExecutor.cs      执行 SQL、超时、行数上限、导出
│   ├── SqlSafety.cs           语句白名单校验、参数提取
│   ├── SchemaReader.cs        读目标库表/字段（5 种库各一套元数据查询）
│   ├── TemplateLibrary.cs     内置模板
│   └── DemoDb.cs              内置演示库
├── Controllers/               Account / Home / Report / Design / Source / Template
├── Views/                     6 个页面
└── wwwroot/css/site.css
```

## 已知局限

- 登录是单账号，没有多用户与角色（现场给实施用，够用）；
- 数据源连接串明文存在 `reportbox.db`，生产建议配合 Windows 凭据或只读账号；
- 不支持图表，只出表格（导到 Excel 再画图更快）；
- 不支持定时执行与邮件推送；
- MySQL 驱动当前为 2.3.7，有已知中危通告，上线前请升级到 2.4+ 并回归测试。

## 和商业报表工具比

润乾、帆软那类是完整产品：有图表、填报、大屏、调度、权限体系。ReportBox 只做一件事——**让实施用最低成本把一句"帮我统计下 X"变成一张能点开的网页报表**。

代价是功能少，好处是：单文件部署、无授权费用、源码可改、跟医院现有系统零耦合。内部工具、临时报表、售前演示这几类场景够用。
