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
        var targets = ParseTargets(args);
        if (!EtwCreationMonitor.IsElevated())
        {
            Console.Error.WriteLine("错误：监视内核事件需要管理员权限，请在“以管理员身份运行”的终端中执行 monitor。");
            Console.Error.WriteLine("（list / verify / export / clear 不需要管理员权限。）");
            return 2;
        }

        var filter = MonitorFilter.Create(
            args.GetAll("--include"),
            args.GetAll("--exclude"),
            args.GetAll("--process"),
            args.GetAll("--exclude-process"),
            args.Has("--include-streams"),
            targets);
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
                    Console.WriteLine($"开始监视{DescribeTargets(targets)}（已识别 {session.Resolver.Mappings.Count} 个卷，{session.Processes.Count} 个进程）");
                    Console.WriteLine($"数据库：{store.DatabasePath}");
                    PrintFilterSummary(filter);
                    if (filter.Monitors(MonitorTargets.Registry) && !session.CanResolvePreopenedKeys)
                    {
                        Console.WriteLine("提示：无法读取系统句柄表，监视开始前已打开的注册表项上的写入将无法识别项名称。");
                    }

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

    /// <summary>--no-files / --no-registry / --no-values → 要监视的内容。</summary>
    internal static MonitorTargets ParseTargets(ParsedArgs args)
    {
        var targets = MonitorTargets.All;
        if (args.Has("--no-files"))
        {
            targets &= ~MonitorTargets.Files;
        }

        if (args.Has("--no-registry"))
        {
            targets &= ~MonitorTargets.Registry;
        }

        if (args.Has("--no-values"))
        {
            targets &= ~MonitorTargets.RegistryValues;
        }

        return targets == MonitorTargets.None
            ? throw new CliException("--no-files 与 --no-registry 同时使用时没有可监视的内容。")
            : targets;
    }

    internal static string DescribeTargets(MonitorTargets targets)
    {
        var parts = new List<string>();
        if ((targets & MonitorTargets.Files) != 0)
        {
            parts.Add("文件/文件夹新建");
        }

        if ((targets & MonitorTargets.RegistryKeys) != 0)
        {
            parts.Add("注册表项新建");
        }

        if ((targets & MonitorTargets.RegistryValues) != 0)
        {
            parts.Add("注册表值写入");
        }

        return string.Join("、", parts);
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
        Console.ForegroundColor = ReportPrinter.KindColor(record.Kind);
        Console.Write(TextWidth.PadRight(record.Kind.ToLabel(), ReportPrinter.KindLabelWidth));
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
        Console.WriteLine($"  收到事件 {stats.Received} 条，记录 {stats.Recorded} 条，写入数据库 {written} 条");

        var skipped = new (SkipReason Reason, string Label)[]
        {
            (SkipReason.PathFiltered, "路径过滤"),
            (SkipReason.ProcessFiltered, "进程过滤"),
            (SkipReason.DuplicateWrite, "重复写入同一注册表值"),
            (SkipReason.UnknownKey, "注册表项名称未知"),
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

        if (stats.PreopenedKeys is int preopened)
        {
            string duration = stats.PreopenedKeysDuration is { } d ? $"（用时 {d.TotalSeconds:0.0} 秒）" : "";
            Console.WriteLine($"  监视开始时已打开的注册表项：读取到 {preopened} 个的名称{duration}");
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
