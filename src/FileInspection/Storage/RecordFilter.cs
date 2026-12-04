using FileInspection.Filtering;
using FileInspection.Models;

namespace FileInspection.Storage;

/// <summary>查询记录时的筛选条件（list / verify / export / clear 共用）。</summary>
public sealed class RecordFilter
{
    public List<ProcessPattern> Processes { get; } = [];

    public List<WildcardPattern> Paths { get; } = [];

    /// <summary>记录类型；为空表示全部类型。</summary>
    public HashSet<RecordKind> Kinds { get; } = [];

    public HashSet<ExistenceStatus> Statuses { get; } = [];

    public DateTime? SinceUtc { get; set; }

    public DateTime? UntilUtc { get; set; }

    public int? ProcessId { get; set; }

    /// <summary>限定为某个进程分组（UI 中选中某个分组后导出/验证/清除时使用）。</summary>
    public (GroupKey Key, GroupMode Mode)? Group { get; set; }

    public bool IsEmpty =>
        Processes.Count == 0 && Paths.Count == 0 && Kinds.Count == 0 && Statuses.Count == 0
        && SinceUtc is null && UntilUtc is null && ProcessId is null && Group is null;
}

/// <summary>按进程分类的方式。</summary>
public enum GroupMode
{
    /// <summary>按进程映像（同一个 exe 的所有实例合并）。</summary>
    Image,

    /// <summary>按进程实例（PID + 启动时间）。</summary>
    Instance,
}

public readonly record struct GroupKey(string ProcessName, string ProcessPath, int? ProcessId, DateTime? ProcessStartUtc)
{
    public static GroupKey Of(CreationRecord record, GroupMode mode) => mode == GroupMode.Instance
        ? new GroupKey(record.ProcessName, record.ProcessPath, record.ProcessId, record.ProcessStartUtc)
        : new GroupKey(record.ProcessName, record.ProcessPath, null, null);
}

/// <summary>一个进程分组的统计。</summary>
public sealed class ProcessGroupSummary
{
    public required GroupKey Key { get; init; }

    public long Total { get; set; }

    public long Files { get; set; }

    public long Directories { get; set; }

    public long RegistryKeys { get; set; }

    public long RegistryValues { get; set; }

    public long Exists { get; set; }

    public long Missing { get; set; }

    public long Replaced { get; set; }

    public long Inaccessible { get; set; }

    public long Unverified { get; set; }

    public long DistinctProcessIds { get; set; }

    public DateTime FirstUtc { get; set; }

    public DateTime LastUtc { get; set; }

    public long CountOf(RecordKind kind) => kind switch
    {
        RecordKind.File => Files,
        RecordKind.Directory => Directories,
        RecordKind.RegistryKey => RegistryKeys,
        _ => RegistryValues,
    };

    public long CountOf(ExistenceStatus status) => status switch
    {
        ExistenceStatus.Exists => Exists,
        ExistenceStatus.Missing => Missing,
        ExistenceStatus.Replaced => Replaced,
        ExistenceStatus.Inaccessible => Inaccessible,
        _ => Unverified,
    };
}

/// <summary>在内存中按进程累计统计（用于 verify，统计的是验证后的状态）。</summary>
public sealed class GroupAccumulator(GroupMode mode)
{
    private readonly Dictionary<GroupKey, (ProcessGroupSummary Summary, HashSet<int> Pids)> _groups = new();

    public GroupMode Mode { get; } = mode;

    public void Add(CreationRecord record)
    {
        var key = GroupKey.Of(record, Mode);
        if (!_groups.TryGetValue(key, out var group))
        {
            group = (new ProcessGroupSummary { Key = key, FirstUtc = record.TimeUtc, LastUtc = record.TimeUtc }, new HashSet<int>());
            _groups[key] = group;
        }

        var s = group.Summary;
        s.Total++;
        switch (record.Kind)
        {
            case RecordKind.File: s.Files++; break;
            case RecordKind.Directory: s.Directories++; break;
            case RecordKind.RegistryKey: s.RegistryKeys++; break;
            default: s.RegistryValues++; break;
        }

        switch (record.Status)
        {
            case ExistenceStatus.Exists: s.Exists++; break;
            case ExistenceStatus.Missing: s.Missing++; break;
            case ExistenceStatus.Replaced: s.Replaced++; break;
            case ExistenceStatus.Inaccessible: s.Inaccessible++; break;
            default: s.Unverified++; break;
        }

        if (record.TimeUtc < s.FirstUtc)
        {
            s.FirstUtc = record.TimeUtc;
        }

        if (record.TimeUtc > s.LastUtc)
        {
            s.LastUtc = record.TimeUtc;
        }

        if (group.Pids.Add(record.ProcessId))
        {
            s.DistinctProcessIds = group.Pids.Count;
        }
    }

    public List<ProcessGroupSummary> ToList() =>
        _groups.Values
            .Select(g => g.Summary)
            .OrderByDescending(s => s.Total)
            .ThenBy(s => s.Key.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
