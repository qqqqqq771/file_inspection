using System.Text;
using System.Text.Json;
using FileInspection.Cli;
using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Output;
using FileInspection.Storage;
using FileInspection.Verification;

namespace FileInspection.Tests;

/// <summary>命令行与 UI 面板共用的服务：批量验证、导出、按分组/按 id 操作、监视过滤构建。</summary>
public sealed class SharedServicesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fi-shared-" + Guid.NewGuid().ToString("N"));
    private readonly RecordStore _store;

    public SharedServicesTests()
    {
        Directory.CreateDirectory(_directory);
        _store = new RecordStore(Path.Combine(_directory, "records.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private CreationRecord Make(string name, string path, bool isDirectory = false, int pid = 100) => new()
    {
        TimeUtc = DateTime.UtcNow,
        ProcessId = pid,
        ProcessName = name,
        ProcessPath = @"C:\Apps\" + name,
        Kind = isDirectory ? RecordKind.Directory : RecordKind.File,
        Path = path,
        DevicePath = @"\Device\HarddiskVolume9\" + Path.GetFileName(path),
    };

    [Fact]
    public void VerifyAllUpdatesStatusesAndReportsProgress()
    {
        string kept = Path.Combine(_directory, "kept.txt");
        string folder = Path.Combine(_directory, "folder");
        File.WriteAllText(kept, "x");
        Directory.CreateDirectory(folder);
        _store.Insert(
        [
            Make("a.exe", kept),
            Make("a.exe", folder, isDirectory: true),
            Make("b.exe", Path.Combine(_directory, "gone.txt")),
        ]);

        var seen = new List<CreationRecord>();
        long lastProgress = -1;
        var summary = RecordVerification.VerifyAll(_store, new RecordFilter(), seen.Add, n => lastProgress = n);

        Assert.Equal(3, summary.Total);
        Assert.Equal(3, summary.Changed);
        Assert.Equal(2, summary.CountOf(ExistenceStatus.Exists));
        Assert.Equal(1, summary.CountOf(ExistenceStatus.Missing));
        Assert.False(summary.Cancelled);
        Assert.Equal(3, lastProgress);
        Assert.Equal(3, seen.Count);

        var stored = _store.Query(new RecordFilter()).ToDictionary(r => r.Path);
        Assert.Equal(ExistenceStatus.Exists, stored[kept].Status);
        Assert.Equal(ExistenceStatus.Missing, stored[Path.Combine(_directory, "gone.txt")].Status);
        Assert.All(stored.Values, r => Assert.NotNull(r.VerifiedUtc));

        // 再验证一次：状态不变
        Assert.Equal(0, RecordVerification.VerifyAll(_store, new RecordFilter()).Changed);
    }

    [Fact]
    public void VerifyAllStopsWhenCancelled()
    {
        _store.Insert([Make("a.exe", Path.Combine(_directory, "x.txt")), Make("a.exe", Path.Combine(_directory, "y.txt"))]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var summary = RecordVerification.VerifyAll(_store, new RecordFilter(), token: cts.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(0, summary.Total);
        Assert.All(_store.Query(new RecordFilter()), r => Assert.Equal(ExistenceStatus.Unverified, r.Status));
    }

    [Fact]
    public void VerifyRecordsOnlyTouchesGivenRecords()
    {
        _store.Insert([Make("a.exe", Path.Combine(_directory, "x.txt")), Make("a.exe", Path.Combine(_directory, "y.txt"))]);
        var first = _store.Query(new RecordFilter()).First();

        var summary = RecordVerification.VerifyRecords(_store, [first]);

        Assert.Equal(1, summary.Total);
        var statuses = _store.Query(new RecordFilter()).ToDictionary(r => r.Id, r => r.Status);
        Assert.Equal(ExistenceStatus.Missing, statuses[first.Id]);
        Assert.Single(statuses.Values, s => s == ExistenceStatus.Unverified);
    }

    [Fact]
    public void FilterGroupRestrictsQueriesAndDeletes()
    {
        _store.Insert(
        [
            Make("a.exe", @"C:\t\1.txt", pid: 1),
            Make("a.exe", @"C:\t\2.txt", pid: 2),
            Make("b.exe", @"C:\t\3.txt", pid: 3),
        ]);

        var groupA = _store.GetGroupSummaries(new RecordFilter(), GroupMode.Image).Single(g => g.Key.ProcessName == "a.exe");
        var filter = new RecordFilter { Group = (groupA.Key, GroupMode.Image) };
        Assert.False(filter.IsEmpty);
        Assert.Equal(2, _store.Count(filter));
        Assert.Equal(2, _store.GetPage(filter, 0, 10).Count);

        var instance = _store.GetGroupSummaries(new RecordFilter(), GroupMode.Instance).Single(g => g.Key.ProcessId == 2);
        Assert.Equal(@"C:\t\2.txt", Assert.Single(_store.Query(new RecordFilter { Group = (instance.Key, GroupMode.Instance) })).Path);

        Assert.Equal(2, _store.Delete(filter));
        Assert.Equal("b.exe", Assert.Single(_store.Query(new RecordFilter())).ProcessName);
    }

    [Fact]
    public void DeletesByIds()
    {
        _store.Insert([Make("a.exe", @"C:\t\1.txt"), Make("a.exe", @"C:\t\2.txt"), Make("a.exe", @"C:\t\3.txt")]);
        var ids = _store.Query(new RecordFilter()).Select(r => r.Id).ToList();

        Assert.Equal(2, _store.Delete([ids[0], ids[2], 999_999]));
        Assert.Equal(ids[1], Assert.Single(_store.Query(new RecordFilter())).Id);
        Assert.Equal(0, _store.Delete(Array.Empty<long>()));
    }

    [Fact]
    public void ExportsCsvWithBomAndEscaping()
    {
        _store.Insert([Make("a.exe", @"C:\t\逗号,和""引号"".txt")]);
        using var stream = new MemoryStream();

        long count = RecordExporter.Write(stream, _store.Query(new RecordFilter()), ExportFormat.Csv);

        byte[] bytes = stream.ToArray();
        Assert.Equal(1, count);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        string text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("id,时间,进程", text);
        Assert.Contains(@"""C:\t\逗号,和""""引号"""".txt""", text);
    }

    [Fact]
    public void ExportsJson()
    {
        _store.Insert([Make("a.exe", @"C:\t\中文.txt", isDirectory: true)]);
        using var stream = new MemoryStream();

        RecordExporter.Write(stream, _store.Query(new RecordFilter()), ExportFormat.Json);

        using var json = JsonDocument.Parse(stream.ToArray());
        var item = Assert.Single(json.RootElement.EnumerateArray().ToList());
        Assert.Equal(@"C:\t\中文.txt", item.GetProperty("path").GetString());
        Assert.True(item.GetProperty("isDirectory").GetBoolean());
        Assert.Equal("unverified", item.GetProperty("status").GetString());
        Assert.Equal(ExportFormat.Json, RecordExporter.FormatFromPath(@"D:\out\x.JSON"));
        Assert.Equal(ExportFormat.Csv, RecordExporter.FormatFromPath(@"D:\out\x.txt"));
    }

    [Fact]
    public void BuildsMonitorFilterFromTextRules()
    {
        var filter = MonitorFilter.Create(
            [@"D:\work", "  ", ""],
            [@"*\.git\*"],
            ["chrome, explorer", ""],
            [@"C:\Windows\*"],
            includeStreams: true);

        Assert.Single(filter.IncludePaths);
        Assert.Single(filter.ExcludePaths);
        Assert.Equal(2, filter.IncludeProcesses.Count);
        Assert.True(filter.ExcludeProcesses[0].MatchesPath);
        Assert.True(filter.IncludeStreams);
        Assert.True(filter.IsPathAllowed(@"D:\work\a.txt"));
        Assert.False(filter.IsPathAllowed(@"D:\work\.git\HEAD"));
        Assert.True(filter.IsProcessAllowed("chrome.exe", @"C:\Program Files\chrome.exe"));
        Assert.False(filter.IsProcessAllowed("explorer.exe", @"C:\Windows\explorer.exe"));
    }

    [Fact]
    public void UiCommandIsParsed()
    {
        var args = ArgParser.Parse(["ui", "--db", @"D:\x.db"], CommandSpecs.All);
        Assert.Equal("ui", args.Command);
        Assert.Equal(@"D:\x.db", args.Get("--db"));
        Assert.Throws<CliException>(() => ArgParser.Parse(["ui", "--process", "x"], CommandSpecs.All));
    }

#if !ENABLE_UI
    [Fact]
    public void UiCommandExplainsHowToEnableWhenNotBuilt()
    {
        var ex = Assert.Throws<CliException>(() => UiCommand.Run(ArgParser.Parse(["ui"], CommandSpecs.All)));
        Assert.Contains("EnableUI=true", ex.Message);
    }
#endif
}
