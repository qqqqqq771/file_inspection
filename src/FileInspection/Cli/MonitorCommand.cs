using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Monitoring;
using FileInspection.Output;
using FileInspection.Storage;

namespace FileInspection.Cli;

public static class MonitorCommand
{
    public static async Task<int> RunAsync(ParsedArgs args)
    {
        if (!EtwCreationMonitor.IsElevated())
        {
            Console.Error.WriteLine("错误：监视内核文件事件需要管理员权限，请在“以管理员身份运行”的终端中执行 monitor。");
            Console.Error.WriteLine("（list / verify / export / clear 不需要管理员权限。）");
            return 2;
        }

        var filter = MonitorFilter.Create(
            args.GetAll("--include"),
            args.GetAll("--exclude"),
            args.GetAll("--process"),
            args.GetAll("--exclude-process"),
            args.Has("--include-streams"));
        int? durationSeconds = args.GetInt("--duration", 1);
        bool quiet = args.Has("--quiet");

        using var store = new RecordStore(CommandHelpers.GetDatabasePath(args));
        var session = new MonitorSession(
            store,
            filter,
            quiet ? null : PrintLiveRecord,
            ex => Console.Error.WriteLine($"写入数据库失败：{ex.Message}"));

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        if (durationSeconds is int seconds)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        }

        if (EtwCreationMonitor.SessionExists())
        {
            Console.WriteLine($"提示：检测到已存在的 ETW 会话 {EtwCreationMonitor.SessionName}（另一个实例在运行或上次异常退出），将接管该会话。");
        }

        using var progressTimer = quiet
            ? new System.Threading.Timer(_ => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 已记录 {session.Written} 条"), null, 10_000, 10_000)
            : null;

        var startedAt = DateTime.Now;
        try
        {
            await session.RunAsync(
                () =>
                {
                    Console.WriteLine($"开始监视文件/文件夹创建（已识别 {session.Resolver.Mappings.Count} 个卷，{session.Processes.Count} 个进程）");
                    Console.WriteLine($"数据库：{store.DatabasePath}");
                    PrintFilterSummary(filter);
                    Console.WriteLine(durationSeconds is int s ? $"将在 {s} 秒后自动停止，或按 Ctrl+C 停止。" : "按 Ctrl+C 停止。");
                    Console.WriteLine();
                },
                cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        PrintStatistics(session.Statistics, session.Written, DateTime.Now - startedAt);
        return 0;
    }

    private static void PrintFilterSummary(MonitorFilter filter)
    {
        if (filter.IncludePaths.Count > 0)
        {
            Console.WriteLine("仅记录路径：" + string.Join("；", filter.IncludePaths));
        }

        // 最后一条是自动添加的数据库排除规则，不显示
        if (filter.ExcludePaths.Count > 1)
        {
            Console.WriteLine("排除路径：" + string.Join("；", filter.ExcludePaths.Take(filter.ExcludePaths.Count - 1)));
        }

        if (filter.IncludeProcesses.Count > 0)
        {
            Console.WriteLine("仅记录进程：" + string.Join("，", filter.IncludeProcesses));
        }

        if (filter.ExcludeProcesses.Count > 0)
        {
            Console.WriteLine("排除进程：" + string.Join("，", filter.ExcludeProcesses));
        }
    }

    private static void PrintLiveRecord(CreationRecord record)
    {
        Console.Write($"{record.TimeUtc.ToLocalTime():HH:mm:ss.fff}  ");
        Console.ForegroundColor = record.IsDirectory ? ConsoleColor.Cyan : ConsoleColor.Gray;
        Console.Write(TextWidth.PadRight(ReportPrinter.TypeLabel(record.IsDirectory), 6));
        Console.ResetColor();
        Console.Write("  ");
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write($"{record.ProcessName}({record.ProcessId})");
        Console.ResetColor();
        Console.WriteLine("  " + record.Path);
    }

    private static void PrintStatistics(MonitorStatistics stats, long written, TimeSpan elapsed)
    {
        Console.WriteLine();
        Console.WriteLine($"监视结束，运行 {elapsed:hh\\:mm\\:ss}。");
        Console.WriteLine($"  收到创建事件 {stats.Received} 条，记录 {stats.Recorded} 条，写入数据库 {written} 条");

        var skipped = new (SkipReason Reason, string Label)[]
        {
            (SkipReason.PathFiltered, "路径过滤"),
            (SkipReason.ProcessFiltered, "进程过滤"),
            (SkipReason.AlternateStream, "备用数据流"),
            (SkipReason.NonFileDevice, "非文件设备"),
            (SkipReason.SelfProcess, "本程序自身"),
            (SkipReason.EmptyName, "无文件名"),
        };
        var parts = skipped.Where(s => stats.Skipped(s.Reason) > 0).Select(s => $"{s.Label} {stats.Skipped(s.Reason)}").ToList();
        if (parts.Count > 0)
        {
            Console.WriteLine("  跳过：" + string.Join("，", parts));
        }

        if (stats.EventsLost > 0)
        {
            Console.WriteLine($"  警告：ETW 丢失事件 {stats.EventsLost} 条（系统繁忙或处理过慢），部分创建可能未被记录。");
        }

        if (stats.Errors > 0)
        {
            Console.WriteLine($"  警告：处理事件出错 {stats.Errors} 次，最近一次：{stats.LastError}");
        }
    }
}
