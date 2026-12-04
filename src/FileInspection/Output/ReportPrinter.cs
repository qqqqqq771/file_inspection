using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Output;

/// <summary>按进程分类的控制台输出。</summary>
public static class ReportPrinter
{
    private static readonly ExistenceStatus[] StatusOrder =
    [
        ExistenceStatus.Exists,
        ExistenceStatus.Missing,
        ExistenceStatus.Replaced,
        ExistenceStatus.Inaccessible,
        ExistenceStatus.Unverified,
    ];

    public static string TypeLabel(bool isDirectory) => isDirectory ? "文件夹" : "文件";

    public static string FormatLocal(DateTime utc, string format = "yyyy-MM-dd HH:mm:ss") => utc.ToLocalTime().ToString(format);

    public static string GroupTitle(GroupKey key, GroupMode mode)
    {
        string title = key.ProcessName;
        if (mode == GroupMode.Instance)
        {
            title += key.ProcessStartUtc is { } start
                ? $"（PID {key.ProcessId}，启动于 {FormatLocal(start, "MM-dd HH:mm:ss")}）"
                : $"（PID {key.ProcessId}）";
        }

        return title;
    }

    /// <summary>分组标题 + 统计行。</summary>
    public static void PrintGroupHeader(ProcessGroupSummary group, GroupMode mode)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write("■ " + GroupTitle(group.Key, mode));
        Console.ResetColor();
        Console.WriteLine(group.Key.ProcessPath.Length > 0 ? "   " + group.Key.ProcessPath : "");

        string pids = mode == GroupMode.Image ? $"，PID {group.DistinctProcessIds} 个" : "";
        Console.WriteLine(
            $"  记录 {group.Total} 条（文件 {group.Files}，文件夹 {group.Directories}）{pids}，"
            + $"时间 {FormatLocal(group.FirstUtc, "MM-dd HH:mm:ss")} ~ {FormatLocal(group.LastUtc, "MM-dd HH:mm:ss")}");
        Console.WriteLine("  状态：" + StatusBreakdown(group));
    }

    public static string StatusBreakdown(ProcessGroupSummary group)
    {
        var parts = StatusOrder
            .Where(s => group.CountOf(s) > 0)
            .Select(s => $"{s.ToLabel()} {group.CountOf(s)}");
        return string.Join(" · ", parts);
    }

    public static void PrintRecordLine(CreationRecord record, string indent = "    ")
    {
        Console.Write(indent);
        Console.Write(FormatLocal(record.TimeUtc));
        Console.Write("  ");
        Console.Write(TextWidth.PadRight(TypeLabel(record.IsDirectory), 6));
        Console.Write("  ");
        Console.ForegroundColor = StatusColor(record.Status);
        Console.Write(TextWidth.PadRight(record.Status.ToLabel(), 8));
        Console.ResetColor();
        Console.Write("  ");
        Console.WriteLine(record.Path);
    }

    /// <summary>每个进程分组一行的汇总表。</summary>
    public static void PrintSummaryTable(IReadOnlyList<ProcessGroupSummary> groups, GroupMode mode)
    {
        string[] headers = ["进程", "记录", "文件夹", "存在", "已不存在", "已被替换", "无法确认", "未验证", "最近创建"];
        var rows = groups.Select(g => new[]
        {
            TextWidth.Truncate(GroupTitle(g.Key, mode), 48),
            g.Total.ToString(),
            g.Directories.ToString(),
            g.Exists.ToString(),
            g.Missing.ToString(),
            g.Replaced.ToString(),
            g.Inaccessible.ToString(),
            g.Unverified.ToString(),
            FormatLocal(g.LastUtc, "MM-dd HH:mm:ss"),
        }).ToList();

        var widths = new int[headers.Length];
        for (int c = 0; c < headers.Length; c++)
        {
            widths[c] = Math.Max(TextWidth.Of(headers[c]), rows.Count == 0 ? 0 : rows.Max(r => TextWidth.Of(r[c])));
        }

        void WriteRow(string[] cells)
        {
            for (int c = 0; c < cells.Length; c++)
            {
                // 第一列左对齐，其余右对齐
                Console.Write(c == 0 ? TextWidth.PadRight(cells[c], widths[c]) : TextWidth.PadLeft(cells[c], widths[c]));
                Console.Write(c == cells.Length - 1 ? Environment.NewLine : "  ");
            }
        }

        WriteRow(headers);
        Console.WriteLine(new string('-', widths.Sum() + (2 * (widths.Length - 1))));
        foreach (var row in rows)
        {
            WriteRow(row);
        }
    }

    private static ConsoleColor StatusColor(ExistenceStatus status) => status switch
    {
        ExistenceStatus.Exists => ConsoleColor.Green,
        ExistenceStatus.Missing => ConsoleColor.Red,
        ExistenceStatus.Replaced => ConsoleColor.Magenta,
        ExistenceStatus.Inaccessible => ConsoleColor.DarkYellow,
        _ => ConsoleColor.Gray,
    };
}
