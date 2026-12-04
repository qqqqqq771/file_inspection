using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Monitoring;
using FileInspection.Output;
using FileInspection.Paths;
using FileInspection.Storage;
using FileInspection.Verification;

namespace FileInspection.Ui;

/// <summary>
/// 主面板：上方是工具栏和筛选栏，中间是按进程分组的统计表，下方是所选分组的记录。
/// 读取数据库在后台线程进行；监视写入和验证各用独立的数据库连接（WAL 模式允许并发读写）。
/// "当前列表"指筛选条件 + 所选分组，验证 / 导出 / 清除都作用于它。
/// </summary>
internal sealed class MainForm : Form
{
    internal const int RecordDisplayLimit = 10_000;

    private static readonly Color ExistsColor = Color.FromArgb(0, 128, 0);
    private static readonly Color MissingColor = Color.FromArgb(200, 30, 30);
    private static readonly Color ReplacedColor = Color.FromArgb(150, 40, 170);
    private static readonly Color InaccessibleColor = Color.FromArgb(185, 110, 0);
    private static readonly Color DirectoryColor = Color.FromArgb(0, 95, 175);
    private static readonly Color RegistryColor = Color.FromArgb(0, 120, 120);
    private static readonly Color RunningColor = Color.FromArgb(0, 140, 60);
    private static readonly Color PendingColor = Color.FromArgb(200, 120, 0);

    private static readonly (string Label, ExistenceStatus[] Statuses)[] StatusChoices =
    [
        ("全部状态", []),
        ("未验证", [ExistenceStatus.Unverified]),
        ("存在", [ExistenceStatus.Exists]),
        ("已不存在", [ExistenceStatus.Missing]),
        ("已被替换", [ExistenceStatus.Replaced]),
        ("无法确认", [ExistenceStatus.Inaccessible]),
        ("已不存在或已被替换", [ExistenceStatus.Missing, ExistenceStatus.Replaced]),
    ];

    private static readonly (string Label, RecordKind[] Kinds)[] TypeChoices =
    [
        ("全部类型", []),
        ("文件", [RecordKind.File]),
        ("文件夹", [RecordKind.Directory]),
        ("注册表项", [RecordKind.RegistryKey]),
        ("注册表值", [RecordKind.RegistryValue]),
        ("文件和文件夹", [RecordKind.File, RecordKind.Directory]),
        ("注册表项和值", [RecordKind.RegistryKey, RecordKind.RegistryValue]),
    ];

    private static readonly (string Label, TimeSpan? Within)[] TimeChoices =
    [
        ("全部时间", null),
        ("最近 15 分钟", TimeSpan.FromMinutes(15)),
        ("最近 1 小时", TimeSpan.FromHours(1)),
        ("最近 24 小时", TimeSpan.FromDays(1)),
        ("最近 7 天", TimeSpan.FromDays(7)),
    ];

    private static readonly string[] GroupColumnNames =
        ["进程", "记录", "文件", "文件夹", "注册表项", "注册表值", "存在", "已不存在", "已被替换", "无法确认", "未验证", "最近记录", "程序路径"];

    private static readonly int[] GroupColumnWidths = [230, 64, 64, 64, 72, 72, 64, 72, 72, 72, 64, 112, 420];

    /// <summary>分组表中右对齐的数字列。</summary>
    private const int FirstCountColumn = 1;
    private const int LastCountColumn = 10;

    private static readonly string[] RecordColumnNames = ["时间", "类型", "状态", "进程", "PID", "路径", "验证时间"];

    private static readonly int[] RecordColumnWidths = [148, 72, 72, 150, 64, 660, 148];

    private readonly string _databasePath;
    private readonly string _settingsPath;
    private readonly UiSettings _settings;
    private readonly bool _isElevated;

    // UI 读取用的数据库连接，只在后台任务中通过 WithStore 访问
    private readonly object _storeLock = new();
    private RecordStore? _store;
    private bool _storeClosed;

