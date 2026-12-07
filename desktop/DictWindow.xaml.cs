using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using ReportBox.Models;
using ReportBox.Services;

namespace ReportApp;

/// <summary>
/// 导入《数据字典》的窗口：粘文本或选 CSV/TXT，解析后先预览，确认再入库。
/// 字典里带中文逻辑名和字段备注，比连库扫元数据还准。
/// </summary>
public partial class DictWindow : Window
{
    private readonly ReportStore _store;
    private List<DictTable> _tables = new();

    /// <summary>导入成功后的字典，给调用方拿去做后续（猜映射、喂模型）。</summary>
    public SchemaDict? Created { get; private set; }

    public DictWindow(ReportStore store)
    {
        InitializeComponent();
        _store = store;
        NameBox.Text = "数据字典 " + DateTime.Now.ToString("yyyy-MM-dd");
    }

    private void OnTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_tables.Count > 0) return;
        PreviewHint.Text = SourceBox.Text.Trim().Length == 0
            ? "解析结果会显示在这里"
            : "文本已就绪，点右上「解析」";
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择数据字典文件",
            Filter = "文本/表格 (*.txt;*.csv)|*.txt;*.csv|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var text = ReadTextSmart(dlg.FileName);
            var isCsv = dlg.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
            SourceBox.Text = isCsv ? "(CSV 文件，直接点解析)" : text;
            if (isCsv) ShowResult(DictParser.ParseCsvDetailed(text));
            if (string.IsNullOrWhiteSpace(NameBox.Text) || NameBox.Text.StartsWith("数据字典 "))
                NameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "读文件失败：\n" + ex.Message, "提示");
        }
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        SourceBox.Clear();
        _tables = new List<DictTable>();
        TableGrid.ItemsSource = null;
        PreviewHint.Text = "解析结果会显示在这里";
        BtnImport.IsEnabled = false;
    }

    private void OnParse(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = SourceBox.Text;
            // 从 Excel 粘过来常常是逗号分隔，两种都试一遍，取认出字段多的那种
            var byTab = DictParser.ParseDetailed(text);
            var byCsv = text.Contains(',') && !text.Contains('\t')
                ? DictParser.ParseCsvDetailed(text)
                : null;
            var best = byCsv != null && byCsv.ColumnCount > byTab.ColumnCount ? byCsv : byTab;
            ShowResult(best);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "解析失败：\n" + ex.Message, "提示");
        }
    }

    private void ShowResult(DictParseResult res)
    {
        _tables = res.Tables;
        TableGrid.ItemsSource = res.Tables;
        if (res.Tables.Count == 0)
        {
            PreviewHint.Text = string.Join("\n", res.Warnings);
            BtnImport.IsEnabled = false;
            return;
        }

        var sb = new StringBuilder(DictParser.Summary(res.Tables));
        if (res.CellPerLine)
            sb.Append("\n（读到的是「每个单元格一行」的粘贴结果，已按内容拼回表格）");

        var noComment = res.Tables.Count(t => t.Columns.All(c => c.Comment.Length == 0));
        if (noComment > 0)
            sb.Append($"\n注意：有 {noComment} 张表没有字段备注，识别会差一些。");

        foreach (var w in res.Warnings.Take(6)) sb.Append("\n⚠ ").Append(w);

        PreviewHint.Text = sb.ToString();
        BtnImport.IsEnabled = true;
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        if (_tables.Count == 0) return;
        try
        {
            var name = NameBox.Text.Trim();
            if (name.Length == 0) name = "数据字典";

            var dict = _store.SaveDict(new SchemaDict
            {
                Name = name,
                Source = SourceBox.Text.Length > 200 ? "粘贴导入" : "手工粘贴",
                Tables = _tables
            });

            Created = dict;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：\n" + ex.Message, "提示");
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>中文 Windows 上 Word 存出来的 txt 常是 GBK，UTF-8 解析失败就换一种。</summary>
    private static string ReadTextSmart(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch
            {
                return Encoding.Latin1.GetString(bytes);
            }
        }
    }
}
