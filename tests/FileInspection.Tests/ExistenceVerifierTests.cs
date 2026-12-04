using FileInspection.Models;
using FileInspection.Verification;

namespace FileInspection.Tests;

public sealed class ExistenceVerifierTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fi-verify-" + Guid.NewGuid().ToString("N"));

    public ExistenceVerifierTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CreationRecord Record(string path, bool isDirectory, DateTime timeUtc) => new()
    {
        Path = path,
        DevicePath = path,
        Kind = isDirectory ? RecordKind.Directory : RecordKind.File,
        TimeUtc = timeUtc,
    };

    [Fact]
    public void ExistingFileAndDirectory()
    {
        string file = Path.Combine(_directory, "a.txt");
        string folder = Path.Combine(_directory, "子文件夹");
        File.WriteAllText(file, "x");
        Directory.CreateDirectory(folder);
        var verifier = new ExistenceVerifier();

        Assert.Equal(ExistenceStatus.Exists, verifier.Verify(Record(file, false, DateTime.UtcNow)));
        Assert.Equal(ExistenceStatus.Exists, verifier.Verify(Record(folder, true, DateTime.UtcNow)));
    }

    [Fact]
    public void MissingFileAndMissingParent()
    {
        var verifier = new ExistenceVerifier();
        Assert.Equal(ExistenceStatus.Missing, verifier.Verify(Record(Path.Combine(_directory, "gone.txt"), false, DateTime.UtcNow)));
        Assert.Equal(ExistenceStatus.Missing, verifier.Verify(Record(Path.Combine(_directory, "no", "such", "f.txt"), false, DateTime.UtcNow)));
    }

    [Fact]
    public void TypeChangeIsReplaced()
    {
        string path = Path.Combine(_directory, "was-a-folder");
        File.WriteAllText(path, "x");
        Assert.Equal(ExistenceStatus.Replaced, new ExistenceVerifier().Verify(Record(path, true, DateTime.UtcNow)));
    }

    [Fact]
    public void RecreatedLaterIsReplaced()
    {
        string path = Path.Combine(_directory, "recreated.txt");
        File.WriteAllText(path, "x");
        // 记录时间比文件实际创建时间早 1 小时：说明现在的文件是之后重新创建的
        var record = Record(path, false, File.GetCreationTimeUtc(path).AddHours(-1));
        Assert.Equal(ExistenceStatus.Replaced, new ExistenceVerifier().Verify(record));
    }

    [Fact]
    public void SmallClockDifferenceIsTolerated()
    {
        string path = Path.Combine(_directory, "tolerance.txt");
        File.WriteAllText(path, "x");
        var record = Record(path, false, File.GetCreationTimeUtc(path).AddSeconds(-1));
        Assert.Equal(ExistenceStatus.Exists, new ExistenceVerifier().Verify(record));
    }

    [Fact]
    public void LongPathsAreSupported()
    {
        string deep = _directory;
        while (deep.Length < 300)
        {
            deep = Path.Combine(deep, new string('d', 40));
        }

        Directory.CreateDirectory(deep);
        string file = Path.Combine(deep, "long.txt");
        File.WriteAllText(file, "x");
        Assert.True(file.Length > 260);
        Assert.Equal(ExistenceStatus.Exists, new ExistenceVerifier().Verify(Record(file, false, DateTime.UtcNow)));
    }

    [Fact]
    public void UnresolvableRelativePathIsInaccessible()
    {
        var record = new CreationRecord { Path = @"relative\x.txt", DevicePath = @"relative\x.txt", TimeUtc = DateTime.UtcNow };
        Assert.Equal(ExistenceStatus.Inaccessible, new ExistenceVerifier().Verify(record));
    }

    [Fact]
    public void ProbesEachPathOnce()
    {
        int calls = 0;
        var verifier = new ExistenceVerifier(_ =>
        {
            calls++;
            return ProbeResult.NotFound(2);
        });

        var record = Record(@"C:\same\path.txt", false, DateTime.UtcNow);
        verifier.Verify(record);
        verifier.Verify(record);
        Assert.Equal(1, calls);
        Assert.Equal(1, verifier.ProbedPathCount);
    }

    [Fact]
    public void AccessDeniedIsNotReportedAsMissing()
    {
        var verifier = new ExistenceVerifier(_ => ProbeResult.Inaccessible(5));
        Assert.Equal(ExistenceStatus.Inaccessible, verifier.Verify(Record(@"C:\x.txt", false, DateTime.UtcNow)));
    }
}
