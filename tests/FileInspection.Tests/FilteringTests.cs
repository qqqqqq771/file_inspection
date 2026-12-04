using FileInspection.Filtering;
using FileInspection.Paths;

namespace FileInspection.Tests;

public class FilteringTests
{
    [Theory]
    [InlineData(@"D:\work", @"D:\work", true)]
    [InlineData(@"D:\work", @"D:\work\a\b.txt", true)]
    [InlineData(@"D:\work", @"d:\WORK\a.txt", true)]
    [InlineData(@"D:\work", @"D:\workspace\a.txt", false)]
    [InlineData(@"D:\work\", @"D:\work\a.txt", true)]
    [InlineData(@"D:/work", @"D:\work\a.txt", true)]
    [InlineData(@"*\AppData\Local\Temp\*", @"C:\Users\me\AppData\Local\Temp\x.tmp", true)]
    [InlineData(@"*.docx", @"C:\Users\me\报告.docx", true)]
    [InlineData(@"*.docx", @"C:\Users\me\报告.docx.tmp", false)]
    [InlineData(@"C:\a?c", @"C:\abc", true)]
    [InlineData(@"C:\a?c", @"C:\abc\d", false)]
    [InlineData(@"C:\a.c", @"C:\abc", false)]
    public void PathPatternMatching(string pattern, string path, bool expected)
    {
        Assert.Equal(expected, WildcardPattern.ForPath(pattern).IsMatch(path));
    }

    [Theory]
    [InlineData("*", "%")]
    [InlineData(@"C:\a?c\*", @"C:\a_c\%")]
    [InlineData("100%_^", "100^%^_^^")]
    public void ConvertsToSqlLike(string pattern, string expected)
    {
        Assert.Equal(expected, WildcardPattern.ForName(pattern).ToSqlLike());
    }

    [Theory]
    [InlineData("chrome", "chrome.exe", null, true)]
    [InlineData("chrome.exe", "chrome.exe", null, true)]
    [InlineData("CHROME", "chrome.exe", null, true)]
    [InlineData("chrom*", "chrome.exe", null, true)]
    [InlineData("chrome", "chromedriver.exe", null, false)]
    [InlineData(@"C:\Program Files\*", "app.exe", @"C:\Program Files\App\app.exe", true)]
    [InlineData(@"C:\Program Files\*", "app.exe", @"D:\Tools\app.exe", false)]
    [InlineData(@"C:\Program Files\*", "app.exe", null, false)]
    public void ProcessPatternMatching(string pattern, string name, string? path, bool expected)
    {
        Assert.Equal(expected, ProcessPattern.Parse(pattern).IsMatch(name, path));
    }

    [Fact]
    public void MonitorFilterCombinesIncludeAndExclude()
    {
        var filter = new MonitorFilter();
        filter.IncludePaths.Add(WildcardPattern.ForPath(@"D:\work"));
        filter.ExcludePaths.Add(WildcardPattern.ForPath(@"*\.git\*"));

        Assert.True(filter.IsPathAllowed(@"D:\work\src\a.cs"));
        Assert.False(filter.IsPathAllowed(@"D:\work\.git\objects\ab"));
        Assert.False(filter.IsPathAllowed(@"C:\other\a.cs"));
    }

    [Theory]
    [InlineData(@"C:\a\file.exe:Zone.Identifier", true)]
    [InlineData(@"\Device\HarddiskVolume3\a\file.exe:Zone.Identifier", true)]
    [InlineData(@"C:\a\file.exe", false)]
    [InlineData(@"\\?\Volume{1234}\a\b", false)]
    public void DetectsAlternateStreams(string path, bool expected)
    {
        Assert.Equal(expected, PathUtil.IsAlternateStream(path));
    }

    [Theory]
    [InlineData(@"C:\a\b.txt", @"\Device\HarddiskVolume3\a\b.txt", @"C:\a\b.txt")]
    [InlineData(@"\\server\share\b.txt", @"\Device\Mup\server\share\b.txt", @"\\server\share\b.txt")]
    [InlineData(@"\Device\HarddiskVolumeShadowCopy1\b.txt", @"\Device\HarddiskVolumeShadowCopy1\b.txt", @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1\b.txt")]
    [InlineData(@"relative\b.txt", @"relative\b.txt", null)]
    public void ComputesProbePath(string path, string devicePath, string? expected)
    {
        Assert.Equal(expected, PathUtil.GetProbePath(path, devicePath));
    }
}
