using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Ui;

/// <summary>面板筛选栏的内容。时间范围是相对的，每次刷新时按当前时间重新计算。</summary>
internal sealed record RecordQuery(
    string ProcessText,
    string PathText,
    IReadOnlyList<RecordKind> Kinds,
    IReadOnlyList<ExistenceStatus> Statuses,
    TimeSpan? Within)
{
    public static RecordQuery Empty { get; } = new("", "", [], [], null);

    /// <summary>进程可用逗号分隔多个，路径可用分号分隔多个；语义与命令行 --process / --path 相同。</summary>
    public RecordFilter ToFilter(DateTime nowUtc)
    {
        var filter = new RecordFilter();
        filter.Kinds.UnionWith(Kinds);
        foreach (string process in Split(ProcessText, ','))
        {
            filter.Processes.Add(ProcessPattern.Parse(process));
        }

        foreach (string path in Split(PathText, ';'))
        {
            filter.Paths.Add(WildcardPattern.ForPath(path));
        }

        foreach (var status in Statuses)
        {
            filter.Statuses.Add(status);
        }

        if (Within is { } within)
        {
            filter.SinceUtc = nowUtc - within;
        }

        return filter;
    }

    private static IEnumerable<string> Split(string text, char separator) =>
        text.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part.Trim('"').Trim().Length > 0);
}
