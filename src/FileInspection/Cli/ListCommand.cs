using FileInspection.Output;

namespace FileInspection.Cli;

public static class ListCommand
{
    public static int Run(ParsedArgs args)
    {
        var filter = FilterParsing.Build(args);
        var mode = FilterParsing.ParseGroupMode(args.Get("--by"));
        int limit = args.GetInt("--limit", 0) ?? 20;

        using var store = CommandHelpers.OpenExisting(args);
        var groups = store.GetGroupSummaries(filter, mode);
        if (groups.Count == 0)
        {
            Console.WriteLine("没有符合条件的记录。");
            return 0;
        }

        Console.WriteLine($"共 {groups.Count} 个进程分组，{groups.Sum(g => g.Total)} 条记录。数据库：{store.DatabasePath}");
        Console.WriteLine();

        if (args.Has("--summary"))
        {
            ReportPrinter.PrintSummaryTable(groups, mode);
            return 0;
        }

        foreach (var group in groups)
        {
            ReportPrinter.PrintGroupHeader(group, mode);
            var records = store.GetGroupRecords(filter, group.Key, mode, limit == 0 ? null : limit);
            foreach (var record in records)
            {
                ReportPrinter.PrintRecordLine(record);
            }

            if (group.Total > records.Count)
            {
                Console.WriteLine($"    …… 其余 {group.Total - records.Count} 条未显示（使用 --limit 0 显示全部）");
            }

            Console.WriteLine();
        }

        return 0;
    }
}