    private readonly ToolStripButton _monitorButton = new("开始监视");
    private readonly ToolStripButton _settingsButton = new("监视设置…");
    private readonly ToolStripButton _verifyButton = new("验证存在性");
    private readonly ToolStripButton _refreshButton = new("刷新");
    private readonly ToolStripButton _exportButton = new("导出…");
    private readonly ToolStripButton _clearButton = new("清除记录…");
    private readonly ToolStripButton _autoRefreshButton = new("自动刷新") { CheckOnClick = true };
    private readonly ToolStripComboBox _groupModeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };

    private readonly TextBox _processBox = new();
    private readonly TextBox _pathBox = new();
    private readonly ComboBox _typeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _statusCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _timeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };

    private readonly SplitContainer _split = new();
    private readonly Label _groupHeader = new();
    private readonly Label _recordHeader = new();
    private readonly BufferedListView _groupList = new() { MultiSelect = false };
    private readonly BufferedListView _recordList = new() { VirtualMode = true };

    private readonly ToolStripStatusLabel _monitorStatus = new();
    private readonly ToolStripStatusLabel _statsStatus = new();
    private readonly ToolStripStatusLabel _scopeStatus = new();
    private readonly ToolStripStatusLabel _messageStatus = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar _progress = new() { Visible = false, Maximum = 1000 };
    private readonly ToolStripStatusLabel _databaseStatus = new() { IsLink = true };

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly Font _boldFont;

    // 视图状态
    private List<ProcessGroupSummary> _groups = [];
    private List<CreationRecord> _records = [];
    private GroupKey? _selectedGroup;
    private long _selectionTotal;
    private int _sortColumn;
    private bool _sortAscending;
    private bool _suppressEvents;
    private bool _resetRecordScroll;

    // 刷新：用户改变筛选/分组时 _viewVersion 加一，过期的查询结果不再应用
    private int _viewVersion;
    private bool _refreshRunning;
    private bool _refreshPending;

    // 监视
    private MonitorState _monitorState;
    private MonitorSession? _session;
    private CancellationTokenSource? _monitorCts;
    private Task<MonitorSession>? _monitorWorker;
    private DateTime _monitorStartedAt;
    private long _lastWritten;

    // 验证
    private CancellationTokenSource? _verifyCts;
    private Task<VerificationSummary>? _verifyWorker;
    private long _verifyDone;
    private long _verifyTotal;

    public MainForm(string databasePath, string settingsPath, bool isElevated)
    {
        _databasePath = Path.GetFullPath(databasePath);
        _settingsPath = settingsPath;
        _settings = UiSettings.Load(settingsPath);
        _isElevated = isElevated;
        _boldFont = new Font(Control.DefaultFont, FontStyle.Bold);

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = isElevated ? "FileInspection 监视面板（管理员）" : "FileInspection 监视面板";
        ClientSize = new Size(1240, 780);
        MinimumSize = new Size(820, 520);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        var toolbar = BuildToolbar();
        var filterBar = BuildFilterBar();
        BuildLists();
        var statusBar = BuildStatusBar();

        // 停靠按添加顺序的逆序处理：先加入的 Fill 控件最后布局
        Controls.Add(_split);
        Controls.Add(filterBar);
        if (!isElevated)
        {
            Controls.Add(BuildElevationBanner());
        }

        Controls.Add(toolbar);
        Controls.Add(statusBar);
        ResumeLayout(false);
        PerformLayout();

        _timer.Tick += (_, _) => OnTimerTick();
        SetMonitorState(MonitorState.Stopped);
        UpdateSortGlyphs();
    }

    private enum MonitorState
    {
        Stopped,
        Starting,
        Running,
        Stopping,
    }

    // ───────────────────────────── 测试钩子 ─────────────────────────────

    internal IReadOnlyList<ProcessGroupSummary> GroupsForTest => _groups;

    internal IReadOnlyList<CreationRecord> RecordsForTest => _records;

    internal int GroupRowCount => _groupList.Items.Count;

    internal long SelectionTotalForTest => _selectionTotal;

    internal string RecordHeaderText => _recordHeader.Text;

    /// <summary>同步查询并刷新界面（测试用，不需要消息循环）。</summary>
    internal void RefreshNowForTest() => ApplyView(LoadView(CaptureRequest()));

    internal void SelectGroupForTest(GroupKey? key)
    {
        _selectedGroup = key;
        _viewVersion++;
    }

    internal void SetFilterForTest(string process, string path, int typeIndex = 0, int statusIndex = 0, int timeIndex = 0)
    {
        _suppressEvents = true;
        try
        {
            _processBox.Text = process;
            _pathBox.Text = path;
            _typeCombo.SelectedIndex = typeIndex;
            _statusCombo.SelectedIndex = statusIndex;
            _timeCombo.SelectedIndex = timeIndex;
        }
        finally
        {
            _suppressEvents = false;
        }

        _viewVersion++;
    }

    internal RecordFilter ScopeFilterForTest() => BuildScopeFilter();

    internal bool IsRefreshIdle => !_refreshRunning;

    /// <summary>测试时显示窗口但不抢焦点。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool ShowWithoutActivationForTest { get; set; }

    protected override bool ShowWithoutActivation => ShowWithoutActivationForTest;

    // ───────────────────────────── 布局 ─────────────────────────────

    private ToolStrip BuildToolbar()
    {
        var bar = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden,
            Padding = new Padding(6, 3, 6, 3),
            RenderMode = ToolStripRenderMode.System,
        };

        _monitorButton.Font = new Font(bar.Font, FontStyle.Bold);
        _monitorButton.ToolTipText = "开始 / 停止记录文件和文件夹的创建（需要管理员权限）";
        _settingsButton.ToolTipText = "设置只记录 / 不记录的路径和进程";
        _verifyButton.ToolTipText = "检查当前列表中的记录现在是否还存在（只读取属性，不打开文件）";
        _refreshButton.ToolTipText = "重新读取记录（F5）";
        _exportButton.ToolTipText = "把当前列表中的记录导出为 CSV 或 JSON";
        _clearButton.ToolTipText = "从数据库删除当前列表中的记录（不影响磁盘上的文件）";
        _autoRefreshButton.ToolTipText = "监视时有新记录自动刷新";
        _groupModeCombo.ToolTipText = "按程序（exe）或按进程实例（PID + 启动时间）分组";

        _groupModeCombo.Items.AddRange(new object[] { "按程序分组", "按进程实例分组" });
        _groupModeCombo.SelectedIndex = _settings.GroupMode == GroupMode.Instance ? 1 : 0;
        _groupModeCombo.AutoSize = false;
        _groupModeCombo.Width = 130;
        _autoRefreshButton.Checked = _settings.AutoRefresh;

        _monitorButton.Click += (_, _) => ToggleMonitoring();
        _settingsButton.Click += (_, _) => EditMonitorSettings();
        _verifyButton.Click += (_, _) => VerifyCurrentList();
        _refreshButton.Click += (_, _) => RequestRefresh();
        _exportButton.Click += (_, _) => ExportCurrentList();
        _clearButton.Click += (_, _) => ClearCurrentList();
        _autoRefreshButton.CheckedChanged += (_, _) =>
        {
            _settings.AutoRefresh = _autoRefreshButton.Checked;
            SaveSettings();
        };
        _groupModeCombo.SelectedIndexChanged += (_, _) =>
        {
            _settings.GroupMode = _groupModeCombo.SelectedIndex == 1 ? GroupMode.Instance : GroupMode.Image;
            _selectedGroup = null;
            SaveSettings();
            OnViewChanged();
        };

        _groupModeCombo.Alignment = ToolStripItemAlignment.Right;
        _autoRefreshButton.Alignment = ToolStripItemAlignment.Right;

        bar.Items.AddRange(
        [
            _monitorButton,
            _settingsButton,
            new ToolStripSeparator(),
            _verifyButton,
            _refreshButton,
            new ToolStripSeparator(),
            _exportButton,
            _clearButton,
            _groupModeCombo,
            _autoRefreshButton,
        ]);
        return bar;
    }

    private Control BuildElevationBanner()
    {
        var banner = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = false,
            BackColor = Color.FromArgb(255, 246, 214),
            Padding = new Padding(8, 3, 8, 3),
        };

        var label = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 3, 12, 3),
            Text = "当前未以管理员身份运行：可以查看、筛选、验证和导出记录；开始监视需要管理员权限。",
        };

        var button = new Button { Text = "以管理员身份重新启动", AutoSize = true, FlatStyle = FlatStyle.System };
        button.HandleCreated += (_, _) => NativeUi.ShowShieldIcon(button);
        button.Click += (_, _) => RestartElevated();

        banner.Controls.Add(label);
        banner.Controls.Add(button);
        return banner;
    }

    private Control BuildFilterBar()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            Padding = new Padding(6, 5, 6, 3),
        };

        _processBox.Width = 170;
        _processBox.PlaceholderText = "如 chrome, explorer";
        _pathBox.Width = 290;
        _pathBox.PlaceholderText = @"如 D:\work、*\Downloads\* 或 HKCU\Software";

        _typeCombo.Items.AddRange(TypeChoices.Select(c => (object)c.Label).ToArray());
        _statusCombo.Items.AddRange(StatusChoices.Select(c => (object)c.Label).ToArray());
        _timeCombo.Items.AddRange(TimeChoices.Select(c => (object)c.Label).ToArray());
        _typeCombo.Width = 120;
        _statusCombo.Width = 150;
        _timeCombo.Width = 110;
        _typeCombo.SelectedIndex = 0;
        _statusCombo.SelectedIndex = 0;
        _timeCombo.SelectedIndex = 0;

        var apply = new Button { Text = "筛选", AutoSize = true };
        var reset = new Button { Text = "清空筛选", AutoSize = true };
        var tips = new ToolTip();
        tips.SetToolTip(_processBox, "进程名或完整路径，可用逗号分隔多个；支持 * 和 ?。按 Enter 筛选");
        tips.SetToolTip(_pathBox, "文件路径或注册表路径（HKLM\\…、HKCU\\…）；不含通配符时匹配该路径及其下所有内容；多个用分号分隔。按 Enter 筛选");

        foreach (var box in new[] { _processBox, _pathBox })
        {
            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    OnViewChanged();
                }
            };
        }

        foreach (var combo in new[] { _typeCombo, _statusCombo, _timeCombo })
        {
            combo.SelectedIndexChanged += (_, _) =>
            {
                if (!_suppressEvents)
                {
                    OnViewChanged();
                }
            };
        }

        apply.Click += (_, _) => OnViewChanged();
        reset.Click += (_, _) => ResetFilter();

        bar.Controls.AddRange(
        [
            CreateCaption("进程"), _processBox,
            CreateCaption("路径"), _pathBox,
            CreateCaption("类型"), _typeCombo,
            CreateCaption("状态"), _statusCombo,
            CreateCaption("时间"), _timeCombo,
            apply, reset,
        ]);
        return bar;
    }

    private void BuildLists()
    {
        _split.Dock = DockStyle.Fill;
        _split.Orientation = Orientation.Horizontal;
        _split.FixedPanel = FixedPanel.Panel1;
        _split.SplitterWidth = 6;

        foreach (var (name, index) in GroupColumnNames.Select((n, i) => (n, i)))
        {
            _groupList.Columns.Add(
                name,
                GroupColumnWidths[index],
                index is >= FirstCountColumn and <= LastCountColumn ? HorizontalAlignment.Right : HorizontalAlignment.Left);
        }

        foreach (var (name, index) in RecordColumnNames.Select((n, i) => (n, i)))
        {
            _recordList.Columns.Add(name, RecordColumnWidths[index], index == 4 ? HorizontalAlignment.Right : HorizontalAlignment.Left);
        }

        _groupList.Dock = DockStyle.Fill;
        _recordList.Dock = DockStyle.Fill;
        _groupList.ItemSelectionChanged += OnGroupSelectionChanged;
        _groupList.ContextMenuStrip = BuildGroupMenu();
        _recordList.RetrieveVirtualItem += OnRetrieveRecordItem;
        _recordList.ColumnClick += OnRecordColumnClick;
        _recordList.DoubleClick += (_, _) => OpenSelectedRecordLocation();
        _recordList.KeyDown += OnRecordListKeyDown;
        _recordList.ContextMenuStrip = BuildRecordMenu();

        foreach (var header in new[] { _groupHeader, _recordHeader })
        {
            header.Dock = DockStyle.Top;
            header.AutoSize = true;
            header.Padding = new Padding(4, 6, 4, 4);
            header.Font = _boldFont;
        }

        _split.Panel1.Controls.Add(_groupList);
        _split.Panel1.Controls.Add(_groupHeader);
        _split.Panel2.Controls.Add(_recordList);
        _split.Panel2.Controls.Add(_recordHeader);
    }

    private StatusStrip BuildStatusBar()
    {
        var strip = new StatusStrip { ShowItemToolTips = true };
        _statsStatus.Visible = false;
        _scopeStatus.ToolTipText = "监视范围，可在“监视设置”中修改";
        // 路径可能很长，状态栏只显示缩略形式，完整路径放在提示中
        _databaseStatus.Text = "数据库：" + TextWidth.Truncate(_databasePath, 48);
        _databaseStatus.ToolTipText = _databasePath + "\n点击在资源管理器中显示数据库文件";
        _databaseStatus.Click += (_, _) => OpenInExplorer(_databasePath);
        UpdateScopeStatus();

        strip.Items.AddRange([_monitorStatus, _statsStatus, _scopeStatus, _messageStatus, _progress, _databaseStatus]);
        return strip;
    }

    private ContextMenuStrip BuildRecordMenu()
    {
        var menu = new ContextMenuStrip();
        var open = new ToolStripMenuItem("打开所在位置", null, (_, _) => OpenSelectedRecordLocation()) { ShortcutKeyDisplayString = "Enter" };
        var copy = new ToolStripMenuItem("复制路径", null, (_, _) => CopySelectedPaths()) { ShortcutKeyDisplayString = "Ctrl+C" };
        var verify = new ToolStripMenuItem("验证所选记录", null, (_, _) => VerifySelectedRecords());
        var delete = new ToolStripMenuItem("删除所选记录…", null, (_, _) => DeleteSelectedRecords()) { ShortcutKeyDisplayString = "Del" };
        var byProcess = new ToolStripMenuItem("只看此进程", null, (_, _) => FilterBySelectedProcess());
        var byFolder = new ToolStripMenuItem("只看此文件夹下", null, (_, _) => FilterBySelectedFolder());
        menu.Items.AddRange([open, copy, new ToolStripSeparator(), verify, delete, new ToolStripSeparator(), byProcess, byFolder]);
        menu.Opening += (_, e) =>
        {
            int count = _recordList.SelectedIndices.Count;
            if (count == 0)
            {
                e.Cancel = true;
                return;
            }

            open.Enabled = byProcess.Enabled = byFolder.Enabled = count == 1;
            bool registry = count == 1 && SelectedRecords() is [{ IsRegistry: true }];
            open.Text = registry ? "在注册表编辑器中打开" : "打开所在位置";
            byFolder.Text = registry ? "只看此注册表项下" : "只看此文件夹下";
            verify.Text = count == 1 ? "验证此记录" : $"验证所选 {count} 条记录";
            verify.Enabled = _verifyCts is null;
            delete.Text = count == 1 ? "删除此记录…" : $"删除所选 {count} 条记录…";
        };
        return menu;
    }

    private ContextMenuStrip BuildGroupMenu()
    {
        var menu = new ContextMenuStrip();
        var open = new ToolStripMenuItem("打开程序所在位置", null, (_, _) =>
        {
            if (SelectedGroupKey() is { ProcessPath.Length: > 0 } key)
            {
                OpenInExplorer(key.ProcessPath);
            }
        });
        var copy = new ToolStripMenuItem("复制程序路径", null, (_, _) =>
        {
            if (SelectedGroupKey() is { ProcessPath.Length: > 0 } key)
            {
                CopyText(key.ProcessPath);
            }
        });
        var filter = new ToolStripMenuItem("按此程序筛选", null, (_, _) =>
        {
            if (SelectedGroupKey() is { } key)
            {
                _processBox.Text = key.ProcessPath.Length > 0 ? key.ProcessPath : key.ProcessName;
                OnViewChanged();
            }
        });
        menu.Items.AddRange([open, copy, new ToolStripSeparator(), filter]);
        menu.Opening += (_, e) =>
        {
            var key = SelectedGroupKey();
            if (key is null)
            {
                e.Cancel = true;
                return;
            }

            open.Enabled = copy.Enabled = key.Value.ProcessPath.Length > 0;
        };
        return menu;
    }

    private static Label CreateCaption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(8, 3, 2, 3),
    };

    // ───────────────────────────── 窗体生命周期 ─────────────────────────────

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ApplyColumnWidths(_groupList, GroupColumnWidths);
        ApplyColumnWidths(_recordList, RecordColumnWidths);
        try
        {
            _split.Panel1MinSize = LogicalToDeviceUnits(90);
            _split.Panel2MinSize = LogicalToDeviceUnits(120);
            _split.SplitterDistance = LogicalToDeviceUnits(250);
        }
        catch (InvalidOperationException)
        {
            // 窗口太小时保持默认分隔位置
        }

        _timer.Start();
        RequestRefresh();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.F5)
        {
            RequestRefresh();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F && e.Control)
        {
            _processBox.Focus();
            e.Handled = true;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel)
        {
            return;
        }

        // 停止监视（停止 ETW 会话并把队列写完）和验证后再退出。后台任务不依赖 UI 线程，可以同步等待。
        _timer.Stop();
        Cursor = Cursors.WaitCursor;
        _verifyCts?.Cancel();
        _monitorCts?.Cancel();
        WaitQuietly(_verifyWorker, TimeSpan.FromSeconds(10));
        WaitQuietly(_monitorWorker, TimeSpan.FromSeconds(15));
        SaveSettings();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _boldFont.Dispose();
            lock (_storeLock)
            {
                _storeClosed = true;
                _store?.Dispose();
                _store = null;
            }
        }

        base.Dispose(disposing);
    }

    private static void WaitQuietly(Task? task, TimeSpan timeout)
    {
        try
        {
            task?.Wait(timeout);
        }
        catch (AggregateException)
        {
            // 错误已由观察者处理
        }
    }

    private void ApplyColumnWidths(ListView list, int[] logicalWidths)
    {
        for (int i = 0; i < list.Columns.Count && i < logicalWidths.Length; i++)
        {
            list.Columns[i].Width = LogicalToDeviceUnits(logicalWidths[i]);
        }
    }

    // ───────────────────────────── 查询与显示 ─────────────────────────────

    private sealed record ViewRequest(RecordFilter Filter, GroupMode Mode, GroupKey? Group, int Version);

    private sealed record ViewData(
        ViewRequest Request,
        List<ProcessGroupSummary> Groups,
        List<CreationRecord> Records,
        GroupKey? SelectedKey,
        long SelectionTotal);

    private RecordQuery CurrentQuery() => new(
        _processBox.Text,
        _pathBox.Text,
        TypeChoices[Math.Max(0, _typeCombo.SelectedIndex)].Kinds,
        StatusChoices[Math.Max(0, _statusCombo.SelectedIndex)].Statuses,
        TimeChoices[Math.Max(0, _timeCombo.SelectedIndex)].Within);

    private ViewRequest CaptureRequest() =>
        new(CurrentQuery().ToFilter(DateTime.UtcNow), _settings.GroupMode, _selectedGroup, _viewVersion);

    /// <summary>当前列表 = 筛选条件 + 所选分组。</summary>
    private RecordFilter BuildScopeFilter()
    {
        var filter = CurrentQuery().ToFilter(DateTime.UtcNow);
        if (_selectedGroup is { } key)
        {
            filter.Group = (key, _settings.GroupMode);
        }

        return filter;
    }

    private string DescribeScope() => _selectedGroup is { } key
        ? $"“{ReportPrinter.GroupTitle(key, _settings.GroupMode)}”"
        : CurrentQuery().ToFilter(DateTime.UtcNow).IsEmpty ? "全部" : "当前筛选条件下";

    private T WithStore<T>(Func<RecordStore, T> action)
    {
        lock (_storeLock)
        {
            ObjectDisposedException.ThrowIf(_storeClosed, this);
            _store ??= new RecordStore(_databasePath);
            return action(_store);
        }
    }

    private ViewData LoadView(ViewRequest request) => WithStore(store =>
    {
        var groups = store.GetGroupSummaries(request.Filter, request.Mode);
        var selected = request.Group is { } key ? groups.Find(g => g.Key == key) : null;
        var records = selected is not null
            ? store.GetGroupRecords(request.Filter, selected.Key, request.Mode, RecordDisplayLimit)
            : store.Query(request.Filter, newestFirst: true).Take(RecordDisplayLimit).ToList();
        long total = selected?.Total ?? groups.Sum(g => g.Total);
        return new ViewData(request, groups, records, selected?.Key, total);
    });

    /// <summary>用户改变了筛选、分组方式或所选分组。</summary>
    private void OnViewChanged()
    {
        _resetRecordScroll = true;
        _viewVersion++;
        RequestRefresh();
    }

    private void RequestRefresh()
    {
        if (_refreshRunning)
        {
            _refreshPending = true;
            return;
        }

        _ = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        _refreshRunning = true;
        try
        {
            do
            {
                _refreshPending = false;
                ViewRequest request;
                try
                {
                    request = CaptureRequest();
                }
                catch (ArgumentException ex)
                {
                    ShowError("筛选条件无效：" + ex.Message);
                    return;
                }

                ViewData data;
                try
                {
                    data = await Task.Run(() => LoadView(request));
                }
                catch (Exception ex)
                {
                    if (!IsDisposed)
                    {
                        ShowError("读取记录失败：" + ex.Message);
                    }

                    return;
                }

                if (IsDisposed)
                {
                    return;
                }

                // 查询期间用户又改了筛选或分组：丢弃这次结果，按新条件再查
                if (request.Version == _viewVersion)
                {
                    ApplyView(data);
                }
            }
            while (_refreshPending && !IsDisposed);
        }
        finally
        {
            _refreshRunning = false;
        }
    }

    private void ApplyView(ViewData data)
    {
        var mode = data.Request.Mode;
        _groups = data.Groups;
        _selectedGroup = data.SelectedKey;
        _selectionTotal = data.SelectionTotal;

        FillGroupList(data.Groups, mode);
        string filtered = data.Request.Filter.IsEmpty ? "" : "（已筛选）";
        _groupHeader.Text = mode == GroupMode.Instance
            ? $"按进程实例分组：{data.Groups.Count} 个实例{filtered}"
            : $"按程序分组：{data.Groups.Count} 个程序{filtered}";

        FillRecordList(data.Records);
        string title = _selectedGroup is { } key ? ReportPrinter.GroupTitle(key, mode) : "全部进程";
        _recordHeader.Text = data.Records.Count < data.SelectionTotal
            ? $"{title} 的记录：共 {data.SelectionTotal:N0} 条，显示最新 {data.Records.Count:N0} 条"
            : $"{title} 的记录：共 {data.SelectionTotal:N0} 条";
    }

    private void FillGroupList(List<ProcessGroupSummary> groups, GroupMode mode)
    {
        int top = TopIndexOf(_groupList);
        _suppressEvents = true;
        _groupList.BeginUpdate();
        try
        {
            _groupList.Items.Clear();
            var all = CreateGroupItem("（全部进程）", "", Aggregate(groups), tag: null);
            foreach (ListViewItem.ListViewSubItem sub in all.SubItems)
            {
                sub.Font = _boldFont;
            }

            _groupList.Items.Add(all);
            foreach (var group in groups)
            {
                _groupList.Items.Add(CreateGroupItem(ReportPrinter.GroupTitle(group.Key, mode), group.Key.ProcessPath, group, group.Key));
            }

            int selectedIndex = 0;
            if (_selectedGroup is { } key)
            {
                for (int i = 1; i < _groupList.Items.Count; i++)
                {
                    if (_groupList.Items[i].Tag is GroupKey k && k == key)
                    {
                        selectedIndex = i;
                        break;
                    }
                }
            }

            _groupList.Items[selectedIndex].Selected = true;
            _groupList.Items[selectedIndex].Focused = true;
        }
        finally
        {
            _groupList.EndUpdate();
            _suppressEvents = false;
        }

        if (top > 0 && top < _groupList.Items.Count && _groupList.IsHandleCreated)
        {
            _groupList.TopItem = _groupList.Items[top];
        }
    }

    private void FillRecordList(List<CreationRecord> records)
    {
        // 保留选中项和滚动位置（按记录 id），新记录插在最前面时视图不跳动
        var selectedIds = SelectedRecords().Select(r => r.Id).ToHashSet();
        long? topId = null;
        if (!_resetRecordScroll)
        {
            int top = TopIndexOf(_recordList);
            if (top > 0 && top < _records.Count)
            {
                topId = _records[top].Id;
            }
        }

        _records = records;
        SortRecords();

        _recordList.BeginUpdate();
        try
        {
            if (_recordList.IsHandleCreated)
            {
                _recordList.SelectedIndices.Clear();
            }

            _recordList.VirtualListSize = _records.Count;
            if (_recordList.IsHandleCreated && selectedIds.Count > 0)
            {
                for (int i = 0; i < _records.Count; i++)
                {
                    if (selectedIds.Contains(_records[i].Id))
                    {
                        _recordList.SelectedIndices.Add(i);
                    }
                }
            }
        }
        finally
        {
            _recordList.EndUpdate();
        }

        _recordList.Invalidate();
        if (_recordList.IsHandleCreated && _records.Count > 0)
        {
            int target = topId is long id ? _records.FindIndex(r => r.Id == id) : 0;
            if (target >= 0)
            {
                try
                {
                    _recordList.TopItem = _recordList.Items[target];
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    _recordList.EnsureVisible(target);
                }
            }
        }

        _resetRecordScroll = false;
    }

    private static int TopIndexOf(ListView list)
    {
        if (!list.IsHandleCreated || (list.VirtualMode ? list.VirtualListSize : list.Items.Count) == 0)
        {
            return 0;
        }

        try
        {
            return list.TopItem?.Index ?? 0;
        }
        catch (ArgumentException)
        {
            return 0;
        }
    }

    private static ProcessGroupSummary Aggregate(IReadOnlyList<ProcessGroupSummary> groups) => new()
    {
        Key = default,
        Total = groups.Sum(g => g.Total),
        Files = groups.Sum(g => g.Files),
        Directories = groups.Sum(g => g.Directories),
        RegistryKeys = groups.Sum(g => g.RegistryKeys),
        RegistryValues = groups.Sum(g => g.RegistryValues),
        Exists = groups.Sum(g => g.Exists),
        Missing = groups.Sum(g => g.Missing),
        Replaced = groups.Sum(g => g.Replaced),
        Inaccessible = groups.Sum(g => g.Inaccessible),
        Unverified = groups.Sum(g => g.Unverified),
        FirstUtc = groups.Count == 0 ? default : groups.Min(g => g.FirstUtc),
        LastUtc = groups.Count == 0 ? default : groups.Max(g => g.LastUtc),
    };

    private static ListViewItem CreateGroupItem(string title, string processPath, ProcessGroupSummary s, object? tag)
    {
        var item = new ListViewItem(title)
        {
            Tag = tag,
            UseItemStyleForSubItems = false,
            ToolTipText = processPath.Length > 0 ? processPath : title,
        };

        AddCount(item, s.Total, null);
        AddCount(item, s.Files, null);
        AddCount(item, s.Directories, null);
        AddCount(item, s.RegistryKeys, null);
        AddCount(item, s.RegistryValues, null);
        AddCount(item, s.Exists, ExistsColor);
        AddCount(item, s.Missing, MissingColor);
        AddCount(item, s.Replaced, ReplacedColor);
        AddCount(item, s.Inaccessible, InaccessibleColor);
        AddCount(item, s.Unverified, null);
        item.SubItems.Add(s.Total > 0 ? ReportPrinter.FormatLocal(s.LastUtc, "MM-dd HH:mm:ss") : "");
        item.SubItems.Add(processPath);
        return item;
    }

    private static void AddCount(ListViewItem item, long value, Color? color)
    {
        var sub = item.SubItems.Add(value.ToString("N0"));
        if (value == 0)
        {
            sub.ForeColor = SystemColors.GrayText;
        }
        else if (color is { } c)
        {
            sub.ForeColor = c;
        }
    }

    private void OnRetrieveRecordItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _records.Count)
        {
            e.Item = new ListViewItem(new string[RecordColumnNames.Length]);
            return;
        }

        var r = _records[e.ItemIndex];
        var item = new ListViewItem(ReportPrinter.FormatLocal(r.TimeUtc))
        {
            UseItemStyleForSubItems = false,
            ToolTipText = r.Path,
        };

        var type = item.SubItems.Add(ReportPrinter.TypeLabel(r.Kind));
        if (r.IsDirectory)
        {
            type.ForeColor = DirectoryColor;
        }
        else if (r.IsRegistry)
        {
            type.ForeColor = RegistryColor;
        }

        item.SubItems.Add(r.Status.ToLabel()).ForeColor = StatusColor(r.Status);
        item.SubItems.Add(r.ProcessName);
        item.SubItems.Add(r.ProcessId.ToString());
        item.SubItems.Add(r.Path);
        item.SubItems.Add(r.VerifiedUtc is { } verified ? ReportPrinter.FormatLocal(verified) : "");
        e.Item = item;
    }

    private static Color StatusColor(ExistenceStatus status) => status switch
    {
        ExistenceStatus.Exists => ExistsColor,
        ExistenceStatus.Missing => MissingColor,
        ExistenceStatus.Replaced => ReplacedColor,
        ExistenceStatus.Inaccessible => InaccessibleColor,
        _ => SystemColors.GrayText,
    };

    private void OnGroupSelectionChanged(object? sender, ListViewItemSelectionChangedEventArgs e)
    {
        if (_suppressEvents || !e.IsSelected)
        {
            return;
        }

        GroupKey? key = e.Item?.Tag is GroupKey k ? k : null;
        if (key != _selectedGroup)
        {
            _selectedGroup = key;
            OnViewChanged();
        }
    }

    private GroupKey? SelectedGroupKey() =>
        _groupList.SelectedItems.Count > 0 && _groupList.SelectedItems[0].Tag is GroupKey key ? key : null;

    private void OnRecordColumnClick(object? sender, ColumnClickEventArgs e)
    {
        if (_sortColumn == e.Column)
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortColumn = e.Column;
            _sortAscending = e.Column is not (0 or 6); // 时间默认从新到旧
        }

        var selectedIds = SelectedRecords().Select(r => r.Id).ToHashSet();
        SortRecords();
        UpdateSortGlyphs();
        if (_recordList.IsHandleCreated)
        {
            _recordList.SelectedIndices.Clear();
            for (int i = 0; i < _records.Count; i++)
            {
                if (selectedIds.Contains(_records[i].Id))
                {
                    _recordList.SelectedIndices.Add(i);
                }
            }
        }

        _recordList.Invalidate();
    }

    private void SortRecords()
    {
        Comparison<CreationRecord> compare = _sortColumn switch
        {
            1 => (a, b) => a.Kind.CompareTo(b.Kind),
            2 => (a, b) => a.Status.CompareTo(b.Status),
            3 => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName),
            4 => (a, b) => a.ProcessId.CompareTo(b.ProcessId),
            5 => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            6 => (a, b) => Nullable.Compare(a.VerifiedUtc, b.VerifiedUtc),
            _ => (a, b) => a.TimeUtc.CompareTo(b.TimeUtc),
        };

        bool ascending = _sortAscending;
        _records.Sort((a, b) =>
        {
            int c = compare(a, b);
            if (c == 0)
            {
                c = a.Id.CompareTo(b.Id);
            }

            return ascending ? c : -c;
        });
    }

    private void UpdateSortGlyphs()
    {
        for (int i = 0; i < _recordList.Columns.Count; i++)
        {
            _recordList.Columns[i].Text = i == _sortColumn
                ? RecordColumnNames[i] + (_sortAscending ? " ▲" : " ▼")
                : RecordColumnNames[i];
        }
    }

    private List<CreationRecord> SelectedRecords()
    {
        var result = new List<CreationRecord>();
        if (!_recordList.IsHandleCreated)
        {
            return result;
        }

        foreach (int index in _recordList.SelectedIndices)
        {
            if (index >= 0 && index < _records.Count)
            {
                result.Add(_records[index]);
            }
        }

        return result;
    }

    private void ResetFilter()
    {
        _suppressEvents = true;
        try
        {
            _processBox.Clear();
            _pathBox.Clear();
            _typeCombo.SelectedIndex = 0;
            _statusCombo.SelectedIndex = 0;
            _timeCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressEvents = false;
        }

        OnViewChanged();
    }

    // ───────────────────────────── 监视 ─────────────────────────────

    private void ToggleMonitoring()
    {
        if (_monitorCts is null)
        {
            StartMonitoring();
        }
        else
        {
            StopMonitoring();
        }
    }

    private void StartMonitoring()
    {
        if (!_isElevated)
        {
            if (MessageBox.Show(
                    this,
                    "开始监视需要管理员权限（ETW 内核事件只对管理员开放）。\n\n是否以管理员身份重新启动面板？",
                    "需要管理员权限",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information) == DialogResult.Yes)
            {
                RestartElevated();
            }

            return;
        }

        if (EtwCreationMonitor.SessionExists()
            && MessageBox.Show(
                this,
                $"检测到已存在的监视会话 {EtwCreationMonitor.SessionName}（可能是命令行 monitor 正在运行，或上次异常退出遗留）。\n\n"
                + "继续将接管该会话，另一个实例会停止接收事件。是否继续？",
                "监视会话已存在",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        MonitorFilter filter;
        try
        {
            filter = _settings.ToMonitorFilter();
        }
        catch (ArgumentException ex)
        {
            ShowError("监视设置无效：" + ex.Message, dialog: true);
            return;
        }

        var cts = new CancellationTokenSource();
        _monitorCts = cts;
        _lastWritten = 0;
        SetMonitorState(MonitorState.Starting);
        ShowMessage("正在启动监视…");

        string databasePath = _databasePath;
        var worker = Task.Run(async () =>
        {
            using var store = new RecordStore(databasePath);
            var session = new MonitorSession(store, filter, onRecord: null, onWriteError: ex => PostToUi(() => ShowError("写入数据库失败：" + ex.Message)));
            Volatile.Write(ref _session, session);
            await session.RunAsync(() => PostToUi(OnMonitorStarted), cts.Token).ConfigureAwait(false);
            return session;
        });

        _monitorWorker = worker;
        _ = ObserveMonitorAsync(worker, cts);
    }

    private void OnMonitorStarted()
    {
        if (_monitorState != MonitorState.Starting)
        {
            return;
        }

        _monitorStartedAt = DateTime.Now;
        SetMonitorState(MonitorState.Running);
        var session = Volatile.Read(ref _session);
        if (session is null)
        {
            ShowMessage("监视已开始。");
            return;
        }

        string text = $"监视已开始：已识别 {session.Resolver.Mappings.Count} 个卷、{session.Processes.Count} 个进程，范围：{_settings.DescribeScope()}";
        if (session.Filter.Monitors(MonitorTargets.Registry) && !session.CanResolvePreopenedKeys)
        {
            ShowError(text + "。注意：无法读取系统句柄表，监视开始前已打开的注册表项上的写入将无法识别。");
        }
        else
        {
            ShowMessage(text);
        }
    }

    private void StopMonitoring()
    {
        if (_monitorCts is null || _monitorCts.IsCancellationRequested)
        {
            return;
        }

        SetMonitorState(MonitorState.Stopping);
        ShowMessage("正在停止监视…");
        _monitorCts.Cancel();
    }

    private async Task ObserveMonitorAsync(Task<MonitorSession> worker, CancellationTokenSource cts)
    {
        MonitorSession? session = null;
        string? error = null;
        try
        {
            session = await worker;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        bool stoppedByUser = cts.IsCancellationRequested;
        cts.Dispose();
        _monitorCts = null;
        _monitorWorker = null;
        Volatile.Write(ref _session, null);
        if (IsDisposed)
        {
            return;
        }

        SetMonitorState(MonitorState.Stopped);
        if (error is not null)
        {
            ShowError("监视失败：" + error, dialog: true);
        }
        else if (session is not null)
        {
            var stats = session.Statistics;
            string text = $"监视已停止：运行 {DateTime.Now - _monitorStartedAt:hh\\:mm\\:ss}，收到事件 {stats.Received:N0} 条，写入 {session.Written:N0} 条";
            if (!stoppedByUser)
            {
                text += "（ETW 会话被其他程序停止）";
            }

            if (stats.EventsLost > 0)
            {
                text += $"；警告：ETW 丢失事件 {stats.EventsLost:N0} 条";
            }

            if (stats.Errors > 0)
            {
                text += $"；处理出错 {stats.Errors} 次（{stats.LastError}）";
            }

            if (stats.EventsLost > 0 || stats.Errors > 0 || !stoppedByUser)
            {
                ShowError(text);
            }
            else
            {
                ShowMessage(text);
            }
        }

        RequestRefresh();
    }

    private void SetMonitorState(MonitorState state)
    {
        _monitorState = state;
        switch (state)
        {
            case MonitorState.Stopped:
                _monitorButton.Text = "开始监视";
                _monitorButton.Enabled = true;
                _monitorStatus.Text = "● 未监视";
                _monitorStatus.ForeColor = SystemColors.GrayText;
                _statsStatus.Visible = false;
                break;
            case MonitorState.Starting:
                _monitorButton.Text = "停止监视";
                _monitorButton.Enabled = true;
                _monitorStatus.Text = "● 正在启动";
                _monitorStatus.ForeColor = PendingColor;
                break;
            case MonitorState.Running:
                _monitorButton.Text = "停止监视";
                _monitorButton.Enabled = true;
                _monitorStatus.Text = "● 监视中";
                _monitorStatus.ForeColor = RunningColor;
                _statsStatus.Text = "";
                _statsStatus.Visible = true;
                break;
            case MonitorState.Stopping:
                _monitorButton.Text = "正在停止…";
                _monitorButton.Enabled = false;
                _monitorStatus.Text = "● 正在停止";
                _monitorStatus.ForeColor = PendingColor;
                break;
        }
    }

    private void OnTimerTick()
    {
        var session = Volatile.Read(ref _session);
        if (session is not null && _monitorState == MonitorState.Running)
        {
            var stats = session.Statistics;
            long written = session.Written;
            _monitorStatus.Text = $"● 监视中 {DateTime.Now - _monitorStartedAt:hh\\:mm\\:ss}";
            _statsStatus.Text = $"收到 {stats.Received:N0} · 写入 {written:N0}" + (stats.Errors > 0 ? $" · 出错 {stats.Errors}" : "");
            if (written != _lastWritten)
            {
                _lastWritten = written;
                if (_settings.AutoRefresh)
                {
                    RequestRefresh();
                }
            }
        }

        if (_verifyCts is not null && _verifyTotal > 0)
        {
            long done = Interlocked.Read(ref _verifyDone);
            _progress.Value = (int)Math.Clamp(done * _progress.Maximum / _verifyTotal, 0, _progress.Maximum);
            _messageStatus.Text = $"正在验证：{done:N0} / {_verifyTotal:N0}";
        }
    }

    private void EditMonitorSettings()
    {
        bool monitoring = _monitorCts is not null;
        using var dialog = new MonitorSettingsForm(_settings, monitoring);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        dialog.ApplyTo(_settings);
        SaveSettings();
        UpdateScopeStatus();
        ShowMessage($"监视设置已保存（{_settings.DescribeScope()}）" + (monitoring ? "，将在下次开始监视时生效。" : "。"));
    }

    private void UpdateScopeStatus()
    {
        _scopeStatus.Text = "范围：" + _settings.DescribeScope();
    }

    private void RestartElevated()
    {
        string executable = Environment.ProcessPath ?? Application.ExecutablePath;
        string arguments = $"ui --db \"{_databasePath}\"";
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // 通过 dotnet FileInspection.dll 运行时
            arguments = $"\"{typeof(MainForm).Assembly.Location}\" " + arguments;
        }

        try
        {
            // 显式传入 --db：以其他管理员账户提权时，默认数据库位置（%LOCALAPPDATA%）会变
            Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = true, Verb = "runas" });
            Close();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            ShowMessage("已取消以管理员身份启动。");
        }
        catch (Win32Exception ex)
        {
            ShowError("无法以管理员身份启动：" + ex.Message, dialog: true);
        }
    }

    // ───────────────────────────── 验证 / 导出 / 清除 ─────────────────────────────

    private void VerifyCurrentList()
    {
        if (_verifyCts is not null)
        {
            _verifyCts.Cancel();
            _verifyButton.Enabled = false;
            ShowMessage("正在取消验证…");
            return;
        }

        if (_selectionTotal == 0)
        {
            ShowMessage("当前列表中没有可验证的记录。");
            return;
        }

        var filter = BuildScopeFilter();
        _ = RunVerificationAsync(
            (store, token) => RecordVerification.VerifyAll(store, filter, onProgress: n => Interlocked.Exchange(ref _verifyDone, n), token: token),
            _selectionTotal,
            DescribeScope());
    }

    private void VerifySelectedRecords()
    {
        var selected = SelectedRecords();
        if (selected.Count == 0 || _verifyCts is not null)
        {
            return;
        }

        _ = RunVerificationAsync((store, token) => RecordVerification.VerifyRecords(store, selected, token), selected.Count, "所选");
    }

    private async Task RunVerificationAsync(Func<RecordStore, CancellationToken, VerificationSummary> work, long total, string scope)
    {
        using var cts = new CancellationTokenSource();
        _verifyCts = cts;
        _verifyTotal = total;
        Interlocked.Exchange(ref _verifyDone, 0);
        _verifyButton.Text = "取消验证";
        _progress.Value = 0;
        _progress.Visible = true;
        ShowMessage($"正在验证{scope}的 {total:N0} 条记录…");

        string databasePath = _databasePath;
        var worker = Task.Run(() =>
        {
            using var store = new RecordStore(databasePath);
            return work(store, cts.Token);
        });
        _verifyWorker = worker;

        try
        {
            var summary = await worker;
            if (!IsDisposed)
            {
                ShowMessage(DescribeVerification(summary));
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                ShowError("验证失败：" + ex.Message, dialog: true);
            }
        }
        finally
        {
            _verifyCts = null;
            _verifyWorker = null;
            if (!IsDisposed)
            {
                _verifyButton.Text = "验证存在性";
                _verifyButton.Enabled = true;
                _progress.Visible = false;
                RequestRefresh();
            }
        }
    }

    internal static string DescribeVerification(VerificationSummary s)
    {
        string head = s.Cancelled ? $"验证已取消，已完成 {s.Total:N0} 条" : $"验证完成：{s.Total:N0} 条";
        return $"{head}（存在 {s.CountOf(ExistenceStatus.Exists):N0}，已不存在 {s.CountOf(ExistenceStatus.Missing):N0}，"
            + $"已被替换 {s.CountOf(ExistenceStatus.Replaced):N0}，无法确认 {s.CountOf(ExistenceStatus.Inaccessible):N0}），"
            + $"状态有变化 {s.Changed:N0} 条，用时 {s.Elapsed.TotalSeconds:F1} 秒";
    }

    private async void ExportCurrentList()
    {
        if (_selectionTotal == 0)
        {
            ShowMessage("当前列表中没有可导出的记录。");
            return;
        }

        var filter = BuildScopeFilter();
        using var dialog = new SaveFileDialog
        {
            Title = "导出记录",
            Filter = "CSV 文件（可用 Excel 打开）|*.csv|JSON 文件|*.json",
            DefaultExt = "csv",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = $"FileInspection-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string path = dialog.FileName;
        var format = dialog.FilterIndex == 2 ? ExportFormat.Json : RecordExporter.FormatFromPath(path);
        _exportButton.Enabled = false;
        ShowMessage("正在导出…");
        try
        {
            string databasePath = _databasePath;
            long count = await Task.Run(() =>
            {
                using var store = new RecordStore(databasePath);
                using var stream = File.Create(path);
                return RecordExporter.Write(stream, store.Query(filter), format);
            });
            ShowMessage($"已导出 {count:N0} 条记录到 {path}");
        }
        catch (Exception ex)
        {
            ShowError("导出失败：" + ex.Message, dialog: true);
        }
        finally
        {
            _exportButton.Enabled = true;
        }
    }

    private async void ClearCurrentList()
    {
        if (_selectionTotal == 0)
        {
            ShowMessage("当前列表中没有可清除的记录。");
            return;
        }

        var filter = BuildScopeFilter();
        string scope = DescribeScope();
        if (MessageBox.Show(
                this,
                $"确定从数据库删除{scope}的 {_selectionTotal:N0} 条记录吗？\n\n此操作不能撤销（不影响磁盘上的文件本身）。",
                "清除记录",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        await DeleteAsync(store => store.Delete(filter));
    }

    private async void DeleteSelectedRecords()
    {
        var ids = SelectedRecords().Select(r => r.Id).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        if (MessageBox.Show(
                this,
                $"确定从数据库删除所选的 {ids.Count:N0} 条记录吗？\n\n此操作不能撤销（不影响磁盘上的文件本身）。",
                "删除记录",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        await DeleteAsync(store => store.Delete(ids));
    }

    private async Task DeleteAsync(Func<RecordStore, int> delete)
    {
        try
        {
            int deleted = await Task.Run(() => WithStore(delete));
            ShowMessage($"已删除 {deleted:N0} 条记录。");
        }
        catch (Exception ex)
        {
            ShowError("删除失败：" + ex.Message, dialog: true);
        }

        RequestRefresh();
    }

    // ───────────────────────────── 记录操作 ─────────────────────────────

    private void OnRecordListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.C)
        {
            CopySelectedPaths();
            e.Handled = true;
        }
        else if (e.Control && e.KeyCode == Keys.A)
        {
            NativeUi.SelectAll(_recordList);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            OpenSelectedRecordLocation();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Delete)
        {
            DeleteSelectedRecords();
            e.Handled = true;
        }
    }

    private void OpenSelectedRecordLocation()
    {
        if (SelectedRecords() is [var record])
        {
            if (record.IsRegistry)
            {
                OpenInRegistryEditor(record);
            }
            else
            {
                OpenInExplorer(record.Path);
            }
        }
    }

    private void CopySelectedPaths()
    {
        var paths = SelectedRecords().Select(r => r.Path).ToList();
        if (paths.Count > 0)
        {
            CopyText(string.Join(Environment.NewLine, paths));
            ShowMessage(paths.Count == 1 ? "已复制路径。" : $"已复制 {paths.Count} 个路径。");
        }
    }

    private void FilterBySelectedProcess()
    {
        if (SelectedRecords() is [var record])
        {
            _processBox.Text = record.ProcessPath.Length > 0 ? record.ProcessPath : record.ProcessName;
            OnViewChanged();
        }
    }

    private void FilterBySelectedFolder()
    {
        if (SelectedRecords() is [var record])
        {
            _pathBox.Text = ContainerOf(record);
            OnViewChanged();
        }
    }

    /// <summary>记录所在的文件夹或注册表项：文件/文件夹/项为上一级，值为所在的项。</summary>
    internal static string ContainerOf(CreationRecord record) => record.Kind switch
    {
        RecordKind.RegistryValue => RegistryPath.KeyPathOf(record),
        RecordKind.RegistryKey => RegistryPath.Parent(record.Path) ?? record.Path,
        _ => Path.GetDirectoryName(record.Path) ?? record.Path,
    };

    private void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException ex)
        {
            ShowError("复制失败（剪贴板被占用）：" + ex.Message);
        }
    }

    /// <summary>在资源管理器中定位；对象已不存在时打开最近的上级文件夹。</summary>
    private void OpenInExplorer(string path)
    {
        if (!PathUtil.IsDosAbsolute(path))
        {
            ShowError("该路径无法在资源管理器中打开：" + path);
            return;
        }

        try
        {
            if (FileProbe.Probe(path).Kind == ProbeKind.Found)
            {
                StartExplorer($"/select,\"{path}\"");
                return;
            }

            string? parent = Path.GetDirectoryName(path);
            while (parent is not null && FileProbe.Probe(parent).Kind != ProbeKind.Found)
            {
                parent = Path.GetDirectoryName(parent);
            }

            if (parent is null)
            {
                ShowError("该路径及其上级文件夹都已不存在：" + path);
                return;
            }

            StartExplorer($"\"{parent}\"");
            ShowMessage($"“{path}”已不存在，已打开最近的上级文件夹。");
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or PathTooLongException)
        {
            ShowError("无法打开资源管理器：" + ex.Message);
        }
    }

    private static void StartExplorer(string arguments) =>
        Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true })?.Dispose();

    private const string RegeditSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit";

    /// <summary>
    /// 在注册表编辑器中定位到记录所在的项（值记录定位到所在的项）；项已不存在时定位到最近的上级。
    /// 注册表编辑器启动时会打开 LastKey 指向的项，因此先写入 LastKey，再用 -m 启动一个新实例。
    /// </summary>
    private void OpenInRegistryEditor(CreationRecord record)
    {
        string? native = record.DevicePath;
        while (native is not null && RegistryProbe.Probe(native, null).Kind == ProbeKind.NotFound)
        {
            int last = native.LastIndexOf('\\');
            native = last > RegistryPath.UserRoot.Length ? native[..last] : null;
        }

        string? longForm = native is null ? null : RegistryPath.ToLongForm(RegistryPath.ToFriendly(native));
        if (longForm is null)
        {
            ShowError("该注册表路径无法在注册表编辑器中打开：" + record.Path);
            return;
        }

        try
        {
            using (var settings = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegeditSettingsKey))
            {
                // 沿用现有 LastKey 的根节点名称（不同语言的系统分别是 "Computer"、"计算机" 等）
                string? previous = settings.GetValue("LastKey") as string;
                int rootEnd = previous?.IndexOf(@"\HKEY_", StringComparison.OrdinalIgnoreCase) ?? -1;
                string computer = rootEnd > 0 ? previous![..rootEnd] : "Computer";
                settings.SetValue("LastKey", computer + "\\" + longForm);
            }

            Process.Start(new ProcessStartInfo("regedit.exe", "-m") { UseShellExecute = true })?.Dispose();
            string target = RegistryPath.ToFriendly(native!);
            string keyPath = record.Kind == RecordKind.RegistryValue ? RegistryPath.KeyPathOf(record) : record.Path;
            if (!string.Equals(target, keyPath, StringComparison.OrdinalIgnoreCase))
            {
                ShowMessage($"“{keyPath}”已不存在，已定位到最近的上级项 {target}。");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 提示中选择了"否"
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            ShowError("无法打开注册表编辑器：" + ex.Message);
        }
    }

    // ───────────────────────────── 辅助 ─────────────────────────────

    private void ShowMessage(string text)
    {
        _messageStatus.ForeColor = SystemColors.ControlText;
        _messageStatus.Text = text;
        _messageStatus.ToolTipText = text;
    }

    private void ShowError(string text, bool dialog = false)
    {
        _messageStatus.ForeColor = MissingColor;
        _messageStatus.Text = text;
        _messageStatus.ToolTipText = text;
        if (dialog)
        {
            MessageBox.Show(this, text, "FileInspection", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SaveSettings()
    {
        try
        {
            _settings.Save(_settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("保存设置失败：" + ex.Message);
        }
    }

    /// <summary>从后台线程切回 UI 线程执行；窗口已关闭时忽略。</summary>
    private void PostToUi(Action action)
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        try
        {
            BeginInvoke(action);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 窗口正在关闭
        }
    }

    private static class NativeUi
    {
        private const int BCM_SETSHIELD = 0x160C;
        private const int LVM_SETITEMSTATE = 0x102B;
        private const int LVIS_SELECTED = 0x2;

        /// <summary>按钮上显示 UAC 盾牌图标（需要 FlatStyle.System）。</summary>
        public static void ShowShieldIcon(Button button) => SendMessage(button.Handle, BCM_SETSHIELD, IntPtr.Zero, 1);

        /// <summary>虚拟列表全选：对索引 -1 设置选中状态会作用于全部项。</summary>
        public static void SelectAll(ListView list)
        {
            var item = new LVITEM { stateMask = LVIS_SELECTED, state = LVIS_SELECTED };
            SendMessage(list.Handle, LVM_SETITEMSTATE, -1, ref item);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct LVITEM
        {
            public int mask;
            public int iItem;
            public int iSubItem;
            public int state;
            public int stateMask;
            public IntPtr pszText;
            public int cchTextMax;
            public int iImage;
            public IntPtr lParam;
            public int iIndent;
            public int iGroupId;
            public int cColumns;
            public IntPtr puColumns;
            public IntPtr piColFmt;
            public int iGroup;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, nint wParam, ref LVITEM lParam);
    }
}
