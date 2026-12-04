namespace FileInspection.Cli;

public static class ClearCommand
{
    public static int Run(ParsedArgs args)
    {
        var filter = FilterParsing.Build(args);
        using var store = CommandHelpers.OpenExisting(args);
        long count = store.Count(filter);
        if (count == 0)
        {
            Console.WriteLine("没有符合条件的记录。");
            return 0;
        }

        if (!args.Has("--yes"))
        {
            if (Console.IsInputRedirected)
            {
                throw new CliException("非交互环境下删除记录需要加 --yes 确认。");
            }

            Console.Write($"将删除{(filter.IsEmpty ? "全部" : "符合条件的")} {count} 条记录，确认吗？(y/N) ");
            string? answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes" or "是"))
            {
                Console.WriteLine("已取消。");
                return 0;
            }
        }

        int deleted = store.Delete(filter);
        Console.WriteLine($"已删除 {deleted} 条记录。");
        return 0;
    }
}
