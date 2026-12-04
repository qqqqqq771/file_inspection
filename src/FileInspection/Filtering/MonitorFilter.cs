namespace FileInspection.Filtering;

/// <summary>要监视的内容。</summary>
[Flags]
public enum MonitorTargets
{
    None = 0,

    /// <summary>文件和文件夹的新建。</summary>
    Files = 1,

    /// <summary>注册表项的新建。</summary>
    RegistryKeys = 2,

    /// <summary>注册表值的写入。</summary>
    RegistryValues = 4,

    Registry = RegistryKeys | RegistryValues,
    All = Files | Registry,
}

/// <summary>监视时的过滤规则。</summary>
public sealed class MonitorFilter
{
    public List<WildcardPattern> IncludePaths { get; } = [];

    public List<WildcardPattern> ExcludePaths { get; } = [];

    public List<ProcessPattern> IncludeProcesses { get; } = [];

    public List<ProcessPattern> ExcludeProcesses { get; } = [];

    /// <summary>是否记录 NTFS 备用数据流（例如下载文件附带的 :Zone.Identifier）。</summary>
    public bool IncludeStreams { get; set; }

    public MonitorTargets Targets { get; set; } = MonitorTargets.All;

    /// <summary>
    /// 由文本规则构建（命令行参数与 UI 设置共用）。空白项忽略；进程项可用逗号分隔多个。
    /// 路径规则对文件和注册表都适用：设置了"只记录这些路径"后，不匹配的文件和注册表记录都不记录。
    /// </summary>
    public static MonitorFilter Create(
        IEnumerable<string> includePaths,
        IEnumerable<string> excludePaths,
        IEnumerable<string> includeProcesses,
        IEnumerable<string> excludeProcesses,
        bool includeStreams,
        MonitorTargets targets = MonitorTargets.All)
    {
        var filter = new MonitorFilter { IncludeStreams = includeStreams, Targets = targets };
        filter.IncludePaths.AddRange(NonBlank(includePaths).Select(WildcardPattern.ForPath));
        filter.ExcludePaths.AddRange(NonBlank(excludePaths).Select(WildcardPattern.ForPath));
        filter.IncludeProcesses.AddRange(SplitList(includeProcesses).Select(ProcessPattern.Parse));
        filter.ExcludeProcesses.AddRange(SplitList(excludeProcesses).Select(ProcessPattern.Parse));
        return filter;
    }

    public bool Monitors(MonitorTargets target) => (Targets & target) != 0;

    public bool IsPathAllowed(string path)
    {
        if (IncludePaths.Count > 0 && !IncludePaths.Exists(p => p.IsMatch(path)))
        {
            return false;
        }

        return !ExcludePaths.Exists(p => p.IsMatch(path));
    }

    public bool IsProcessAllowed(string name, string? imagePath)
    {
        if (IncludeProcesses.Count > 0 && !IncludeProcesses.Exists(p => p.IsMatch(name, imagePath)))
        {
            return false;
        }

        return !ExcludeProcesses.Exists(p => p.IsMatch(name, imagePath));
    }

    private static IEnumerable<string> NonBlank(IEnumerable<string> values) =>
        values.Select(v => v.Trim()).Where(v => v.Trim('"').Length > 0);

    private static IEnumerable<string> SplitList(IEnumerable<string> values) =>
        values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(v => v.Trim('"').Length > 0);
}
