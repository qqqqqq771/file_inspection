using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Paths;
using FileInspection.Processes;

namespace FileInspection.Monitoring;

/// <summary>从系统句柄表解析项对象地址（见 <see cref="KeyObjectResolver"/>）。测试中可替换。</summary>
public interface IKeyNameSource
{
    string? TryResolve(ulong keyObject);

    void Forget(ulong keyObject);

    /// <summary>读取当前所有已打开项的名称。在后台线程上调用，可能与另外两个方法同时运行。</summary>
    OpenKeySnapshot? CaptureOpenKeys();
}

/// <summary>
/// 把 Kernel-Registry 事件转换为记录。与 ETW 解耦，便于测试。
///
/// SetValueKey 事件不带项名称，只有 KeyObject（项对象的内核地址）；CreateKey 的 RelativeName 也是相对于 BaseObject 的。
/// 因此要跟踪 OpenKey / CreateKey / CloseKey，维护"对象地址 → 项路径"的映射；
/// 监视开始前就已打开的项没有 OpenKey 事件：会话启动后在后台读取一次所有已打开项的名称
/// （<see cref="StartPreload"/>），事件处理追上读取时刻后合并进映射（<see cref="Advance"/>）；
/// 在此之前或仍然未知的项，交给 <see cref="IKeyNameSource"/> 从句柄表现查。
///
/// 只在 ETW 回调线程上调用，不是线程安全的。
/// </summary>
public sealed class RegistryEventMapper
{
    private const int MaxTrackedKeys = 500_000;
    private const int MaxRememberedWrites = 100_000;
    private const int MaxClosedBeforeSnapshot = 1_000_000;

    private readonly Dictionary<ulong, string> _names = new();
    private readonly HashSet<string> _writes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProcessCache _processes;
    private readonly MonitorFilter _filter;
    private readonly int _selfProcessId;
    private readonly string? _currentUserSid;
    private readonly IKeyNameSource? _fallback;
    private readonly HashSet<ulong> _closedBeforeSnapshot = new();
    private Task<OpenKeySnapshot?>? _preload;

    public RegistryEventMapper(ProcessCache processes, MonitorFilter filter, int selfProcessId, string? currentUserSid, IKeyNameSource? fallback)
    {
        _processes = processes;
        _filter = filter;
        _selfProcessId = selfProcessId;
        _currentUserSid = currentUserSid;
        _fallback = fallback;
    }

    /// <summary>当前跟踪的已打开项数量。</summary>
    public int TrackedKeyCount => _names.Count;

    /// <summary>从监视开始时的快照中合并进来的项数量；尚未合并时为 null。</summary>
    public int? PreloadedKeyCount { get; private set; }

    /// <summary>读取快照的用时；尚未合并或读取失败时为 null。</summary>
    public TimeSpan? PreloadDuration { get; private set; }

    /// <summary>
    /// 在后台读取当前所有已打开项的名称。应在 ETW 会话启用注册表事件之后调用：
    /// 这样读取时刻之前打开/关闭的项都能从事件中看到，用于判断快照中哪些条目已经失效。
    /// </summary>
    public void StartPreload()
    {
        if (_fallback is null || _preload is not null || PreloadedKeyCount is not null)
        {
            return;
        }

        var source = _fallback;
        _preload = Task.Run(source.CaptureOpenKeys);
    }

    /// <summary>
    /// 处理每个注册表事件之前调用。快照读取完成、并且事件已经处理到快照时刻时，把快照合并进映射：
    /// 快照时刻之前已经关闭的对象跳过（地址可能已被复用），已通过事件知道名称的对象以事件为准。
    /// </summary>
    /// <returns>本次调用是否完成了合并。</returns>
    public bool Advance(DateTime eventTimeUtc)
    {
        if (_preload is not { IsCompleted: true } task)
        {
            return false;
        }

        OpenKeySnapshot? snapshot = task.IsCompletedSuccessfully ? task.Result : null;
        _ = task.Exception; // 读取失败时只是退回到现查句柄表
        if (snapshot is not null && eventTimeUtc < snapshot.TakenUtc)
        {
            return false;
        }

        int added = 0;
        if (snapshot is not null)
        {
            foreach (var (keyObject, name) in snapshot.Names)
            {
                if (_names.Count >= MaxTrackedKeys)
                {
                    break;
                }

                if (!_closedBeforeSnapshot.Contains(keyObject) && _names.TryAdd(keyObject, RegistryPath.NormalizeNative(name)))
                {
                    added++;
                }
            }

            PreloadDuration = snapshot.Duration;
        }

        EndPreload();
        PreloadedKeyCount = added;
        return true;
    }

    /// <summary>处理 OpenKey / CreateKey：记住新句柄对应的项路径。返回该项的 NT 路径，无法确定时返回 null。</summary>
    public string? OnKeyOpened(int processId, in KeyOpenPayload e)
    {
        if (processId == _selfProcessId || !e.Succeeded || e.KeyObject == 0)
        {
            return null;
        }

        string? name = ResolveOpenedName(e);
        if (name is null)
        {
            // 地址被复用但名称未知：去掉可能残留的旧名称
            _names.Remove(e.KeyObject);
            return null;
        }

        if (_names.Count >= MaxTrackedKeys)
        {
            // 防止 CloseKey 丢失时无限增长；清空后仍可从句柄表补回
            _names.Clear();
        }

        _names[e.KeyObject] = name;
        _fallback?.Forget(e.KeyObject);
        return name;
    }

