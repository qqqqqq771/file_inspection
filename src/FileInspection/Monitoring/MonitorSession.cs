using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Paths;
using FileInspection.Processes;
using FileInspection.Storage;

namespace FileInspection.Monitoring;

/// <summary>
/// 一次监视运行：组装路径解析、进程缓存、事件映射、写库队列和 ETW 会话。命令行和 UI 面板共用。
/// 构造时会枚举当前进程（耗时几百毫秒），UI 中应在后台线程创建。
/// </summary>
public sealed class MonitorSession
{
    private readonly EtwCreationMonitor _monitor;
    private readonly RecordPipeline _pipeline;
    private readonly KeyObjectResolver? _keyResolver;

    /// <param name="filter">过滤规则。会在末尾追加一条排除数据库自身文件的规则。</param>
    public MonitorSession(RecordStore store, MonitorFilter filter, Action<CreationRecord>? onRecord, Action<Exception>? onWriteError)
    {
        if (filter.Targets == MonitorTargets.None)
        {
            throw new ArgumentException("没有选择要监视的内容（文件、注册表项、注册表值至少选一项）。", nameof(filter));
        }

        // 不记录数据库自身及其 -wal / -shm / -journal 文件，避免在其他实例运行 verify 时产生自我记录
        filter.ExcludePaths.Add(WildcardPattern.ForPath(store.DatabasePath + "*"));
        Filter = filter;

        Resolver = new DevicePathResolver();
        Processes = new ProcessCache(Resolver);
        Processes.SeedFromRunningProcesses();

        var mapper = new CreationEventMapper(Resolver, Processes, filter, Environment.ProcessId);
        RegistryEventMapper? registry = null;
        if (filter.Monitors(MonitorTargets.Registry))
        {
            _keyResolver = KeyObjectResolver.TryCreate();
            registry = new RegistryEventMapper(Processes, filter, Environment.ProcessId, RegistryPath.CurrentUserSid, _keyResolver);
        }

        _pipeline = new RecordPipeline(store, onRecord, onWriteError);
        _monitor = new EtwCreationMonitor(mapper, registry, filter.Targets, Processes, _pipeline.Post);
    }

    public MonitorFilter Filter { get; }

    public DevicePathResolver Resolver { get; }

    public ProcessCache Processes { get; }

    public MonitorStatistics Statistics => _monitor.Statistics;

    /// <summary>已写入数据库的记录数。</summary>
    public long Written => _pipeline.Written;

    /// <summary>
    /// 能否解析监视开始前就已打开的注册表项（需要句柄表中的对象地址）。
    /// 为 false 时这些项上的写入会因"键名未知"而跳过。只在监视注册表时有意义。
    /// </summary>
    public bool CanResolvePreopenedKeys => _keyResolver is not null;

    /// <summary>
    /// 在专用后台线程上运行 ETW 会话，直到 <paramref name="token"/> 取消；
    /// 返回前等待队列中的记录全部写入数据库。
    /// </summary>
    /// <param name="onStarted">提供程序全部启用后调用（在后台线程上）。</param>
    public async Task RunAsync(Action? onStarted, CancellationToken token)
    {
        try
        {
            await Task.Factory.StartNew(
                () => _monitor.Run(onStarted, token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
        }
        finally
        {
            _keyResolver?.Dispose();
            await _pipeline.CompleteAsync().ConfigureAwait(false);
        }
    }
}
