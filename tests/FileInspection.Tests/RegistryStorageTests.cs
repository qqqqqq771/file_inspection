using System.Text;
using System.Text.Json;
using FileInspection.Cli;
using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Output;
using FileInspection.Storage;
using Microsoft.Data.Sqlite;

namespace FileInspection.Tests;

/// <summary>注册表记录的存储、筛选、导出，以及数据库从结构版本 1 的升级。</summary>
public sealed class RegistryStorageTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 3, 2, 0, 0, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fi-reg-" + Guid.NewGuid().ToString("N"));

    public RegistryStorageTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "records.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private static CreationRecord Make(RecordKind kind, string name, int minute, string path, string devicePath, string? valueName = null) => new()
    {
        TimeUtc = T0.AddMinutes(minute),
        ProcessId = 100,
        ProcessName = name,
        ProcessPath = @"C:\Apps\" + name,
        Kind = kind,
        Path = path,
        DevicePath = devicePath,
        ValueName = valueName,
    };

    private static List<CreationRecord> Sample() =>
    [
        Make(RecordKind.File, "setup.exe", 0, @"C:\Apps\x.dll", @"\Device\HarddiskVolume3\Apps\x.dll"),
        Make(RecordKind.Directory, "setup.exe", 1, @"C:\Apps\sub", @"\Device\HarddiskVolume3\Apps\sub"),
        Make(RecordKind.RegistryKey, "setup.exe", 2, @"HKLM\SOFTWARE\Vendor", @"\REGISTRY\MACHINE\SOFTWARE\Vendor"),
        Make(RecordKind.RegistryValue, "setup.exe", 3, @"HKLM\SOFTWARE\Vendor\(默认)", @"\REGISTRY\MACHINE\SOFTWARE\Vendor", ""),
        Make(RecordKind.RegistryValue, "app.exe", 4, @"HKCU\Software\App\Size", @"\REGISTRY\USER\S-1-5-21-1\Software\App", "Size"),
    ];

    [Fact]
    public void StoresAndFiltersRegistryRecords()
    {
        using var store = new RecordStore(DatabasePath);
        store.Insert(Sample());

        var all = store.Query(new RecordFilter()).ToList();
        Assert.Equal(
            new[] { RecordKind.File, RecordKind.Directory, RecordKind.RegistryKey, RecordKind.RegistryValue, RecordKind.RegistryValue },
            all.Select(r => r.Kind));
        Assert.Null(all[2].ValueName);
        Assert.Equal("", all[3].ValueName); // 默认值的名称是空字符串，不是 NULL
        Assert.Equal("Size", all[4].ValueName);
        Assert.Equal(@"\REGISTRY\MACHINE\SOFTWARE\Vendor", all[3].DevicePath);

        Assert.Equal(3, store.Count(new RecordFilter { Kinds = { RecordKind.RegistryKey, RecordKind.RegistryValue } }));
        Assert.Equal(1, store.Count(new RecordFilter { Kinds = { RecordKind.Directory } }));

        var byKey = new RecordFilter();
        byKey.Paths.Add(WildcardPattern.ForPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\Vendor"));
        Assert.Equal(2, store.Count(byKey)); // 项本身和它下面的值

        var setup = store.GetGroupSummaries(new RecordFilter(), GroupMode.Image).Single(g => g.Key.ProcessName == "setup.exe");
        Assert.Equal(4, setup.Total);
        Assert.Equal((1, 1, 1, 1), (setup.Files, setup.Directories, setup.RegistryKeys, setup.RegistryValues));
        Assert.Equal(1, setup.CountOf(RecordKind.RegistryKey));

        var accumulator = new GroupAccumulator(GroupMode.Image);
        all.ForEach(accumulator.Add);
        var accumulated = accumulator.ToList().Single(g => g.Key.ProcessName == "setup.exe");
        Assert.Equal((1, 1, 1, 1), (accumulated.Files, accumulated.Directories, accumulated.RegistryKeys, accumulated.RegistryValues));
    }

    [Fact]
    public void UpgradesVersion1Database()
    {
        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE records (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, time_utc INTEGER NOT NULL, pid INTEGER NOT NULL,
                    process_name TEXT NOT NULL, process_path TEXT NOT NULL DEFAULT '', process_start_utc INTEGER,
                    is_directory INTEGER NOT NULL, path TEXT NOT NULL, device_path TEXT NOT NULL,
                    create_options INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'unverified', verified_utc INTEGER);
                CREATE INDEX ix_records_time ON records(time_utc);
                INSERT INTO records (time_utc, pid, process_name, is_directory, path, device_path, create_options, status)
                VALUES (1, 10, 'a.exe', 0, 'C:\a.txt', '\Device\HarddiskVolume3\a.txt', 33554432, 'exists'),
                       (2, 10, 'a.exe', 1, 'C:\dir', '\Device\HarddiskVolume3\dir', 33554433, 'missing');
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        using (var store = new RecordStore(DatabasePath))
        {
            var records = store.Query(new RecordFilter()).ToList();
            Assert.Equal(new[] { RecordKind.File, RecordKind.Directory }, records.Select(r => r.Kind));
            Assert.All(records, r => Assert.Null(r.ValueName));
            Assert.Equal(ExistenceStatus.Missing, records[1].Status);

            store.Insert([Make(RecordKind.RegistryKey, "b.exe", 0, @"HKLM\SOFTWARE\B", @"\REGISTRY\MACHINE\SOFTWARE\B")]);
            Assert.Equal(1, store.Count(new RecordFilter { Kinds = { RecordKind.RegistryKey } }));
        }

        // 再次打开不会重复升级
        using (var again = new RecordStore(DatabasePath))
        {
            Assert.Equal(3, again.Count(new RecordFilter()));
        }

        using var check = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        check.Open();
        using var version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(2L, version.ExecuteScalar());
    }

    [Fact]
    public void ExportsKindAndValueName()
    {
        var records = Sample();
        using var json = new MemoryStream();
        RecordExporter.Write(json, records, ExportFormat.Json);
        using var document = JsonDocument.Parse(json.ToArray());
        var items = document.RootElement.EnumerateArray().ToList();
        Assert.Equal("dir", items[1].GetProperty("kind").GetString());
        Assert.True(items[1].GetProperty("isDirectory").GetBoolean());
        Assert.Equal("value", items[3].GetProperty("kind").GetString());
        Assert.Equal("", items[3].GetProperty("valueName").GetString());
        Assert.Equal(JsonValueKind.Null, items[2].GetProperty("valueName").ValueKind);
        Assert.Equal("", items[2].GetProperty("createDisposition").GetString());

        using var csv = new MemoryStream();
        RecordExporter.Write(csv, records, ExportFormat.Csv);
        string[] lines = Encoding.UTF8.GetString(csv.ToArray()).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("值名称", lines[0]);
        Assert.Contains(",注册表值,", lines[5]);
        Assert.EndsWith(",Size,未验证,," + @"\REGISTRY\USER\S-1-5-21-1\Software\App,", lines[5]);
    }

    [Fact]
    public void ParsesTypeAndMonitorTargetOptions()
    {
        static ParsedArgs Parse(params string[] args) => ArgParser.Parse(args, CommandSpecs.All);

        Assert.Equal(
            new[] { RecordKind.RegistryKey, RecordKind.RegistryValue },
            FilterParsing.Build(Parse("list", "--type", "key,value")).Kinds.Order());
        Assert.Equal(
            new[] { RecordKind.RegistryKey, RecordKind.RegistryValue },
            FilterParsing.Build(Parse("list", "--type", "注册表")).Kinds.Order());
        Assert.Equal(
            new[] { RecordKind.File, RecordKind.Directory, RecordKind.RegistryKey },
            FilterParsing.Build(Parse("list", "--type", "fs", "--type", "key")).Kinds.Order());
        Assert.Throws<CliException>(() => FilterParsing.Build(Parse("list", "--type", "bogus")));

        Assert.Equal(MonitorTargets.All, MonitorCommand.ParseTargets(Parse("monitor")));
        Assert.Equal(MonitorTargets.Files, MonitorCommand.ParseTargets(Parse("monitor", "--no-registry")));
        Assert.Equal(MonitorTargets.Files | MonitorTargets.RegistryKeys, MonitorCommand.ParseTargets(Parse("monitor", "--no-values")));
        Assert.Equal(MonitorTargets.Registry, MonitorCommand.ParseTargets(Parse("monitor", "--no-files")));
        Assert.Throws<CliException>(() => MonitorCommand.ParseTargets(Parse("monitor", "--no-files", "--no-registry")));
        Assert.Equal("文件/文件夹新建、注册表值写入", MonitorCommand.DescribeTargets(MonitorTargets.Files | MonitorTargets.RegistryValues));

        var filter = MonitorFilter.Create([@"HKEY_CURRENT_USER\Software\App"], [], [], [], false, MonitorTargets.Registry);
        Assert.Equal(MonitorTargets.Registry, filter.Targets);
        Assert.True(filter.Monitors(MonitorTargets.RegistryKeys));
        Assert.False(filter.Monitors(MonitorTargets.Files));
        Assert.True(filter.IsPathAllowed(@"HKCU\Software\App\Size"));
        Assert.False(filter.IsPathAllowed(@"C:\Apps\x.dll")); // 包含规则对文件也生效
    }
}
