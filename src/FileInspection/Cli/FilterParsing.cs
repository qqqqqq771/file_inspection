using System.Globalization;
using System.Text.RegularExpressions;
using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Cli;

public static partial class FilterParsing
{
    /// <summary>根据 --process --path --type --status --since --until --pid 构建筛选条件。</summary>
    public static RecordFilter Build(ParsedArgs args, DateTime? nowLocal = null)
    {
        var filter = new RecordFilter();
        foreach (string process in SplitList(args.GetAll("--process")))
        {
            filter.Processes.Add(ProcessPattern.Parse(process));
        }

        foreach (string path in args.GetAll("--path"))
        {
            filter.Paths.Add(WildcardPattern.ForPath(path));
        }

        if (args.Get("--type") is { } type)
        {
            filter.IsDirectory = ParseType(type);
        }

        foreach (string status in SplitList(args.GetAll("--status")))
        {
            filter.Statuses.Add(ExistenceStatusExtensions.TryParse(status, out var parsed)
                ? parsed
                : throw new CliException($"无法识别的状态“{status}”，可用：exists, missing, replaced, inaccessible, unverified"));
        }

        DateTime now = nowLocal ?? DateTime.Now;
        if (args.Get("--since") is { } since)
        {
            filter.SinceUtc = ParseTimeToUtc(since, now);
        }

        if (args.Get("--until") is { } until)
        {
            filter.UntilUtc = ParseTimeToUtc(until, now);
        }

        filter.ProcessId = args.GetInt("--pid", 0);
        return filter;
    }

    public static bool ParseType(string text) => text.Trim().ToLowerInvariant() switch
    {
        "file" or "f" or "文件" => false,
        "dir" or "directory" or "folder" or "d" or "文件夹" or "目录" => true,
        _ => throw new CliException($"--type 只能是 file 或 dir，实际为“{text}”"),
    };

    public static GroupMode ParseGroupMode(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "image" or "exe" or "程序" => GroupMode.Image,
        "instance" or "pid" or "实例" => GroupMode.Instance,
        _ => throw new CliException($"--by 只能是 image（按程序）或 instance（按进程实例），实际为“{text}”"),
    };

    /// <summary>
    /// 解析时间：相对时间 30s / 15m / 2h / 7d（表示"多久以前"），
    /// 或绝对时间 "2026-11-26 10:00"、"2026-11-26"、"10:00"（今天）。按本地时间理解。
    /// </summary>
    public static DateTime ParseTimeToUtc(string text, DateTime nowLocal)
    {
        string trimmed = text.Trim();
        var match = RelativeTimeRegex().Match(trimmed);
        if (match.Success)
        {
            double amount = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            TimeSpan span = match.Groups[2].Value.ToLowerInvariant() switch
            {
                "s" => TimeSpan.FromSeconds(amount),
                "m" => TimeSpan.FromMinutes(amount),
                "h" => TimeSpan.FromHours(amount),
                _ => TimeSpan.FromDays(amount),
            };
            return (nowLocal - span).ToUniversalTime();
        }

        if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var parsed)
            || DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed))
        {
            return parsed.ToUniversalTime();
        }

        throw new CliException($"无法识别的时间“{text}”，示例：30m、2h、7d、\"2026-11-26 10:00\"");
    }

    private static IEnumerable<string> SplitList(IEnumerable<string> values) =>
        values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*([smhd])$", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeTimeRegex();
}
