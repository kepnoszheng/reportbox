using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

public partial class MainWindow : Window
{
    private readonly ReportStore _store;
    private readonly MappingStore _mappings;
    private SchemaReader _schema = new();
    private readonly ReportExecutor _exec = new();
    private readonly AiService _ai = new();
    private readonly ReportWebHost _web;

    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();

        _store = new ReportStore(AppEnv.Config);
        _mappings = new MappingStore(AppEnv.Config);
        _web = new ReportWebHost(_store, _exec);

        Loaded += async (_, _) => await InitAsync();

        // 本地模型一开机要几十秒把权重读进内存，别等用户点"识别"的时候才等
        _ = Task.Run(() => AiService.WarmUpAsync());
    }

    private async Task InitAsync()
    {
        try
        {
            _store.Init();
            _mappings.Init();

            SourceCombo.ItemsSource = _store.Sources();
            SourceCombo.SelectedIndex = 0;

            // 上次导入的字典一直在本地库里，启动就捡回来。
            // 库连不上、或者只有 SELECT 权限查不到系统视图时，表结构就靠它。
            var dict = _store.Dicts().FirstOrDefault();
            if (dict != null)
            {
                _schema = new FallbackSchemaReader(new SchemaReader(), dict);
                MetaText.Text = $"已带上次导入的字典：{dict.Name}（{dict.Tables.Count} 张表）";
                AddChat("ReportBox",
                    $"不用再导字典了 —— 上次那份「{dict.Name}」还在，{dict.Tables.Count} 张表、" +
                    $"{dict.Tables.Sum(t => t.Columns.Count)} 个字段；识别结果也存着，直接问就行。", false);
            }

            AddChat("ReportBox", "把需求写成一句话，我来出报表。\n例如：这个月各医生的报告工作量、按设备看阳性率、急诊报告超时的清单。", false);

            var src = CurrentSource();
            if (src != null && !_mappings.All().Any(p => p.SourceId == src.Id))
            {
                AddChat("ReportBox", "第一次用这个库，先认一下表结构（只读元数据，不改任何东西）…", false);
                await EnsureProfileAsync(src, silent: true);
            }
        }
        catch (Exception ex)
        {
            AddChat("ReportBox", "启动时出错：" + ex.Message, false);
        }
    }

    private DataSourceDef? CurrentSource() => SourceCombo.SelectedItem as DataSourceDef;

    private MappingProfile? CurrentProfile()
    {
        var src = CurrentSource();
        if (src == null) return null;
        return _mappings.All().FirstOrDefault(p => p.SourceId == src.Id) ?? _mappings.All().FirstOrDefault();
    }

    /// <summary>
    /// 存着的映射是几天前认的，字典后来又改过（比如把"阴阳性"那列补进去），
    /// 就会出现"匹配到模板，但阳性标记还没对上"这种死路 —— 提示完了也没法操作。
    /// 这里用字典重新认一遍，只补缺的，绝不改已有的。
    /// </summary>
    private MappingProfile? TopUpFromDict(MappingProfile? p, DataSourceDef src)
    {
        if (p == null) return null;
        var dict = _schema is FallbackSchemaReader f ? f.Dict : null;
        if (dict == null || dict.Tables.Count == 0) return p;

        // 只有这套映射确实是用这份字典认的才补，免得把超声字典的表塞进演示库
        var mine = p.Entities.Where(e => !string.IsNullOrWhiteSpace(e.Table)).Select(e => e.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (mine.Count == 0) return p;
        var overlap = dict.Tables.Any(t => mine.Contains(t.Name));
        if (!overlap) return p;

        var guess = ProfileGuesser.Guess(src, new DictSchemaReader(dict.Tables), p.Name, p.Code);
        bool changed = false;

        foreach (var em in guess.Entities)
        {
            var cur = p.Entities.FirstOrDefault(x => x.Entity == em.Entity);
            if (cur == null) { p.Entities.Add(em); changed = true; continue; }

            if (string.IsNullOrWhiteSpace(cur.Table) && !string.IsNullOrWhiteSpace(em.Table))
            {
                cur.Table = em.Table;
                cur.Schema = em.Schema;
                changed = true;
            }
            foreach (var kv in em.Fields)
                if (string.IsNullOrWhiteSpace(cur.Fields.GetValueOrDefault(kv.Key)))
                {
                    cur.Fields[kv.Key] = kv.Value;
                    changed = true;
                }
        }

        if (!changed) return p;
        try { _mappings.Save(p); } catch { /* 存不下也不影响本次使用 */ }
        return p;
    }

    // ---------------- 对话 ----------------

    private async void OnAsk(object sender, RoutedEventArgs e) => await AskAsync();

    private async void OnAskKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            await AskAsync();
        }
    }

    private async Task AskAsync()
    {
        if (_busy) return;
        var q = AskBox.Text.Trim();
        if (q.Length == 0) return;

        var src = CurrentSource();
        if (src == null)
        {
            AddChat("提示", "还没有数据源，先点右上角「库结构」旁边的数据源下拉看看。", false);
            return;
        }

        AddChat("我", q, true);
        AskBox.Clear();

        _busy = true;
        BtnAsk.IsEnabled = false;
        BtnAsk.Content = "生成中…";
        try
        {
            var profile = TopUpFromDict(CurrentProfile(), src);
            var ans = await Task.Run(() => _ai.AskAsync(q, src, _schema, profile));

            SqlBox.Text = ans.Sql;
            _lastRaw = ans.Raw ?? new Dictionary<string, string?>();
            AddChat("ReportBox", ans.Explain, false);

            if (!string.IsNullOrWhiteSpace(ans.Sql) && ans.Sql.TrimStart().StartsWith("--"))
            {
                MetaText.Text = "需要先识别库结构";
                return;
            }
            RunCurrent();
        }
        catch (Exception ex)
        {
            AddChat("ReportBox", "没做成：" + ex.Message, false);
        }
        finally
        {
            _busy = false;
            BtnAsk.IsEnabled = true;
            BtnAsk.Content = "生成报表";
        }
    }

    private void AddChat(string who, string text, bool user)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(user ? Color.FromRgb(0x1E, 0x29, 0x3B) : Color.FromRgb(0x33, 0x41, 0x55))
        };

        var head = new TextBlock
        {
            Text = who,
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 0, 4),
            Foreground = new SolidColorBrush(user ? Color.FromRgb(0x25, 0x63, 0xEB) : Color.FromRgb(0x94, 0xA3, 0xB8))
        };

        var panel = new StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(textBlock);

        var bubble = new Border
        {
            Child = panel,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            MaxWidth = 320,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = new SolidColorBrush(user ? Color.FromRgb(0xEF, 0xF6, 0xFF) : Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE9, 0xF0)),
            BorderThickness = new Thickness(1)
        };

        ChatList.Children.Add(bubble);
        ChatScroll.ScrollToEnd();
    }

    // ---------------- 执行 ----------------

    private void OnRun(object sender, RoutedEventArgs e) => RunCurrent();

    /// <summary>
    /// 复制一份"拿去就能跑"的 SQL：日期换成字面量，参数占位按目标库的写法。
    /// 实施常把 SQL 发给 DBA 或贴进 PL/SQL Developer，原样的 @from 那边不认。
    /// </summary>
    private void OnCopyRunSql(object sender, RoutedEventArgs e)
    {
        var sql = SqlBox.Text ?? "";
        if (sql.Trim().Length == 0) return;

        var provider = CurrentSource()?.Provider ?? DbProviders.Oracle;
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, get) in _paramGetters) values[name] = get();

        var runnable = SqlPortable.ToRunnable(sql, provider, values);
        try
        {
            Clipboard.SetText(runnable);
            AddChat("ReportBox",
                $"已复制一份可执行 SQL（{DbProviders.Label(provider)}）：日期参数换成了字面量，" +
                "粘到 PL/SQL Developer / SSMS 里直接跑就行。\n" +
                "注意：这份日期是写死的，改了区间要重新复制；程序里试运行仍然走参数。", false);
        }
        catch (Exception ex)
        {
            AddChat("ReportBox", "复制到剪贴板失败：" + ex.Message, false);
        }
    }

    private Dictionary<string, string?> _lastRaw = new();

    // ---------------- 参数条：SQL 里有 @from / @to 就自己长出来 ----------------

    private readonly List<(string Name, Func<string?> Get)> _paramGetters = new();
    private string _paramSignature = "";
    private DatePicker? _fromPicker;
    private DatePicker? _toPicker;

    private void OnSqlChanged(object sender, TextChangedEventArgs e) => RebuildParams();

    /// <summary>SQL 变了就把参数条重排；参数没变就保留已经选好的日期。</summary>
    private void RebuildParams()
    {
        var defs = BuildParams(SqlBox.Text ?? "");
        var sig = string.Join("|", defs.Select(d => d.Name + ":" + d.Type));
        if (sig == _paramSignature) return;
        _paramSignature = sig;

        _paramGetters.Clear();
        _fromPicker = null;
        _toPicker = null;
        ParamPanel.Children.Clear();

        if (defs.Count == 0)
        {
            ParamBar.Visibility = Visibility.Collapsed;
            return;
        }
        ParamBar.Visibility = Visibility.Visible;

        foreach (var d in defs)
        {
            var box = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 14, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            box.Children.Add(new TextBlock
            {
                Text = d.Label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });

            if (d.Type == "date")
            {
                var lower = d.Name.ToLowerInvariant();
                var isEnd = lower.StartsWith("to") || lower.StartsWith("end") || lower.StartsWith("until");
                var dp = new DatePicker
                {
                    Width = 132,
                    FontSize = 12,
                    SelectedDate = isEnd ? DateTime.Today : DateTime.Today.AddDays(-30)
                };
                if (isEnd) _toPicker = dp;
                else _fromPicker ??= dp;

                box.Children.Add(dp);
                _paramGetters.Add((d.Name, () => dp.SelectedDate?.ToString("yyyy-MM-dd")));
            }
            else
            {
                var tb = new TextBox
                {
                    Width = 110,
                    FontSize = 12,
                    Padding = new Thickness(6, 4, 6, 4),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE9, 0xF0))
                };
                box.Children.Add(tb);
                _paramGetters.Add((d.Name, () => tb.Text.Trim().Length == 0 ? null : tb.Text.Trim()));
            }

            ParamPanel.Children.Add(box);
        }

        if (_fromPicker != null && _toPicker != null) ParamPanel.Children.Add(QuickRanges());
    }

    /// <summary>医生最爱点的四个区间，一键填好两个日期框。</summary>
    private FrameworkElement QuickRanges()
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };

        void Add(string text, Func<(DateTime From, DateTime To)> range)
        {
            var b = new Button
            {
                Content = text,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 6, 0),
                FontSize = 11,
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE9, 0xF0))
            };
            b.Click += (_, _) =>
            {
                var (from, to) = range();
                if (_fromPicker != null) _fromPicker.SelectedDate = from;
                if (_toPicker != null) _toPicker.SelectedDate = to;
            };
            strip.Children.Add(b);
        }

        var today = DateTime.Today;
        Add("本月", () => (new DateTime(today.Year, today.Month, 1), today));
        Add("上月", () =>
        {
            var f = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
            return (f, f.AddMonths(1).AddDays(-1));
        });
        Add("近7天", () => (today.AddDays(-6), today));
        Add("近30天", () => (today.AddDays(-29), today));
        return strip;
    }

    /// <summary>把参数条上填的值收起来，交给执行器。</summary>
    private void CollectParams()
    {
        _lastRaw = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, get) in _paramGetters)
        {
            var v = get();
            if (!string.IsNullOrWhiteSpace(v)) _lastRaw[name] = v;
        }
    }

    private void RunCurrent()
    {
        var src = CurrentSource();
        var sql = SqlBox.Text.Trim();
        if (src == null) { MetaText.Text = "没有数据源"; return; }
        if (sql.Length == 0) return;

        CollectParams();

        try
        {
            var ps = BuildParams(sql);
            var result = _exec.Execute(src, sql, _lastRaw, ps);

            ResultGrid.Columns.Clear();
            for (int i = 0; i < result.Columns.Count; i++)
            {
                ResultGrid.Columns.Add(new DataGridTextColumn
                {
                    Header = result.Columns[i],
                    Binding = new Binding($"[{i}]"),
                    Width = DataGridLength.Auto
                });
            }
            ResultGrid.ItemsSource = result.Rows;

            EmptyHint.Visibility = result.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyHint.Text = "这段条件下没有数据，试试放宽日期";

            MetaText.Text = $"共 {result.Rows.Count} 行 · {result.Columns.Count} 列 · {result.ElapsedMs} ms" +
                            (result.Truncated ? "（已截断）" : "");
            RowInfo.Text = result.Rows.Count > 0 ? "可直接看，也可点右上「在浏览器打开」" : "";
        }
        catch (Exception ex)
        {
            MetaText.Text = "执行失败";
            EmptyHint.Visibility = Visibility.Visible;
            EmptyHint.Text = ex.Message;
            ResultGrid.ItemsSource = null;
            ResultGrid.Columns.Clear();
        }
    }

    private static List<ReportParam> BuildParams(string sql)
    {
        var list = new List<ReportParam>();
        foreach (var name in SqlSafety.ExtractParams(sql))
        {
            var lower = name.ToLowerInvariant();
            var isDate = lower.Contains("date") || lower.StartsWith("from") || lower.StartsWith("to")
                         || lower.StartsWith("end") || lower.StartsWith("start");
            var isEnd = lower.StartsWith("to") || lower.StartsWith("end");
            list.Add(new ReportParam
            {
                Name = name,
                Label = isDate ? (isEnd ? "结束日期" : "开始日期") : name,
                Type = isDate ? "date" : "text",
                Default = isDate ? (isEnd ? "today" : "-30") : null
            });
        }
        return list;
    }

    // ---------------- 保存 / 打开网页 ----------------

    private void OnSaveReport(object sender, RoutedEventArgs e)
    {
        var src = CurrentSource();
        var sql = SqlBox.Text.Trim();
        if (src == null || sql.Length == 0) { MetaText.Text = "先有 SQL"; return; }

        var name = InputDialog.Show(this, "保存为报表", "给这张报表起个名字（医生看的名字）", "我的报表");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            var code = "rpt-" + DateTime.Now.ToString("yyMMddHHmmss");
            _store.Save(new ReportDef
            {
                Code = code,
                Name = name.Trim(),
                Category = "常用",
                Description = "",
                SourceId = src.Id,
                SqlText = sql,
                ParamJson = _store.ParamsJson(BuildParams(sql)),
                IsPublished = true
            });
            MetaText.Text = $"已保存「{name.Trim()}」，以后「在浏览器打开」的目录里都能看到";
            AddChat("ReportBox", $"已保存报表「{name.Trim()}」。要给别人看，点右上「在浏览器打开」。", false);

            var saved = _store.Get(code);
            if (saved != null && MessageBox.Show(this, "已保存。现在去设计这张表的版式（标题、列、列宽、合计、页眉页脚）？",
                    "版式设计", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                OpenDesign(saved.Id);
            }
        }
        catch (Exception ex)
        {
            MetaText.Text = "保存失败：" + ex.Message;
        }
    }

    private void OnDesign(object sender, RoutedEventArgs e) => OpenDesign(null);

    private void OpenDesign(int? reportId)
    {
        try
        {
            var url = reportId.HasValue ? _web.DesignUrl(reportId.Value) : _web.DesignIndexUrl();
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            MetaText.Text = "版式设计已打开：" + url;
        }
        catch (Exception ex)
        {
            MetaText.Text = "打开失败：" + ex.Message;
            MessageBox.Show(this, "打开版式设计失败：\n" + ex.Message, "提示");
        }
    }

    private void OnOpenBrowser(object sender, RoutedEventArgs e)
    {
        var src = CurrentSource();
        var sql = SqlBox.Text.Trim();
        if (src == null || sql.Length == 0) { MetaText.Text = "先有 SQL"; return; }

        try
        {
            var url = _web.Publish(GuessTitle(sql), sql, src.Id, BuildParams(sql));
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            MetaText.Text = "已在浏览器打开：" + url;
        }
        catch (Exception ex)
        {
            MetaText.Text = "打开失败：" + ex.Message;
            MessageBox.Show(this, "本地网页服务启动失败：\n" + ex.Message +
                                  "\n\n如果是安全软件拦截，允许本程序监听本机端口即可。", "提示");
        }
    }

    // ---------------- 离线包：这台机器出 SQL，那台机器出报表 ----------------

    /// <summary>把当前 SQL（如果已有版式就一起带上）打包成一个文件，带到内网去执行。</summary>
    private void OnExportPack(object sender, RoutedEventArgs e)
    {
        var sql = SqlBox.Text.Trim();
        if (sql.Length == 0) { MetaText.Text = "先有 SQL 才能打包"; return; }

        var src = CurrentSource();
        var saved = _store.Reports();

        // 一张还是全部：上线一个模块常常十几张一起交
        var scope = MessageBoxResult.No;
        if (saved.Count > 0 && sql.Length > 0)
        {
            scope = MessageBox.Show(this,
                $"导出的范围？\n\n「是」＝ 只导当前这一张\n「否」＝ 已保存的 {saved.Count} 张一起打包成报表集",
                "导出范围", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (scope == MessageBoxResult.Cancel) return;
        }

        var all = scope == MessageBoxResult.No && saved.Count > 0;

        var name = InputDialog.Show(this, all ? "导出报表集" : "导出离线包",
            all ? "报表集名字（内网导入时显示）" : "报表名字（内网导入后就用这个名字）",
            all ? "报表集 " + DateTime.Now.ToString("yyyy-MM-dd") : GuessTitle(sql));
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            var profile = src == null ? null : _mappings.All().FirstOrDefault(p => p.SourceId == src.Id);

            if (all)
            {
                var packs = saved.Select(r => PackService.Build(
                    r.Name, r.SqlText, r.LayoutJson, r.ParamJson, src, _schema, r.Description)).ToList();
                var bundle = PackService.BuildBundle(name.Trim(), packs, profile);

                var dlg0 = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "保存报表集",
                    FileName = SafeFileName(name.Trim()) + ".rbpack",
                    Filter = "ReportBox 报表包/集 (*.rbpack)|*.rbpack|所有文件 (*.*)|*.*"
                };
                if (dlg0.ShowDialog() != true) return;
                PackService.SaveBundle(bundle, dlg0.FileName);

                var withLayout = packs.Count(p => !string.IsNullOrWhiteSpace(p.LayoutJson));
                AddChat("ReportBox",
                    $"已导出报表集「{name.Trim()}」：{packs.Count} 张报表，涉及 {bundle.TableCount} 张表，" +
                    $"{withLayout} 张带版式。\n" +
                    (profile != null ? $"字段对照「{profile.Name}」也一起打包了。\n" : "") +
                    "拷到内网机器，「导入包」一次全部就位。", false);
                MetaText.Text = "已导出报表集：" + dlg0.FileName;
                return;
            }

            // 单张：同一条 SQL 若已经设计过版式，自动带进去
            var same = saved.FirstOrDefault(r => r.SqlText.Trim() == sql && !string.IsNullOrWhiteSpace(r.LayoutJson));
            var layout = same?.LayoutJson ?? "";
            var paramJson = _store.ParamsJson(BuildParams(sql));

            var pack = PackService.Build(name.Trim(), sql, layout, paramJson, src, _schema,
                same != null ? $"版式取自「{same.Name}」" : "默认版式");
            var bundle1 = PackService.BuildBundle(name.Trim(), new[] { pack }, profile);

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "保存报表包",
                FileName = SafeFileName(name.Trim()) + ".rbpack",
                Filter = "ReportBox 报表包/集 (*.rbpack)|*.rbpack|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            PackService.SaveBundle(bundle1, dlg.FileName);

            var tables = pack.Tables.Count == 0 ? "没认出表名" : string.Join("、", pack.Tables.Select(t => t.Table));
            AddChat("ReportBox",
                $"已导出「{name.Trim()}」。\n依赖的表：{tables}\n" +
                (layout.Length > 0 ? "版式已一起打包。\n" : "没找到对应版式，导入端会用默认版式。\n") +
                "把这个 .rbpack 拷到内网机器，用「导入包」打开，校验过表结构就能跑。", false);
            MetaText.Text = "已导出报表包：" + dlg.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：\n" + ex.Message, "提示");
        }
    }

    /// <summary>在内网机器上导入报表包/集：先核对表结构，再落成可执行的报表。</summary>
    private void OnImportPack(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入报表包",
            Filter = "ReportBox 报表包/集 (*.rbpack)|*.rbpack|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var bundle = PackService.LoadAny(dlg.FileName);
            if (bundle.Reports.Count == 0) { MetaText.Text = "包里没有报表"; return; }

            if (PackService.HashOf(bundle) != bundle.Hash)
                AddChat("ReportBox", "提示：这个包导出后被改过（指纹不符），按现在的内容执行。", false);

            var src = CurrentSource();
            var problems = PackService.Verify(bundle, src == null ? null : _schema, src);

            var what = bundle.Reports.Count == 1 ? $"报表「{bundle.Name}」" : $"报表集「{bundle.Name}」（{bundle.Reports.Count} 张）";

            if (problems.Count > 0)
            {
                var msg = $"导入前核对了一下 {what}：\n\n· " + string.Join("\n· ", problems) +
                          "\n\n仍要导入吗？（导入后可以改 SQL 适配）";
                if (MessageBox.Show(this, msg, "表结构对不上", MessageBoxButton.YesNo, MessageBoxImage.Warning)
                    != MessageBoxResult.Yes) return;
            }

            // 包里带了字段对照，而当前库还没识别过，就顺手装上
            var importedProfile = false;
            if (bundle.ProfileJson.Length > 0 && src != null &&
                _mappings.All().All(p => p.SourceId != src.Id))
            {
                if (MessageBox.Show(this,
                        $"包里带了字段对照「{bundle.ProfileName}」，当前数据源还没有。\n装上吗？（省掉重新识别）",
                        "字段对照", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    var p = System.Text.Json.JsonSerializer.Deserialize<MappingProfile>(bundle.ProfileJson);
                    if (p != null)
                    {
                        p.Id = 0;
                        p.SourceId = src.Id;
                        p.Code = "profile-" + src.Id + "-pack";
                        _mappings.Save(p);
                        importedProfile = true;
                    }
                }
            }

            var stamp = DateTime.Now.ToString("yyMMddHHmmss");
            var i = 0;
            foreach (var rep in bundle.Reports)
            {
                i++;
                _store.Save(new ReportDef
                {
                    Code = "rpt-" + stamp + (i > 1 ? "-" + i : ""),
                    Name = rep.Name,
                    Category = rep.Category,
                    Description = rep.Note,
                    SourceId = src?.Id ?? 0,
                    SqlText = rep.SqlText,
                    ParamJson = rep.ParamJson,
                    LayoutJson = rep.LayoutJson,
                    IsPublished = true
                });
            }

            var first = bundle.Reports[0];
            SqlBox.Text = first.SqlText;

            var sb = new StringBuilder();
            sb.Append($"已导入 {what}。");
            if (importedProfile) sb.Append("字段对照也装上了。");
            sb.Append('\n').Append(problems.Count == 0
                ? "表结构对得上，可以直接跑。"
                : $"有 {problems.Count} 处要留意：{problems[0]}");
            AddChat("ReportBox", sb.ToString(), false);
            MetaText.Text = $"已导入 {bundle.Reports.Count} 张报表";

            if (MessageBox.Show(this, "现在试运行第一张，看看能不能出数？", "试运行",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                RunCurrent();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：\n" + ex.Message, "提示");
        }
    }

    private static string SafeFileName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length == 0 ? "report" : s;
    }

    private static string GuessTitle(string sql)    {
        // 模板第一行注释常写成「标题：指标 / 指标 / 指标」，网页大标题只留前半句，
        // 否则会被 20 字截断成「...：报告数 / 阳性率 /」这种断尾。
        var m = System.Text.RegularExpressions.Regex.Match(sql, @"--\s*(.{2,24})");
        if (!m.Success) return "报表结果";

        var t = m.Groups[1].Value.Trim();
        var colon = t.IndexOf('：');
        if (colon >= 4) t = t[..colon];
        else
        {
            var slash = t.IndexOf(" / ", StringComparison.Ordinal);
            if (slash > 3) t = t[..slash];
        }
        return t.Trim().TrimEnd('：', ':', '/', ' ');
    }

    // ---------------- 库结构 / AI 设置 ----------------

    /// <summary>
    /// 导入医院给的数据字典。不连库也能拿到表结构和中文备注，
    /// 内网拿不到连接权限、或者客户只给文档的时候走这条。
    /// </summary>
    private void OnImportDict(object sender, RoutedEventArgs e)
    {
        var win = new DictWindow(_store) { Owner = this };
        if (win.ShowDialog() != true || win.Created == null) return;

        var d = win.Created;

        // 刚导入的这份立刻接管：后面问需求时，库连不上也能拿到表结构
        _schema = new FallbackSchemaReader(new SchemaReader(), d);

        AddChat("ReportBox",
            $"已导入数据字典「{d.Name}」：{d.Tables.Count} 张表、{d.ColumnCount} 个字段。\n" +
            "里面的中文表名和字段备注会用来认主表和对应字段，不连库也能出 SQL。", false);
        MetaText.Text = $"字典已导入：{d.Tables.Count} 张表";

        var src = CurrentSource();
        if (src == null) return;

        var ask = AppEnv.Ai.Ready
            ? "现在用这份字典识别表结构吗？\n\n「是」= 让本地模型判断（中文备注理解得更好）\n「否」= 用规则识别（拼音 + 中文备注打分，不调模型）"
            : "现在用这份字典识别表结构吗？\n没配 AI 接口，走规则识别（拼音 + 中文备注打分）。";
        var answer = MessageBox.Show(this, ask, "识别方式", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;

        var useAi = AppEnv.Ai.Ready && answer == MessageBoxResult.Yes;
        _ = RecognizeFromDictAsync(src, d, useAi);
    }

    /// <summary>
    /// 不连库，只拿字典识别映射：先跑规则（一定有的兜底），再让模型把不准的改过来。
    /// </summary>
    private async Task RecognizeFromDictAsync(DataSourceDef src, SchemaDict dict, bool useAi)
    {
        try
        {
            MetaText.Text = "正在按字典识别…";
            AddChat("ReportBox", "开始按字典识别表结构" + (useAi ? "（模型 + 规则）" : "（规则）") + "…", false);

            // 规则打底：模型失败或没配模型，至少有一套能用的映射
            var reader = new DictSchemaReader(dict.Tables);
            var ruleProfile = ProfileGuesser.Guess(src, reader, src.Name + " 库结构（字典）", "profile-" + src.Id);

            var profile = ruleProfile;
            var notes = new List<string>();
            var fromAi = false;

            if (useAi)
            {
                // 本地模型是按 token 一个一个吐的，等十几秒很正常。
                // 不显示秒数的话，界面看起来就像卡死了，用户会以为程序挂了。
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                timer.Tick += (_, _) =>
                    MetaText.Text = $"正在让本地模型判断（已 {sw.Elapsed.TotalSeconds:F0} 秒，CPU 上跑会慢一点）…";
                timer.Start();
                try
                {
                    var ai = await DictAiMapper.MapAsync(src, dict.Tables, ruleProfile);
                    profile = ai.Profile ?? ruleProfile;
                    fromAi = ai.FromAi;
                    notes.AddRange(ai.Notes);
                }
                finally
                {
                    timer.Stop();
                    MetaText.Text = $"识别完成，用时 {sw.Elapsed.TotalSeconds:F1} 秒";
                }
            }

            var old = _mappings.All().FirstOrDefault(p => p.SourceId == src.Id);
            if (old != null)
            {
                profile.Id = old.Id;
                profile.Code = old.Code;
            }
            _mappings.Save(profile);

            var mapped = profile.Entities.Where(x => !string.IsNullOrWhiteSpace(x.Table))
                .Select(x => LogicalModel.Get(x.Entity)?.Label + " → " + x.QualifiedTable);
            var count = profile.Progress();

            var sb = new StringBuilder();
            sb.Append(fromAi ? "模型认完了：" : "按字典认出来了：");
            sb.Append(mapped.Any() ? string.Join("，", mapped) : "（没认出主表）");
            sb.Append($"\n字段对照 {count.Mapped}/{count.Total}。");
            foreach (var n in notes.Take(4)) sb.Append("\n· ").Append(n);

            AddChat("ReportBox", sb.ToString(), false);
            MetaText.Text = $"已按字典识别（{(fromAi ? "模型" : "规则")}）：{count.Mapped}/{count.Total} 个字段对上";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "用字典识别失败：\n" + ex.Message, "提示");
        }
    }

    private async void OnStructure(object sender, RoutedEventArgs e)
    {
        var src = CurrentSource();
        if (src == null) return;

        if (_mappings.All().Any(p => p.SourceId == src.Id))
        {
            if (MessageBox.Show(this, "这个库已经识别过了，重新识别会覆盖现有字段对照。继续？", "确认",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        }
        await EnsureProfileAsync(src, silent: false);
    }

    private async Task EnsureProfileAsync(DataSourceDef src, bool silent)
    {
        try
        {
            BtnStruct.IsEnabled = false;
            var profile = await Task.Run(() => ProfileGuesser.Guess(src, _schema, src.Name + " 库结构",
                "profile-" + src.Id));

            var old = _mappings.All().FirstOrDefault(p => p.SourceId == src.Id);
            if (old != null)
            {
                profile.Id = old.Id;
                profile.Code = old.Code;
            }
            _mappings.Save(profile);

            var tables = profile.Entities.Where(x => !string.IsNullOrWhiteSpace(x.Table))
                .Select(x => LogicalModel.Get(x.Entity)?.Label + " → " + x.QualifiedTable);
            AddChat("ReportBox", "认出来了：" + string.Join("，", tables) + "。字段已经对上，可以直接提需求了。", false);
        }
        catch (Exception ex)
        {
            if (!silent)
                MessageBox.Show(this, "读库结构失败：\n" + ex.Message +
                                      "\n\n先确认数据源能连上（点「测试连接」）。", "提示");
        }
        finally
        {
            BtnStruct.IsEnabled = true;
        }
    }

    private void OnAiSettings(object sender, RoutedEventArgs e)
    {
        var s = AppEnv.Ai;
        var win = new Window
        {
            Title = "AI 设置",
            Width = 520,
            Height = 330,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFB)),
            ResizeMode = ResizeMode.NoResize
        };

        var panel = new StackPanel { Margin = new Thickness(18) };

        TextBox MkField(string label, string value, string hint)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                Margin = new Thickness(0, 10, 0, 4)
            });
            var tb = new TextBox
            {
                Text = value, Padding = new Thickness(8, 6, 8, 6),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE9, 0xF0))
            };
            panel.Children.Add(tb);
            panel.Children.Add(new TextBlock
            {
                Text = hint, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
                Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap
            });
            return tb;
        }

        panel.Children.Add(new TextBlock
        {
            Text = "任何 OpenAI 兼容接口都能用。填完可以直接用自然语言提需求。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
        });

        var baseUrl = MkField("接口地址 BaseUrl", s.BaseUrl,
            "DeepSeek: https://api.deepseek.com/v1 ｜ 豆包: https://ark.cn-beijing.volces.com/api/v3 ｜ 本地 ollama: http://127.0.0.1:11434/v1");
        var key = MkField("API Key", s.ApiKey, "只存在本机 %AppData%\\ReportBox\\settings.json，不上传");
        var model = MkField("模型名", s.Model, "DeepSeek 填 deepseek-chat；豆包填接入点 ID 或 doubao-pro-32k");

        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button
        {
            Content = "保存", Padding = new Thickness(16, 6, 16, 6),
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0)
        };
        cancel.Click += (_, _) => win.Close();
        ok.Click += (_, _) =>
        {
            AppEnv.SaveAi(new AiSettings
            {
                BaseUrl = baseUrl.Text.Trim(),
                ApiKey = key.Text.Trim(),
                Model = model.Text.Trim()
            });
            win.Close();
            AddChat("ReportBox", "AI 设置已保存，现在可以直接说需求了。", false);
        };
        bar.Children.Add(cancel);
        bar.Children.Add(ok);
        panel.Children.Add(bar);

        win.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        win.ShowDialog();
    }

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        // 换库时清掉结果，避免看着上一家的数字误判
        ResultGrid.ItemsSource = null;
        ResultGrid.Columns.Clear();
        EmptyHint.Visibility = Visibility.Visible;
        EmptyHint.Text = "输入一句话，或者直接改下面的 SQL 点试运行";
        MetaText.Text = "还没有执行";
    }

    private async void OnAddSource(object sender, RoutedEventArgs e)
    {
        var win = new SourceWindow(_store) { Owner = this };
        if (win.ShowDialog() != true || win.Created == null) return;

        var list = _store.Sources();
        SourceCombo.ItemsSource = list;
        var added = list.FirstOrDefault(s => s.Id == win.Created.Id) ?? list.LastOrDefault();
        if (added != null) SourceCombo.SelectedItem = added;

        AddChat("ReportBox", $"已添加「{added?.Name}」。先认一下它的表结构（只读元数据，不改任何东西）…", false);
        if (added != null) await EnsureProfileAsync(added, silent: false);
    }
}

/// <summary>一个够用的输入框，不值得为它建一个窗口类文件。</summary>
public static class InputDialog
{
    public static string? Show(Window owner, string title, string label, string defaultValue)
    {
        var win = new Window
        {
            Title = title, Width = 420, Height = 190, Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFB))
        };

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
        });

        var box = new TextBox { Text = defaultValue, Padding = new Thickness(8, 6, 8, 6) };
        panel.Children.Add(box);

        string? result = null;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button
        {
            Content = "确定", Padding = new Thickness(16, 6, 16, 6),
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0)
        };
        cancel.Click += (_, _) => win.Close();
        ok.Click += (_, _) => { result = box.Text; win.Close(); };
        bar.Children.Add(cancel);
        bar.Children.Add(ok);
        panel.Children.Add(bar);

        win.Content = panel;
        win.Loaded += (_, _) => box.Focus();
        win.ShowDialog();
        return result;
    }
}
