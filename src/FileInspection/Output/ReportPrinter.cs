using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Output;

/// <summary>按进程分类的控制台输出。</summary>
public static class ReportPrinter
{
    /// <summary>类型标签的显示宽度（"注册表项" 占 8 列）。</summary>
    public const int KindLabelWidth = 8;

    private static readonly ExistenceStatus[] StatusOrder =
    [
        ExistenceStatus.Exists,
        ExistenceStatus.Missing,
        ExistenceStatus.Replaced,
        ExistenceStatus.Inaccessible,
        ExistenceStatus.Unverified,
    ];

    public static string TypeLabel(RecordKind kind) => kind.ToLabel();

    public static ConsoleColor KindColor(RecordKind kind) => kind switch
    {
        RecordKind.Directory => ConsoleColor.Cyan,
        RecordKind.RegistryKey => ConsoleColor.Magenta,
        RecordKind.RegistryValue => ConsoleColor.DarkCyan,
        _ => ConsoleColor.Gray,
    };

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

    /// <summary>各类型的数量，只列出非零的，例如"文件 3，注册表值 5"。</summary>
    public static string KindBreakdown(ProcessGroupSummary group)
    {
        var parts = RecordKindExtensions.All
            .Where(k => group.CountOf(k) > 0)
            .Select(k => $"{k.ToLabel()} {group.CountOf(k)}");
        return string.Join("，", parts);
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
            $"  记录 {group.Total} 条（{KindBreakdown(group)}）{pids}，"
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
        Console.Write(TextWidth.PadRight(TypeLabel(record.Kind), KindLabelWidth));
        Console.Write("  ");
        Console.ForegroundColor = StatusColor(record.Status);
        Console.Write(TextWidth.PadRight(record.Status.ToLabel(), 8));
        Console.ResetColor();
        Console.Write("  ");
        Console.WriteLine(record.Path);
    }

    /// <summary>每个进程分组一行的汇总表。类型列只显示出现过的类型。</summary>
    public static void PrintSummaryTable(IReadOnlyList<ProcessGroupSummary> groups, GroupMode mode)
    {
        var kinds = RecordKindExtensions.All.Where(k => groups.Any(g => g.CountOf(k) > 0)).ToList();
        string[] headers =
        [
            "进程", "记录", .. kinds.Select(k => k.ToLabel()), "存在", "已不存在", "已被替换", "无法确认", "未验证", "最近记录",
        ];
        var rows = groups.Select(g => (string[])
        [
            TextWidth.Truncate(GroupTitle(g.Key, mode), 48),
            g.Total.ToString(),
            .. kinds.Select(k => g.CountOf(k).ToString()),
            g.Exists.ToString(),
            g.Missing.ToString(),
            g.Replaced.ToString(),
            g.Inaccessible.ToString(),
            g.Unverified.ToString(),
            FormatLocal(g.LastUtc, "MM-dd HH:mm:ss"),
        ]).ToList();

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
