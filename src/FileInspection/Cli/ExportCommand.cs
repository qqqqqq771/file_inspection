using FileInspection.Output;

namespace FileInspection.Cli;

public static class ExportCommand
{
    public static int Run(ParsedArgs args)
    {
        string output = args.Get("--out") ?? throw new CliException("请用 --out 指定导出文件，例如 --out records.csv");
        ExportFormat format = args.Get("--format")?.Trim().ToLowerInvariant() switch
        {
            null => RecordExporter.FormatFromPath(output),
            "csv" => ExportFormat.Csv,
            "json" => ExportFormat.Json,
            var other => throw new CliException($"--format 只能是 csv 或 json，实际为“{other}”"),
        };

        var filter = FilterParsing.Build(args);
        using var store = CommandHelpers.OpenExisting(args);
        string fullPath = Path.GetFullPath(output);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        long count;
        using (var stream = File.Create(fullPath))
        {
            count = RecordExporter.Write(stream, store.Query(filter), format);
        }

        Console.WriteLine($"已导出 {count} 条记录到 {fullPath}");
        return 0;
    }
}
