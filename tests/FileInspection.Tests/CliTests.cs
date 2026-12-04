using FileInspection.Cli;
using FileInspection.Models;
using FileInspection.Output;
using FileInspection.Storage;

namespace FileInspection.Tests;

public class CliTests
{
    private static ParsedArgs Parse(params string[] args) => ArgParser.Parse(args, CommandSpecs.All);

    [Fact]
    public void ParsesRepeatedAndInlineOptions()
    {
        var args = Parse("monitor", "--include", @"D:\a", "--include=D:\\b", "--quiet", "--duration", "5");
        Assert.Equal("monitor", args.Command);
        Assert.Equal(new[] { @"D:\a", @"D:\b" }, args.GetAll("--include"));
        Assert.True(args.Has("--quiet"));
        Assert.Equal(5, args.GetInt("--duration", 1));
    }

    [Fact]
    public void RejectsUnknownOptionAndMissingValue()
    {
        Assert.Throws<CliException>(() => Parse("list", "--bogus"));
        Assert.Throws<CliException>(() => Parse("list", "--process"));
        Assert.Throws<CliException>(() => Parse("list", "--process", "--summary"));
        Assert.Throws<CliException>(() => Parse("nope"));
    }

    [Fact]
    public void NoArgumentsShowsHelp() => Assert.Equal("help", Parse().Command);

    [Fact]
    public void BuildsRecordFilter()
    {
        var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Local);
        var filter = FilterParsing.Build(
            Parse("list", "--process", "chrome,explorer", "--type", "dir", "--status", "missing,已被替换", "--since", "2h", "--pid", "42"),
            now);

        Assert.Equal(2, filter.Processes.Count);
        Assert.Equal(RecordKind.Directory, Assert.Single(filter.Kinds));
        Assert.Equal(new[] { ExistenceStatus.Missing, ExistenceStatus.Replaced }, filter.Statuses.OrderBy(s => s));
        Assert.Equal(now.AddHours(-2).ToUniversalTime(), filter.SinceUtc);
        Assert.Equal(42, filter.ProcessId);
        Assert.False(filter.IsEmpty);
        Assert.True(FilterParsing.Build(Parse("list")).IsEmpty);
    }

    [Theory]
    [InlineData("30s", 0, 0, 30)]
    [InlineData("15m", 0, 15, 0)]
    [InlineData("1.5h", 1, 30, 0)]
    public void ParsesRelativeTimes(string text, int hours, int minutes, int seconds)
    {
        var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Local);
        var expected = (now - new TimeSpan(hours, minutes, seconds)).ToUniversalTime();
        Assert.Equal(expected, FilterParsing.ParseTimeToUtc(text, now));
    }

    [Fact]
    public void ParsesAbsoluteTimeAndRejectsGarbage()
    {
        var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Local);
        Assert.Equal(new DateTime(2026, 11, 25, 8, 30, 0, DateTimeKind.Local).ToUniversalTime(), FilterParsing.ParseTimeToUtc("2026-11-25 08:30", now));
        Assert.Throws<CliException>(() => FilterParsing.ParseTimeToUtc("yesterday-ish", now));
    }

    [Theory]
    [InlineData("image", GroupMode.Image)]
    [InlineData(null, GroupMode.Image)]
    [InlineData("instance", GroupMode.Instance)]
    [InlineData("实例", GroupMode.Instance)]
    public void ParsesGroupMode(string? text, GroupMode expected) => Assert.Equal(expected, FilterParsing.ParseGroupMode(text));

    [Theory]
    [InlineData("abc", 3)]
    [InlineData("文件夹", 6)]
    [InlineData("a文b", 4)]
    public void MeasuresDisplayWidth(string text, int expected) => Assert.Equal(expected, TextWidth.Of(text));

    [Fact]
    public void TruncatesInTheMiddle()
    {
        string text = @"C:\Users\someone\AppData\Local\Packages\very\long\path\file.txt";
        string truncated = TextWidth.Truncate(text, 30);
        Assert.True(TextWidth.Of(truncated) <= 30);
        Assert.Contains("…", truncated);
        Assert.EndsWith("file.txt", truncated);
        Assert.StartsWith(@"C:\", truncated);
    }
}
