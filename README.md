# ReportBox

**医院 RIS 报表工具：实施说一句话，AI 写 SQL，出统计表，一键丢到浏览器给医生看。**

桌面 exe 是主程序，网页只是"看报表"的载体——医生要看结果时点一下「在浏览器打开」，本地起个页面，带日期筛选和 Excel 导出。

![主界面](docs/images/desktop.png)

---

## 为什么做这个

医院里"麻烦帮我把这个月的数据统计一下"的需求永远有：科主任想看各医生的报告量、质控想看急诊超时、院办想看设备利用率。走研发排期要几周，写死在产品里又不灵活。

真正麻烦的不是写 SQL，是**每换一家医院就得重写一遍**。卫宁、东软、创业、蓝网、英飞达，表名字段全不一样，同一家不同医院的版本还能再不一样。实施如果只能靠改 SQL 交付，干久了就是代码搬运工。

这个工具想解决两件事：

1. **换一家医院，报表不用重做。**
2. **不会写 SQL 的实施，也能交付报表。**

---

## 三种人，三种用法

| 谁 | 怎么用 |
|---|---|
| 医生 / 科主任 | 说人话：「这个月张三医生的报告工作量」，回车出表 |
| 会写 SQL 的实施 | 直接改下方的 SQL，点「试运行」 |
| 不会写 SQL 的实施 | 什么都不用会。12 张内置模板覆盖常见口径，说话微调就行 |

界面上就三个按钮：**试运行** / **保存为报表** / **在浏览器打开**。

---

## 怎么做到"换厂商不重做报表"

核心是一层**标准字段**，把模板和物理表隔开。

- 模板里只出现「报告医生」「阳性标记」「出报告时长」这类标准字段，永远不写 `RPT_DOC_NAME` 这种物理列名；
- 每家医院配一份对照：你们库里哪张表、哪个列，对应这些标准字段。

关键在于**这一层不让实施看见**。换到新医院，只需要点一下「库结构」：

![初始界面](docs/images/desktop-empty.png)

程序扫一遍表名和字段，自己判断哪张是检查表、哪张是报告表、患者姓名和报告医生落在哪一列。认完 12 张模板立刻可用。

演示库上的实测：**自动识别一次，12/12 张模板全部可运行，零手改。**

至于"到底是什么在翻译"，实施不需要知道。他看到的要么是能跑的报表，要么是一句普通的 SQL。

---

## AI 在这里做什么，以及被怎么管住

点「AI 设置」填三样：BaseUrl、API Key、模型名。任何 OpenAI 兼容接口都行——DeepSeek、豆包、Kimi、通义，或者本地 ollama。

![AI 设置](docs/images/ai-settings.png)

需求进去，出来是一条能跑的 SQL。中间有四道约束：

1. **只喂相关的表**：按业务词筛选，最多 6 张表、每表 40 列，不把整个库塞进上下文；
2. **限制输出形态**：强制单条 `SELECT` / `WITH`，日期用 `@from` / `@to`，列名用中文别名；
3. **执行前过安全校验**：拦 `DROP` / `DELETE` / `UPDATE` / 多语句，只能查，不能改库；
4. **失败降级**：AI 超时、报错、没配 key，自动回落到关键词匹配模板，并在对话里说明原因，不静默出错。

第 4 条很重要——医院现场网络经常不通，工具不能因为 AI 挂了就变成一块砖。

---

## 网页那一半

点「在浏览器打开」，本地起一个 Kestrel 页面（127.0.0.1 随机端口），把当前 SQL 结果渲染成表格：

![浏览器页](docs/images/browser.png)

带日期区间重查、导出 Excel/CSV、折叠查看 SQL。因为只监听本机回环地址，外网访问不到，也不占用固定端口。

---

## 连一个真实的库

右上角数据源旁边的 **＋**，填四样东西：名字、类型、连接串，然后点「测试连接」——不通就不让存，避免攒一堆连不上的数据源。

![连库与出表](docs/images/oracle-desktop.png)

保存后程序自动认一次结构，之后直接说话就能出报表。上图这一屏是连本机 Oracle 11g R2 跑出来的：4 张表、识别出 `RISDEMO.EXAM` / `RISDEMO.REPORT`、4 行结果、4 ms。

Oracle、SQL Server、MySQL、PostgreSQL、SQLite 都走同一套代码，连接串示例在对话框里直接给了。

如果现场连不上，先在命令行跑一句，比在界面上试快：

```bash
ReportBox.exe --testconn="Oracle|User Id=ris;Password=***;Data Source=10.0.0.5:1521/orcl"
```

它会依次输出：连接是否通 → 扫到多少张表 → 各表字段 → 识别出的检查表/报告表 → 拿第一张模板试跑几行。结果写在 `%AppData%\ReportBox\testconn.log`。

