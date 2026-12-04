using FileInspection.Paths;
using static FileInspection.Paths.DevicePathResolver;

namespace FileInspection.Tests;

public class DevicePathResolverTests
{
    private static DevicePathResolver Create(params DeviceMapping[] mappings) => new(() => mappings);

    [Fact]
    public void TranslatesVolumeToDriveLetter()
    {
        var resolver = Create(new DeviceMapping(@"\Device\HarddiskVolume3", "C:"));
        Assert.Equal(@"C:\Users\a\b.txt", resolver.TryToDosPath(@"\Device\HarddiskVolume3\Users\a\b.txt"));
    }

    [Fact]
    public void VolumeRootMapsToDriveRoot()
    {
        var resolver = Create(new DeviceMapping(@"\Device\HarddiskVolume3", @"C:\"));
        Assert.Equal(@"C:\", resolver.TryToDosPath(@"\Device\HarddiskVolume3"));
    }

    [Fact]
    public void DoesNotConfuseVolume1WithVolume10()
    {
        var resolver = Create(
            new DeviceMapping(@"\Device\HarddiskVolume1", "C:"),
            new DeviceMapping(@"\Device\HarddiskVolume10", "D:"));

        Assert.Equal(@"D:\x", resolver.TryToDosPath(@"\Device\HarddiskVolume10\x"));
        Assert.Equal(@"C:\x", resolver.TryToDosPath(@"\Device\HarddiskVolume1\x"));
    }

    [Fact]
    public void MatchingIsCaseInsensitive()
    {
        var resolver = Create(new DeviceMapping(@"\Device\HarddiskVolume3", "C:"));
        Assert.Equal(@"C:\a", resolver.TryToDosPath(@"\DEVICE\HARDDISKVOLUME3\a"));
    }

    [Fact]
    public void VolumeWithoutDriveLetterUsesGuidPath()
    {
        var resolver = Create(new DeviceMapping(@"\Device\HarddiskVolume7", @"\\?\Volume{1234}\"));
        Assert.Equal(@"\\?\Volume{1234}\data\f.bin", resolver.TryToDosPath(@"\Device\HarddiskVolume7\data\f.bin"));
    }

    [Theory]
    [InlineData(@"\Device\Mup\server\share\dir\f.txt", @"\\server\share\dir\f.txt")]
    [InlineData(@"\Device\Mup\;LanmanRedirector\;Z:000000000001a2b3\server\share\f.txt", @"\\server\share\f.txt")]
    [InlineData(@"\Device\LanmanRedirector\;Z:000000000001a2b3\server\share\f.txt", @"\\server\share\f.txt")]
    [InlineData(@"\??\C:\temp\x.txt", @"C:\temp\x.txt")]
    [InlineData(@"\??\UNC\server\share\x.txt", @"\\server\share\x.txt")]
    public void TranslatesSpecialPrefixes(string ntPath, string expected)
    {
        Assert.Equal(expected, Create().TryToDosPath(ntPath));
    }

    [Fact]
    public void UnknownDeviceReturnsNull()
    {
        var resolver = Create(new DeviceMapping(@"\Device\HarddiskVolume3", "C:"));
        Assert.Null(resolver.TryToDosPath(@"\Device\HarddiskVolumeShadowCopy1\x"));
    }

    [Fact]
    public void RealSystemMappingsResolveSystemDrive()
    {
        // 不需要管理员权限：枚举本机卷，并确认系统盘能双向对应
        var resolver = new DevicePathResolver();
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\'); // 例如 C:
        var mapping = Assert.Single(resolver.Mappings, m => m.DosRoot.Equals(systemRoot, StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith(@"\Device\", mapping.DevicePrefix);
        Assert.Equal(systemRoot + @"\Windows", resolver.TryToDosPath(mapping.DevicePrefix + @"\Windows"));
    }
}
