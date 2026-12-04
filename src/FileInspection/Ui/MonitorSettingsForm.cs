using System.Drawing;
using System.Windows.Forms;

namespace FileInspection.Ui;

/// <summary>监视范围设置：包含/排除的路径和进程，每行一个规则。</summary>
internal sealed class MonitorSettingsForm : Form
{
    private readonly TextBox _includePaths = CreateRulesBox();
    private readonly TextBox _excludePaths = CreateRulesBox();
    private readonly TextBox _includeProcesses = CreateRulesBox();
    private readonly TextBox _excludeProcesses = CreateRulesBox();
    private readonly CheckBox _includeStreams = new() { AutoSize = true, Text = "同时记录 NTFS 备用数据流（例如下载文件附带的 :Zone.Identifier）" };

    public MonitorSettingsForm(UiSettings settings, bool monitoring)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "监视设置";
        ClientSize = new Size(760, 560);
        MinimumSize = new Size(560, 420);
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ShowIcon = false;
        StartPosition = FormStartPosition.CenterParent;

        _includePaths.Text = string.Join(Environment.NewLine, settings.IncludePaths);
        _excludePaths.Text = string.Join(Environment.NewLine, settings.ExcludePaths);
        _includeProcesses.Text = string.Join(Environment.NewLine, settings.IncludeProcesses);
        _excludeProcesses.Text = string.Join(Environment.NewLine, settings.ExcludeProcesses);
        _includeStreams.Checked = settings.IncludeStreams;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(12),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(CreateCaption("只记录这些路径（留空表示全部）："), 0, 0);
        layout.Controls.Add(CreateCaption("不记录这些路径："), 1, 0);
        layout.Controls.Add(_includePaths, 0, 1);
        layout.Controls.Add(_excludePaths, 1, 1);
        layout.Controls.Add(CreateCaption("只记录这些进程（留空表示全部）："), 0, 2);
        layout.Controls.Add(CreateCaption("不记录这些进程："), 1, 2);
        layout.Controls.Add(_includeProcesses, 0, 3);
        layout.Controls.Add(_excludeProcesses, 1, 3);

        layout.Controls.Add(_includeStreams, 0, 4);
        layout.SetColumnSpan(_includeStreams, 2);

        var hint = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(3, 6, 3, 6),
            Text = "每行一个规则。* 匹配任意字符，? 匹配单个字符，不区分大小写。\n"
                + "路径不含通配符时匹配该路径及其下所有内容，例如 D:\\work；排除示例：*\\.git\\*、*\\AppData\\Local\\Temp\\*\n"
                + "进程可写名称（chrome 或 chrome.exe），含 \\ 时匹配完整路径，例如 C:\\Program Files\\*"
                + (monitoring ? "\n\n正在监视：修改将在下次开始监视时生效。" : ""),
        };
        layout.Controls.Add(hint, 0, 5);
        layout.SetColumnSpan(hint, 2);

        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(88, 0) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(88, 0) };
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 6, 0, 0),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        layout.Controls.Add(buttons, 0, 6);
        layout.SetColumnSpan(buttons, 2);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>把对话框中的内容写回设置。</summary>
    public void ApplyTo(UiSettings settings)
    {
        settings.IncludePaths = Lines(_includePaths);
        settings.ExcludePaths = Lines(_excludePaths);
        settings.IncludeProcesses = Lines(_includeProcesses);
        settings.ExcludeProcesses = Lines(_excludeProcesses);
        settings.IncludeStreams = _includeStreams.Checked;
    }

    private static List<string> Lines(TextBox box) => UiSettings.Clean(box.Lines);

    private static TextBox CreateRulesBox() => new()
    {
        Multiline = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        Dock = DockStyle.Fill,
        Font = new Font("Consolas", 10F),
    };

    private static Label CreateCaption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(3, 6, 3, 3),
    };
}