> 真机验证时踩到一个坑，顺手记下来：Oracle 的绑定变量名不能用保留字，SQL 里写 `:from` / `:to` 直接 `ORA-01745`。现在 Oracle 的参数统一加 `p_` 前缀，其他库不受影响。

---

## 快速开始

**方式一：产出单文件 exe**

仓库不放 80 MB 的二进制，自己打一个：

```bash
cd reportbox/desktop
dotnet publish -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true
```

产物在 `desktop/bin/Release/net10.0-windows/win-x64/publish/ReportBox.exe`，单个文件 80 MB，自带 .NET 运行时，目标机器不需要装任何环境，直接双击。

首次启动会自己在 `%AppData%\ReportBox\` 建元数据库，并生成一个 320 条检查 / 300 份报告的演示库，打开就能点。

**方式二：从源码编译**

```bash
git clone https://github.com/kepnoszheng/reportbox.git
cd reportbox/desktop
dotnet build
dotnet run
```

需要 .NET 10 SDK。

**自检**（建议在拿去客户现场之前跑一次）：

```bash
ReportBox.exe --selftest
```

不弹窗，把「建库 → 认结构 → 生成 SQL → 执行 → 起网页 → 抓页面 → 导出 CSV」整条链路跑一遍，结果写到 `%AppData%\ReportBox\selftest.log`。

---

## 实测数据

演示库，近 30 天，"这个月各医生的报告工作量"：

| 报告医生 | 报告数 | 阳性数 | 阳性率 | 平均出报告分钟 | 退改次数 |
|---|---|---|---|---|---|
| 周晓阳 | 30 | 13 | 43.3% | 140.9 | 5 |
| 李静 | 27 | 8 | 29.6% | 147.4 | 15 |
| 陈磊 | 24 | 7 | 29.2% | 133.2 | 7 |
| 赵德明 | 16 | 6 | 37.5% | 147.0 | 4 |

两个可以复核的点：

- 「平均出报告分钟」用报告提交时间减对应检查时间算，和库里原始 `WriteMinutes` 逐条对账，**0 条不一致**；
- 全新机器、删掉配置目录后重跑自检，能自己建库、自己认结构、直接出表，**开箱即用**；
- 换到真实的 Oracle 11g（完全不同的表名字段名），点一次「库结构」自动识别出 `EXAM` / `REPORT`，同一句话直接出 4 行结果，**4 ms**——这就是"换厂商不重做报表"的实际效果。

---

## 仓库结构

```
reportbox/
├── desktop/          WPF 桌面程序（主程序，产出 ReportBox.exe）
├── Models/           逻辑模型与标准字段（桌面版与网页版共用）
├── Services/         数据访问、方言、语义编译、安全校验、演示数据
├── Controllers/      网页版 MVC 控制器
├── Views/ wwwroot/   网页版页面
└── docs/
    ├── images/                    README 截图
    ├── oracle-1-create-user.sql   在 Oracle 里造一套测试库（可选）
    ├── oracle-2-create-tables.sql
    └── web-version.md             早期网页版说明
```

`docs/oracle-*.sql` 是两个小脚本，用来在 Oracle 里建一个 `risdemo` 用户和一套"厂商风格"的 RIS 表（表名大写、字段带下划线、布尔用 CHAR(1)），专门验证自动识别不是只对演示库有效。没有 Oracle 环境可以忽略。

`desktop/reportapp.csproj` 通过 `<Compile Include="..\Models\*.cs" />` 直接引用共享数据层——同一个文件既被 exe 编译，也被网页版编译，不存在两套实现走偏的问题。

支持的数据源：SQL Server、Oracle、MySQL、PostgreSQL、SQLite。连接串存在本机 `%AppData%\ReportBox\reportbox.db`（SQLite 明文，尚未加密），不会联网上传；正式部署建议给一个只读账号。

---

## 已知限制

- **只读**：所有 SQL 都过安全校验，只能查不能改；
- **单数据源**：跨库关联（HIS 在主库、RIS 在另一台）还没做；
- **自动识别靠猜**：遇到全拼音缩写或单字母命名（`BGD`、`XM`）会猜偏，需要手工在「库结构」里改一次，改完固化；
- **未做数字签名**：首次运行 Windows 可能提示"未知发布者"；
- 桌面版目前只在 Windows 上验证过。

---

## 关于网页版

这个仓库最早是一个纯网页版（MVC + 浏览器操作），后来按"实施平时不想开浏览器"的实际使用习惯，改成了桌面 exe 形态。网页版代码还在，说明见 [docs/web-version.md](docs/web-version.md)。

两种形态共享同一套数据层和模板，所以能力是对齐的。
