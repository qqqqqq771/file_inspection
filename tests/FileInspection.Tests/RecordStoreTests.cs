using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Tests;

public sealed class RecordStoreTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 26, 2, 0, 0, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fi-tests-" + Guid.NewGuid().ToString("N"));
    private readonly RecordStore _store;

    public RecordStoreTests()
    {
        _store = new RecordStore(Path.Combine(_directory, "records.db"));
        _store.Insert(
        [
            Make(1, "chrome.exe", @"C:\Chrome\chrome.exe", 10, T0, @"C:\Users\me\Downloads\a.pdf"),
            Make(2, "chrome.exe", @"C:\Chrome\chrome.exe", 11, T0.AddMinutes(1), @"C:\Users\me\Downloads\b.crdownload"),
            Make(3, "explorer.exe", @"C:\Windows\explorer.exe", 20, T0.AddMinutes(2), @"C:\Users\me\Desktop\新建文件夹", isDirectory: true),
            Make(4, "cmd.exe", @"C:\Windows\System32\cmd.exe", 30, T0.AddMinutes(3), @"D:\work\100%_done.txt"),
        ]);
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private static CreationRecord Make(int seq, string name, string processPath, int pid, DateTime time, string path, bool isDirectory = false) => new()
    {
        TimeUtc = time,
        ProcessId = pid,
        ProcessName = name,
        ProcessPath = processPath,
        ProcessStartUtc = T0.AddHours(-1).AddSeconds(seq),
        Kind = isDirectory ? RecordKind.Directory : RecordKind.File,
        Path = path,
        DevicePath = @"\Device\HarddiskVolume3" + path[2..],
        CreateOptions = isDirectory ? 0x02000001u : 0x02000000u,
    };

    [Fact]
    public void InsertAssignsIdsAndRoundTrips()
    {
        var all = _store.Query(new RecordFilter()).ToList();
        Assert.Equal(4, all.Count);
        Assert.All(all, r => Assert.True(r.Id > 0));

        var folder = all.Single(r => r.IsDirectory);
        Assert.Equal(@"C:\Users\me\Desktop\新建文件夹", folder.Path);
        Assert.Equal("explorer.exe", folder.ProcessName);
        Assert.Equal(T0.AddMinutes(2), folder.TimeUtc);
        Assert.Equal(DateTimeKind.Utc, folder.TimeUtc.Kind);
        Assert.Equal(0x02000001u, folder.CreateOptions);
        Assert.Equal(ExistenceStatus.Unverified, folder.Status);
    }

    [Fact]
    public void GroupsByImage()
    {
        var groups = _store.GetGroupSummaries(new RecordFilter(), GroupMode.Image);

        Assert.Equal(3, groups.Count);
        var chrome = groups[0];
        Assert.Equal("chrome.exe", chrome.Key.ProcessName);
        Assert.Equal(2, chrome.Total);
        Assert.Equal(2, chrome.DistinctProcessIds);
        Assert.Equal(2, chrome.Unverified);
        Assert.Equal(T0, chrome.FirstUtc);
        Assert.Equal(T0.AddMinutes(1), chrome.LastUtc);
    }

    [Fact]
    public void GroupsByInstance()
    {
        var groups = _store.GetGroupSummaries(new RecordFilter(), GroupMode.Instance);
        Assert.Equal(4, groups.Count);

        var first = groups.Single(g => g.Key.ProcessId == 10);
        var records = _store.GetGroupRecords(new RecordFilter(), first.Key, GroupMode.Instance, limit: null);
        Assert.Equal(@"C:\Users\me\Downloads\a.pdf", Assert.Single(records).Path);
    }

    [Fact]
    public void FiltersByProcessPathTypeAndTime()
    {
        var byProcess = new RecordFilter();
        byProcess.Processes.Add(ProcessPattern.Parse("chrome"));
        Assert.Equal(2, _store.Count(byProcess));

        var byProcessPath = new RecordFilter();
        byProcessPath.Processes.Add(ProcessPattern.Parse(@"C:\Windows\*"));
        Assert.Equal(2, _store.Count(byProcessPath));

        var byPath = new RecordFilter();
        byPath.Paths.Add(WildcardPattern.ForPath(@"C:\Users\me\Downloads"));
        Assert.Equal(2, _store.Count(byPath));

        var byWildcard = new RecordFilter();
        byWildcard.Paths.Add(WildcardPattern.ForPath("*.pdf"));
        Assert.Equal(1, _store.Count(byWildcard));

        var directories = new RecordFilter { Kinds = { RecordKind.Directory } };
        Assert.Equal(1, _store.Count(directories));

        var since = new RecordFilter { SinceUtc = T0.AddMinutes(2) };
        Assert.Equal(2, _store.Count(since));

        var byPid = new RecordFilter { ProcessId = 30 };
        Assert.Equal(1, _store.Count(byPid));
    }

    [Fact]
    public void LikeSpecialCharactersAreLiteral()
    {
        var literal = new RecordFilter();
        literal.Paths.Add(WildcardPattern.ForPath(@"D:\work\100%_done.txt"));
        Assert.Equal(1, _store.Count(literal));

        var notWildcard = new RecordFilter();
        notWildcard.Paths.Add(WildcardPattern.ForPath(@"D:\work\100%"));
        Assert.Equal(0, _store.Count(notWildcard));
    }

    [Fact]
    public void UpdatesStatusesAndFiltersByStatus()
    {
        var all = _store.Query(new RecordFilter()).ToList();
        var verifiedAt = T0.AddDays(1);
        _store.UpdateStatuses(
        [
            (all[0].Id, ExistenceStatus.Exists),
            (all[1].Id, ExistenceStatus.Missing),
        ], verifiedAt);

        var missing = new RecordFilter();
        missing.Statuses.Add(ExistenceStatus.Missing);
        var record = Assert.Single(_store.Query(missing));
        Assert.Equal(all[1].Id, record.Id);
        Assert.Equal(verifiedAt, record.VerifiedUtc);

        var chrome = _store.GetGroupSummaries(new RecordFilter(), GroupMode.Image)[0];
        Assert.Equal(1, chrome.Exists);
        Assert.Equal(1, chrome.Missing);
        Assert.Equal(0, chrome.Unverified);
    }

    [Fact]
    public void PagesById()
    {
        var first = _store.GetPage(new RecordFilter(), afterId: 0, pageSize: 3);
        var second = _store.GetPage(new RecordFilter(), first[^1].Id, pageSize: 3);
        Assert.Equal(3, first.Count);
        Assert.Single(second);
        Assert.Empty(_store.GetPage(new RecordFilter(), second[^1].Id, pageSize: 3));
    }

    [Fact]
    public void DeletesByFilter()
    {
        var filter = new RecordFilter();
        filter.Processes.Add(ProcessPattern.Parse("chrome"));
        Assert.Equal(2, _store.Delete(filter));
        Assert.Equal(2, _store.Count(new RecordFilter()));
    }

    [Fact]
    public void ReopeningKeepsData()
    {
        string path = _store.DatabasePath;
        using var second = new RecordStore(path);
        Assert.Equal(4, second.Count(new RecordFilter()));
    }
}
