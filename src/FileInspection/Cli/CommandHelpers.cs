using FileInspection.Storage;

namespace FileInspection.Cli;

internal static class CommandHelpers
{
    public static string GetDatabasePath(ParsedArgs args) => Path.GetFullPath(args.Get("--db") ?? RecordStore.DefaultPath);

    /// <summary>读取类命令要求数据库已存在，避免误建一个空库。</summary>
    public static RecordStore OpenExisting(ParsedArgs args)
    {
        string path = GetDatabasePath(args);
        if (!File.Exists(path))
        {
            throw new CliException($"数据库不存在：{path}\n请先运行 monitor 记录数据，或用 --db 指定数据库路径。");
        }

        return new RecordStore(path);
    }
}
