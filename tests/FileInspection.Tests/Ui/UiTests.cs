using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Storage;
using FileInspection.Ui;

namespace FileInspection.Tests.Ui;

/// <summary>UI 面板测试（仅在 -p:EnableUI=true 时编译）。WinForms 需要在 STA 线程上运行。</summary>
public sealed class UiTests : IDisposable
{
    private static readonly DateTime T0 = DateTime.UtcNow.AddHours(-3);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fi-ui-" + Guid.NewGuid().ToString("N"));

    public UiTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "records.db");

    private string SettingsPath => Path.Combine(_directory, "ui-settings.json");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static CreationRecord Make(string name, int pid, int minute, string path, bool isDirectory = false, ExistenceStatus status = ExistenceStatus.Unverified) => new()
    {
        TimeUtc = T0.AddMinutes(minute),
        ProcessId = pid,
        ProcessName = name,
        ProcessPath = @"C:\Apps\" + name,
        ProcessStartUtc = T0.AddHours(-1).AddSeconds(pid),
        Kind = isDirectory ? RecordKind.Directory : RecordKind.File,
        Path = path,
        DevicePath = @"\Device\HarddiskVolume3" + path[2..],
        Status = status,
    };

    private void Seed()
    {
        using var store = new RecordStore(DatabasePath);
        store.Insert(
        [
            Make("chrome.exe", 10, 1, @"C:\Users\me\Downloads\a.pdf", status: ExistenceStatus.Exists),
            Make("chrome.exe", 11, 2, @"C:\Users\me\Downloads\b.crdownload", status: ExistenceStatus.Missing),
            Make("chrome.exe", 11, 3, @"C:\Users\me\Downloads\新建文件夹", isDirectory: true),
            Make("explorer.exe", 20, 4, @"C:\Users\me\Desktop\notes.txt", status: ExistenceStatus.Missing),
            Make("cmd.exe", 30, 5, @"D:\work\out.log"),
        ]);
    }

    [Fact]
    public void ShowsGroupsAndRecordsAndAppliesFilters()
    {
        Seed();
        RunSta(() =>
        {
            using var form = new MainForm(DatabasePath, SettingsPath, isElevated: false);
            form.RefreshNowForTest();

            Assert.Equal(4, form.GroupRowCount); // "全部进程" + 3 个程序
            Assert.Equal(5, form.RecordsForTest.Count);
            Assert.Equal(5, form.SelectionTotalForTest);
            Assert.Equal("cmd.exe", form.RecordsForTest[0].ProcessName); // 最新的在前
            Assert.Equal(3, form.GroupsForTest[0].Total); // 记录多的分组在前
            Assert.Equal("全部进程 的记录：共 5 条", form.RecordHeaderText);

            // 选中分组
            var chrome = form.GroupsForTest.Single(g => g.Key.ProcessName == "chrome.exe");
            form.SelectGroupForTest(chrome.Key);
            form.RefreshNowForTest();
            Assert.Equal(3, form.RecordsForTest.Count);
            Assert.All(form.RecordsForTest, r => Assert.Equal("chrome.exe", r.ProcessName));
            Assert.StartsWith("chrome.exe 的记录", form.RecordHeaderText);
            using (var store = new RecordStore(DatabasePath))
            {
                Assert.Equal(3, store.Count(form.ScopeFilterForTest()));
            }

            // 分组内再按类型筛选
            form.SetFilterForTest("", "", typeIndex: 2);
            form.RefreshNowForTest();
            Assert.True(Assert.Single(form.RecordsForTest).IsDirectory);

            // 筛选后所选分组不存在：回到全部进程
            form.SetFilterForTest("explorer", "");
            form.RefreshNowForTest();
            Assert.Equal(2, form.GroupRowCount);
            Assert.Equal("explorer.exe", Assert.Single(form.RecordsForTest).ProcessName);

            // 状态 + 路径筛选
            form.SetFilterForTest("", @"C:\Users\me\Downloads", statusIndex: 3);
            form.RefreshNowForTest();
            Assert.Equal(@"C:\Users\me\Downloads\b.crdownload", Assert.Single(form.RecordsForTest).Path);

            // "已不存在或已被替换"
            form.SetFilterForTest("", "", statusIndex: 6);
            form.RefreshNowForTest();
            Assert.Equal(2, form.RecordsForTest.Count);

            // 时间：最近 15 分钟内没有记录
            form.SetFilterForTest("", "", timeIndex: 1);
            form.RefreshNowForTest();
            Assert.Empty(form.RecordsForTest);
            Assert.Equal(1, form.GroupRowCount);
        });
    }

    [Fact]
    public void LimitsDisplayedRecords()
    {
        using (var store = new RecordStore(DatabasePath))
        {
            store.Insert(Enumerable.Range(0, MainForm.RecordDisplayLimit + 5)
                .Select(i => Make("bulk.exe", 1, 0, $@"C:\bulk\{i}.tmp"))
                .ToList());
        }

        RunSta(() =>
        {
            using var form = new MainForm(DatabasePath, SettingsPath, isElevated: true);
            form.RefreshNowForTest();
            Assert.Equal(MainForm.RecordDisplayLimit, form.RecordsForTest.Count);
            Assert.Equal(MainForm.RecordDisplayLimit + 5, form.SelectionTotalForTest);
            Assert.Contains("显示最新 10,000 条", form.RecordHeaderText);
        });
    }

    [Fact]
    public void ShowsAndClosesWithMessageLoop()
    {
        Seed();
        RunSta(() =>
        {
            using var form = new MainForm(DatabasePath, SettingsPath, isElevated: false)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000),
                ShowInTaskbar = false,
                ShowWithoutActivationForTest = true,
            };

            form.Show();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((form.RecordsForTest.Count < 5 || !form.IsRefreshIdle) && DateTime.UtcNow < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }

            Assert.Equal(5, form.RecordsForTest.Count);
            Assert.Equal(4, form.GroupRowCount);
            form.Close();
            Assert.True(form.IsDisposed);
        });

        // 关闭时保存设置
        Assert.True(File.Exists(SettingsPath));
    }

    [Fact]
    public void SettingsRoundTripAndBuildFilter()
    {
        var settings = new UiSettings
        {
            IncludePaths = [@"D:\work"],
            ExcludePaths = [@"*\.git\*", @"*\node_modules\*"],
            IncludeProcesses = ["code"],
            IncludeStreams = true,
            GroupMode = GroupMode.Instance,
            AutoRefresh = false,
        };
        settings.Save(SettingsPath);
        Assert.Contains(@"D:\\work", File.ReadAllText(SettingsPath));
        Assert.Contains("\"Instance\"", File.ReadAllText(SettingsPath));

        var loaded = UiSettings.Load(SettingsPath);
        Assert.Equal(settings.ExcludePaths, loaded.ExcludePaths);
        Assert.Equal(GroupMode.Instance, loaded.GroupMode);
        Assert.False(loaded.AutoRefresh);
        Assert.Equal("仅路径 1 项，排除路径 2 项，仅进程 1 项，含备用数据流", loaded.DescribeScope());

        var filter = loaded.ToMonitorFilter();
        Assert.True(filter.IsPathAllowed(@"D:\work\src\a.cs"));
        Assert.False(filter.IsPathAllowed(@"D:\work\.git\index"));
        Assert.False(filter.IsPathAllowed(@"E:\other.txt"));
        Assert.True(filter.IsProcessAllowed("Code.exe", null));
        Assert.Equal("全部路径和进程", new UiSettings().DescribeScope());
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("{\"IncludePaths\": null, \"GroupMode\": \"Bogus\"}")]
    public void CorruptSettingsFallBackToDefaults(string content)
    {
        File.WriteAllText(SettingsPath, content);
        var loaded = UiSettings.Load(SettingsPath);
        Assert.Empty(loaded.IncludePaths);
        Assert.Equal(GroupMode.Image, loaded.GroupMode);
        Assert.True(loaded.AutoRefresh);
    }

    [Fact]
    public void QueryBuildsRecordFilter()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var query = new RecordQuery("chrome, C:\\Apps\\*", @"D:\a; ""D:\b""; ", [RecordKind.Directory], [ExistenceStatus.Missing], TimeSpan.FromHours(1));

        var filter = query.ToFilter(now);

        Assert.Equal(2, filter.Processes.Count);
        Assert.True(filter.Processes[1].MatchesPath);
        Assert.Equal(new[] { @"D:\a", @"D:\b" }, filter.Paths.Select(p => p.Pattern));
        Assert.Equal(RecordKind.Directory, Assert.Single(filter.Kinds));
        Assert.Equal(ExistenceStatus.Missing, Assert.Single(filter.Statuses));
        Assert.Equal(now.AddHours(-1), filter.SinceUtc);
        Assert.True(RecordQuery.Empty.ToFilter(now).IsEmpty);
    }

    [Fact]
    public void SettingsDialogEditsRules()
    {
        RunSta(() =>
        {
            var original = new UiSettings { IncludePaths = [@"D:\a", @"D:\b"], ExcludeProcesses = ["svchost"] };
            using var dialog = new MonitorSettingsForm(original, monitoring: true);
            var copy = new UiSettings();
            dialog.ApplyTo(copy);
            Assert.Equal(original.IncludePaths, copy.IncludePaths);
            Assert.Equal(original.ExcludeProcesses, copy.ExcludeProcesses);
            Assert.Empty(copy.ExcludePaths);
        });
    }

    [Fact]
    public void DescribesVerificationSummary()
    {
        var summary = new Verification.VerificationSummary();
        Assert.StartsWith("验证完成：0 条", MainForm.DescribeVerification(summary));
    }

    private static CreationRecord MakeRegistry(string name, int pid, int minute, RecordKind kind, string path, string? valueName = null) => new()
    {
        TimeUtc = T0.AddMinutes(minute),
        ProcessId = pid,
        ProcessName = name,
        ProcessPath = @"C:\Apps\" + name,
        Kind = kind,
        Path = path,
        DevicePath = @"\REGISTRY\MACHINE\SOFTWARE\Vendor",
        ValueName = valueName,
    };

    [Fact]
    public void FiltersByRecordKind()
    {
        Seed();
        using (var store = new RecordStore(DatabasePath))
        {
            store.Insert(
            [
                MakeRegistry("setup.exe", 40, 6, RecordKind.RegistryKey, @"HKLM\SOFTWARE\Vendor"),
                MakeRegistry("setup.exe", 40, 7, RecordKind.RegistryValue, @"HKLM\SOFTWARE\Vendor\Path", "Path"),
                MakeRegistry("setup.exe", 40, 8, RecordKind.RegistryValue, @"HKLM\SOFTWARE\Vendor\(默认)", ""),
            ]);
        }

        RunSta(() =>
        {
            using var form = new MainForm(DatabasePath, SettingsPath, isElevated: false);
            form.RefreshNowForTest();
            Assert.Equal(8, form.RecordsForTest.Count);
            var setup = form.GroupsForTest.Single(g => g.Key.ProcessName == "setup.exe");
            Assert.Equal((0, 0, 1, 2), (setup.Files, setup.Directories, setup.RegistryKeys, setup.RegistryValues));

            form.SetFilterForTest("", "", typeIndex: 3); // 注册表项
            form.RefreshNowForTest();
            Assert.Equal(RecordKind.RegistryKey, Assert.Single(form.RecordsForTest).Kind);

            form.SetFilterForTest("", "", typeIndex: 4); // 注册表值
            form.RefreshNowForTest();
            Assert.Equal(2, form.RecordsForTest.Count);

            form.SetFilterForTest("", "", typeIndex: 5); // 文件和文件夹
            form.RefreshNowForTest();
            Assert.Equal(5, form.RecordsForTest.Count);

            form.SetFilterForTest("", "", typeIndex: 6); // 注册表项和值
            form.RefreshNowForTest();
            Assert.All(form.RecordsForTest, r => Assert.True(r.IsRegistry));

            // 路径筛选可以用长形式
            form.SetFilterForTest("", @"HKEY_LOCAL_MACHINE\SOFTWARE\Vendor");
            form.RefreshNowForTest();
            Assert.Equal(3, form.RecordsForTest.Count);
        });
    }

    [Fact]
    public void FindsContainerOfRecords()
    {
        Assert.Equal(@"C:\Users\me", MainForm.ContainerOf(Make("a.exe", 1, 0, @"C:\Users\me\a.txt")));
        Assert.Equal(@"HKLM\SOFTWARE", MainForm.ContainerOf(MakeRegistry("a.exe", 1, 0, RecordKind.RegistryKey, @"HKLM\SOFTWARE\Vendor")));
        Assert.Equal(@"HKLM\SOFTWARE\Vendor", MainForm.ContainerOf(MakeRegistry("a.exe", 1, 0, RecordKind.RegistryValue, @"HKLM\SOFTWARE\Vendor\(默认)", "")));
    }

    [Fact]
    public void SettingsKeepMonitorTargets()
    {
        var settings = new UiSettings { Targets = MonitorTargets.Registry, IncludeStreams = true };
        settings.Save(SettingsPath);
        var loaded = UiSettings.Load(SettingsPath);
        Assert.Equal(MonitorTargets.Registry, loaded.Targets);
        Assert.Equal("仅注册表", loaded.DescribeScope()); // 不监视文件时不提备用数据流
        Assert.Equal(MonitorTargets.Registry, loaded.ToMonitorFilter().Targets);
        Assert.Equal("仅文件、注册表项", new UiSettings { Targets = MonitorTargets.Files | MonitorTargets.RegistryKeys }.DescribeScope());

        // 旧版设置文件没有 Targets：默认全部；无效值也恢复为全部
        File.WriteAllText(SettingsPath, "{\"IncludePaths\": [\"D:\\\\a\"]}");
        Assert.Equal(MonitorTargets.All, UiSettings.Load(SettingsPath).Targets);
        File.WriteAllText(SettingsPath, "{\"Targets\": 0}");
        Assert.Equal(MonitorTargets.All, UiSettings.Load(SettingsPath).Targets);
    }

    [Fact]
    public void SettingsDialogEditsTargets()
    {
        RunSta(() =>
        {
            var settings = new UiSettings { Targets = MonitorTargets.Files | MonitorTargets.RegistryKeys };
            using var dialog = new MonitorSettingsForm(settings, monitoring: false);
            Assert.Equal(MonitorTargets.Files | MonitorTargets.RegistryKeys, dialog.SelectedTargets);
            Assert.True(dialog.CanAccept);

            dialog.SetTargetsForTest(MonitorTargets.None);
            Assert.False(dialog.CanAccept); // 至少选一项

            dialog.SetTargetsForTest(MonitorTargets.RegistryValues);
            Assert.True(dialog.CanAccept);
            dialog.ApplyTo(settings);
            Assert.Equal(MonitorTargets.RegistryValues, settings.Targets);
        });
    }
}