    /// <summary>处理 CloseKey：句柄关闭后对象地址可能被复用。</summary>
    public void OnKeyClosed(int processId, ulong keyObject)
    {
        // 本进程解析名称时会复制别的进程的句柄再关闭副本，这不代表原句柄已关闭
        if (processId == _selfProcessId)
        {
            return;
        }

        _names.Remove(keyObject);
        if (_preload is not null)
        {
            if (_closedBeforeSnapshot.Count >= MaxClosedBeforeSnapshot)
            {
                // 快照迟迟没有完成：放弃，只用现查句柄表
                EndPreload();
                PreloadedKeyCount = 0;
                return;
            }

            _closedBeforeSnapshot.Add(keyObject);
        }
    }

    private void EndPreload()
    {
        _preload = null;
        _closedBeforeSnapshot.Clear();
        _closedBeforeSnapshot.TrimExcess();
    }

    /// <summary>CreateKey 的 Disposition 为"新建"时调用。</summary>
    /// <param name="nativeKeyName"><see cref="OnKeyOpened"/> 的返回值。</param>
    public CreationRecord? MapCreatedKey(int processId, DateTime timeUtc, string? nativeKeyName, out SkipReason reason)
    {
        if (processId == _selfProcessId)
        {
            reason = SkipReason.SelfProcess;
            return null;
        }

        if (nativeKeyName is null)
        {
            reason = SkipReason.UnknownKey;
            return null;
        }

        string path = RegistryPath.ToFriendly(nativeKeyName, _currentUserSid);
        if (!_filter.IsPathAllowed(path))
        {
            reason = SkipReason.PathFiltered;
            return null;
        }

        var process = _processes.Get(processId, timeUtc);
        if (!_filter.IsProcessAllowed(process.Name, process.ImagePath))
        {
            reason = SkipReason.ProcessFiltered;
            return null;
        }

        reason = SkipReason.None;
        return CreateRecord(RecordKind.RegistryKey, process, timeUtc, path, nativeKeyName, valueName: null);
    }

    /// <summary>
    /// 处理成功的 SetValueKey。同一个进程实例反复写同一个值只记录第一次（例如程序定期保存窗口位置），
    /// 避免记录被刷屏。
    /// </summary>
    public CreationRecord? MapValueSet(int processId, DateTime timeUtc, in ValueSetPayload e, out SkipReason reason)
    {
        if (processId == _selfProcessId)
        {
            reason = SkipReason.SelfProcess;
            return null;
        }

        string? keyName = e.KeyName.StartsWith('\\') ? RegistryPath.NormalizeNative(e.KeyName) : Lookup(e.KeyObject);
        if (keyName is null)
        {
            reason = SkipReason.UnknownKey;
            return null;
        }

        string path = RegistryPath.CombineValue(RegistryPath.ToFriendly(keyName, _currentUserSid), e.ValueName);
        if (!_filter.IsPathAllowed(path))
        {
            reason = SkipReason.PathFiltered;
            return null;
        }

        var process = _processes.Get(processId, timeUtc);
        if (!_filter.IsProcessAllowed(process.Name, process.ImagePath))
        {
            reason = SkipReason.ProcessFiltered;
            return null;
        }

        if (_writes.Count >= MaxRememberedWrites)
        {
            _writes.Clear();
        }

        string writeKey = $"{processId}|{process.StartTimeUtc?.Ticks}|{keyName}|{e.ValueName}";
        if (!_writes.Add(writeKey))
        {
            reason = SkipReason.DuplicateWrite;
            return null;
        }

        reason = SkipReason.None;
        return CreateRecord(RecordKind.RegistryValue, process, timeUtc, path, keyName, e.ValueName);
    }

    private string? ResolveOpenedName(in KeyOpenPayload e)
    {
        // 绝对路径（例如 \REGISTRY\MACHINE\...，WOW64 重定向后的路径也是这种形式）
        if (e.RelativeName.StartsWith('\\'))
        {
            return RegistryPath.NormalizeNative(e.RelativeName);
        }

        if (e.BaseName.StartsWith('\\'))
        {
            return RegistryPath.NormalizeNative(RegistryPath.Combine(e.BaseName, e.RelativeName));
        }

        if (e.BaseObject == 0)
        {
            return null;
        }

        string? baseName = Lookup(e.BaseObject);
        return baseName is null ? null : RegistryPath.NormalizeNative(RegistryPath.Combine(baseName, e.RelativeName));
    }

    private string? Lookup(ulong keyObject)
    {
        if (_names.TryGetValue(keyObject, out string? name))
        {
            return name;
        }

        name = _fallback?.TryResolve(keyObject);
        if (name is null)
        {
            return null;
        }

        name = RegistryPath.NormalizeNative(name);
        _names[keyObject] = name;
        return name;
    }

    private static CreationRecord CreateRecord(
        RecordKind kind, ProcessIdentity process, DateTime timeUtc, string path, string nativeKeyName, string? valueName) => new()
    {
        TimeUtc = timeUtc,
        ProcessId = process.ProcessId,
        ProcessName = process.Name,
        ProcessPath = process.ImagePath ?? "",
        ProcessStartUtc = process.StartTimeUtc,
        Kind = kind,
        Path = path,
        DevicePath = nativeKeyName,
        ValueName = valueName,
        Status = ExistenceStatus.Unverified,
    };
}
