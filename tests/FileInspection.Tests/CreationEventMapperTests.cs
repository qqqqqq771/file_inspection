using FileInspection.Filtering;
using FileInspection.Monitoring;
using FileInspection.Paths;
using FileInspection.Processes;

namespace FileInspection.Tests;

public class CreationEventMapperTests
{
    private const int SelfPid = 9999;
    private const uint FileCreate = 2u << 24;                       // FILE_CREATE
    private const uint DirectoryCreate = (2u << 24) | 0x1;          // FILE_CREATE | FILE_DIRECTORY_FILE
    private static readonly DateTime Now = new(2026, 11, 26, 2, 0, 0, DateTimeKind.Utc);

    private readonly DevicePathResolver _resolver = new(() => [new DevicePathResolver.DeviceMapping(@"\Device\HarddiskVolume3", "C:")]);
    private readonly ProcessCache _processes;
    private readonly MonitorFilter _filter = new();

    public CreationEventMapperTests()
    {
        _processes = new ProcessCache(_resolver);
        _processes.Set(new ProcessIdentity(100, "notepad.exe", @"C:\Windows\System32\notepad.exe", Now.AddMinutes(-5)));
        _processes.Set(new ProcessIdentity(200, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", Now.AddHours(-1)));
    }

    private CreationEventMapper Mapper => new(_resolver, _processes, _filter, SelfPid);

    [Fact]
    public void MapsFileCreation()
    {
        var record = Mapper.Map(100, Now, FileCreate, @"\Device\HarddiskVolume3\Users\me\a.txt", out var reason);

        Assert.Equal(SkipReason.None, reason);
        Assert.NotNull(record);
        Assert.Equal(@"C:\Users\me\a.txt", record.Path);
        Assert.Equal(@"\Device\HarddiskVolume3\Users\me\a.txt", record.DevicePath);
        Assert.False(record.IsDirectory);
        Assert.Equal("notepad.exe", record.ProcessName);
        Assert.Equal(@"C:\Windows\System32\notepad.exe", record.ProcessPath);
        Assert.Equal(100, record.ProcessId);
        Assert.Equal(Now, record.TimeUtc);
    }

    [Fact]
    public void DetectsDirectoryAndTrimsTrailingSeparator()
    {
        var record = Mapper.Map(100, Now, DirectoryCreate, @"\Device\HarddiskVolume3\Users\me\新建文件夹\", out _);

        Assert.NotNull(record);
        Assert.True(record.IsDirectory);
        Assert.Equal(@"C:\Users\me\新建文件夹", record.Path);
    }

    [Fact]
    public void SkipsSelfProcess()
    {
        Assert.Null(Mapper.Map(SelfPid, Now, FileCreate, @"\Device\HarddiskVolume3\x.txt", out var reason));
        Assert.Equal(SkipReason.SelfProcess, reason);
    }

    [Fact]
    public void SkipsAlternateStreamsUnlessEnabled()
    {
        const string stream = @"\Device\HarddiskVolume3\Users\me\Downloads\setup.exe:Zone.Identifier";
        Assert.Null(Mapper.Map(200, Now, FileCreate, stream, out var reason));
        Assert.Equal(SkipReason.AlternateStream, reason);

        _filter.IncludeStreams = true;
        Assert.NotNull(Mapper.Map(200, Now, FileCreate, stream, out _));
    }

    [Theory]
    [InlineData(@"\Device\NamedPipe\foo")]
    [InlineData(@"\Device\Mailslot\bar")]
    public void SkipsNonFileDevices(string path)
    {
        Assert.Null(Mapper.Map(100, Now, FileCreate, path, out var reason));
        Assert.Equal(SkipReason.NonFileDevice, reason);
    }

    [Fact]
    public void AppliesPathAndProcessFilters()
    {
        _filter.IncludePaths.Add(WildcardPattern.ForPath(@"C:\Users"));
        _filter.ExcludeProcesses.Add(ProcessPattern.Parse("chrome"));

        Assert.NotNull(Mapper.Map(100, Now, FileCreate, @"\Device\HarddiskVolume3\Users\a.txt", out _));

        Assert.Null(Mapper.Map(100, Now, FileCreate, @"\Device\HarddiskVolume3\Windows\a.txt", out var pathReason));
        Assert.Equal(SkipReason.PathFiltered, pathReason);

        Assert.Null(Mapper.Map(200, Now, FileCreate, @"\Device\HarddiskVolume3\Users\b.txt", out var processReason));
        Assert.Equal(SkipReason.ProcessFiltered, processReason);
    }

    [Fact]
    public void KeepsUnresolvedDevicePath()
    {
        var record = Mapper.Map(100, Now, FileCreate, @"\Device\HarddiskVolumeShadowCopy9\x.txt", out _);
        Assert.NotNull(record);
        Assert.Equal(@"\Device\HarddiskVolumeShadowCopy9\x.txt", record.Path);
    }

    [Fact]
    public void ProcessStartEventUpdatesCacheAndResolvesImagePath()
    {
        _processes.OnProcessStart(300, @"\Device\HarddiskVolume3\Tools\worker.exe", Now);
        var record = Mapper.Map(300, Now, FileCreate, @"\Device\HarddiskVolume3\out.log", out _);

        Assert.NotNull(record);
        Assert.Equal("worker.exe", record.ProcessName);
        Assert.Equal(@"C:\Tools\worker.exe", record.ProcessPath);
        Assert.Equal(Now, record.ProcessStartUtc);
    }

    [Theory]
    [InlineData(0x02000000u, "CREATE")]
    [InlineData(0x03000060u, "OPEN_IF")]
    [InlineData(0x05000000u, "OVERWRITE_IF")]
    [InlineData(0x00000000u, "SUPERSEDE")]
    public void DecodesDisposition(uint options, string expected)
    {
        Assert.Equal(expected, CreateOptionsInfo.DispositionName(options));
    }
}
