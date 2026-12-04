using FileInspection.Models;
using FileInspection.Output;
using FileInspection.Storage;
using FileInspection.Verification;

namespace FileInspection.Cli;

public static class VerifyCommand
{
    public static int Run(ParsedArgs args)
    {
        var filter = FilterParsing.Build(args);
        var mode = FilterParsing.ParseGroupMode(args.Get("--by"));
        string show = (args.Get("--show") ?? "none").Trim().ToLowerInvariant();
        if (show is not ("none" or "missing" or "all"))
        {
            throw new CliException($"--show 只能是 none、missing 或 all，实际为“{show}”");
        }

        using var store = CommandHelpers.OpenExisting(args);
        var accumulator = new GroupAccumulator(mode);
        var details = new Dictionary<GroupKey, List<CreationRecord>>();

        var summary = RecordVerification.VerifyAll(store, filter, record =>
        {
            accumulator.Add(record);
            if (show == "all" || (show == "missing" && record.Status != ExistenceStatus.Exists))
            {
                var key = GroupKey.Of(record, mode);
                if (!details.TryGetValue(key, out var list))
                {
                    list = [];
                    details[key] = list;
                }

                list.Add(record);
            }
        });

        if (summary.Total == 0)
        {
            Console.WriteLine("没有符合条件的记录。");
            return 0;
        }

        var groups = accumulator.ToList();
        Console.WriteLine(
            $"验证完成：{summary.Total} 条记录（{summary.ProbedPathCount} 个不同路径），状态有变化 {summary.Changed} 条，用时 {summary.Elapsed.TotalSeconds:F1} 秒。");
        Console.WriteLine();
        ReportPrinter.PrintSummaryTable(groups, mode);

        if (show != "none")
        {
            foreach (var group in groups)
            {
                if (!details.TryGetValue(group.Key, out var list))
                {
                    continue;
                }

                Console.WriteLine();
                ReportPrinter.PrintGroupHeader(group, mode);
                foreach (var record in list.OrderByDescending(r => r.TimeUtc))
                {
                    ReportPrinter.PrintRecordLine(record);
                }
            }
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine("提示：加 --show missing 列出已不存在/已被替换/无法确认的项，或用 list --status missing 查看。");
        }

        return 0;
    }
}
