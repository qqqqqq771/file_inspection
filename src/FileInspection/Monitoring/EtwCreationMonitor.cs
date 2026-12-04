using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Processes;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace FileInspection.Monitoring;

public sealed class MonitorStatistics
{
    private readonly long[] _skipped = new long[Enum.GetValues<SkipReason>().Length];
    private long _received;
    private long _recorded;
    private long _errors;

    public long Received => Interlocked.Read(ref _received);

    public long Recorded => Interlocked.Read(ref _recorded);

    public long Errors => Interlocked.Read(ref _errors);

    public int EventsLost { get; internal set; }

    /// <summary>监视开始时已打开、从句柄表读取到名称的注册表项数量；未监视注册表或尚未读取完成时为 null。</summary>
    public int? PreopenedKeys { get; internal set; }

    /// <summary>读取这些项名称的用时。</summary>
    public TimeSpan? PreopenedKeysDuration { get; internal set; }

    public string? LastError { get; private set; }

    public long Skipped(SkipReason reason) => Interlocked.Read(ref _skipped[(int)reason]);

    internal void OnReceived() => Interlocked.Increment(ref _received);

    internal void OnRecorded() => Interlocked.Increment(ref _recorded);

    internal void OnSkipped(SkipReason reason) => Interlocked.Increment(ref _skipped[(int)reason]);

    internal void OnError(Exception ex)
    {
        Interlocked.Increment(ref _errors);
        LastError = ex.Message;
    }
}

/// <summary>
/// 基于实时 ETW 会话的创建监视器：
/// Microsoft-Windows-Kernel-File 的 CreateNewFile 事件提供文件/文件夹的新建，
/// Microsoft-Windows-Kernel-Registry 的 CreateKey / SetValueKey 事件提供注册表项的新建和值的写入，
/// Microsoft-Windows-Kernel-Process 的进程启动/退出事件用于把 PID 映射到进程。
/// 需要管理员权限。
/// </summary>
public sealed class EtwCreationMonitor
{
    public const string SessionName = "FileInspection-CreateMonitor";

    private readonly CreationEventMapper _mapper;
    private readonly RegistryEventMapper? _registry;
    private readonly MonitorTargets _targets;
    private readonly ProcessCache _processes;
    private readonly Action<CreationRecord> _sink;

    /// <param name="registry">为 null 时不监视注册表。</param>
    public EtwCreationMonitor(
        CreationEventMapper mapper,
        RegistryEventMapper? registry,
        MonitorTargets targets,
        ProcessCache processes,
        Action<CreationRecord> sink)
    {
        _mapper = mapper;
        _registry = registry;
        _targets = registry is null ? targets & ~MonitorTargets.Registry : targets;
        _processes = processes;
        _sink = sink;
    }

    public MonitorStatistics Statistics { get; } = new();

    public static bool IsElevated() => TraceEventSession.IsElevated() == true;

    /// <summary>同名会话是否已存在（另一个实例正在运行，或上次异常退出遗留）。</summary>
    public static bool SessionExists() => TraceEventSession.GetActiveSessionNames().Contains(SessionName);

    /// <param name="onStarted">提供程序全部启用后调用。</param>
    /// <param name="token">取消后停止会话并返回。</param>
    public void Run(Action? onStarted, CancellationToken token)
    {
        using var session = new TraceEventSession(SessionName)
        {
            StopOnDispose = true,
            BufferSizeMB = 64,
        };

        var parser = new RegisteredTraceEventParser(session.Source);
        parser.All += OnEvent;

        // 先启用进程事件，确保后续事件到达前已能识别新启动的进程
        session.EnableProvider(KernelProviders.KernelProcess, TraceEventLevel.Informational, KernelProviders.KernelProcessKeywordProcess);
        if ((_targets & MonitorTargets.Files) != 0)
        {
            session.EnableProvider(KernelProviders.KernelFile, TraceEventLevel.Verbose, KernelProviders.KernelFileKeywordCreateNewFile);
        }

        if ((_targets & MonitorTargets.Registry) != 0)
        {
            // 即使只记录新建项，也需要 OpenKey / CloseKey 来确定相对路径所基于的项
            ulong keywords = KernelProviders.KernelRegistryKeywordCreateKey
                | KernelProviders.KernelRegistryKeywordOpenKey
                | KernelProviders.KernelRegistryKeywordCloseKey;
            if ((_targets & MonitorTargets.RegistryValues) != 0)
            {
                keywords |= KernelProviders.KernelRegistryKeywordSetValueKey;
            }

            session.EnableProvider(KernelProviders.KernelRegistry, TraceEventLevel.Verbose, keywords);

            // 事件已开始记录：此后打开/关闭的项都能看到，再读取此前已打开的项
            _registry?.StartPreload();
        }

        using var registration = token.Register(() =>
        {
            // 丢失计数只能在会话停止前查询，停止后查询会抛出 ERROR_WMI_INSTANCE_NOT_FOUND
            TryCaptureEventsLost(session);
            session.Stop(noThrow: true);
        });
        onStarted?.Invoke();

        if (!token.IsCancellationRequested)
        {
            session.Source.Process();
        }
    }

    private void TryCaptureEventsLost(TraceEventSession session)
    {
        try
        {
            Statistics.EventsLost = session.EventsLost;
        }
        catch (Exception)
        {
            // 会话已被外部停止：保留默认值
        }
    }

    private void OnEvent(TraceEvent data)
    {
        try
        {
            if (data.ProviderGuid == KernelProviders.KernelRegistry)
            {
                OnRegistryEvent(data);
            }
            else if (data.ProviderGuid == KernelProviders.KernelFile)
            {
                if ((int)data.ID == KernelProviders.EventCreateNewFile)
                {
                    OnCreateNewFile(data);
                }
            }
            else if (data.ProviderGuid == KernelProviders.KernelProcess)
            {
                switch ((int)data.ID)
                {
                    case KernelProviders.EventProcessStart:
                        string? imageName = data.PayloadByName("ImageName") as string;
                        if (string.IsNullOrEmpty(imageName))
                        {
                            imageName = ProcessStartPayload.TryReadImageName(data.EventData(), data.Version);
                        }

                        _processes.OnProcessStart(
                            PayloadConvert.ToInt32(data.PayloadByName("ProcessID")),
                            imageName,
                            PayloadConvert.ToUtcDateTime(data.PayloadByName("CreateTime")));
                        break;
                    case KernelProviders.EventProcessStop:
                        _processes.OnProcessStop(
                            PayloadConvert.ToInt32(data.PayloadByName("ProcessID")),
                            data.TimeStamp.ToUniversalTime());
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Statistics.OnError(ex);
        }
    }

    private void OnCreateNewFile(TraceEvent data)
    {
        Statistics.OnReceived();

        uint createOptions = PayloadConvert.ToUInt32(data.PayloadByName("CreateOptions"));
        string? fileName = data.PayloadByName("FileName") as string;

        // 文件创建是同步 IRP，事件在发起线程的上下文中记录，因此事件头中的 PID 就是发起进程
        var record = _mapper.Map(data.ProcessID, data.TimeStamp.ToUniversalTime(), createOptions, fileName, out var reason);
        if (record is null)
        {
            Statistics.OnSkipped(reason);
            return;
        }

        Statistics.OnRecorded();
        _sink(record);
    }

    private unsafe void OnRegistryEvent(TraceEvent data)
    {
        if (_registry is null)
        {
            return;
        }

        DateTime timeUtc = data.TimeStamp.ToUniversalTime();
        if (_registry.Advance(timeUtc))
        {
            Statistics.PreopenedKeys = _registry.PreloadedKeyCount;
            Statistics.PreopenedKeysDuration = _registry.PreloadDuration;
        }

        // 直接读取事件数据（不复制、不按名称动态解析）：OpenKey / CloseKey 每秒可能有上万条
        var payload = new ReadOnlySpan<byte>((void*)data.DataStart, data.EventDataLength);
        int pointerSize = data.PointerSize;
        switch ((int)data.ID)
        {
            case KernelProviders.EventRegistryCreateKey or KernelProviders.EventRegistryOpenKey:
                if (!RegistryEventPayload.TryParseKeyOpen(payload, pointerSize, out var opened))
                {
                    return;
                }

                string? name = _registry.OnKeyOpened(data.ProcessID, opened);
                if ((int)data.ID == KernelProviders.EventRegistryCreateKey
                    && opened.Succeeded
                    && opened.Disposition == KernelProviders.RegCreatedNewKey
                    && (_targets & MonitorTargets.RegistryKeys) != 0)
                {
                    Statistics.OnReceived();
                    Emit(_registry.MapCreatedKey(data.ProcessID, timeUtc, name, out var keyReason), keyReason);
                }

                break;

            case KernelProviders.EventRegistrySetValueKey:
                if ((_targets & MonitorTargets.RegistryValues) != 0
                    && RegistryEventPayload.TryParseValueSet(payload, pointerSize, out var written)
                    && written.Succeeded)
                {
                    Statistics.OnReceived();
                    Emit(_registry.MapValueSet(data.ProcessID, timeUtc, written, out var valueReason), valueReason);                }

                break;

            case KernelProviders.EventRegistryCloseKey:
                if (RegistryEventPayload.TryReadKeyObject(payload, pointerSize, out ulong keyObject))
                {
                    _registry.OnKeyClosed(data.ProcessID, keyObject);
                }

                break;
        }
    }

    private void Emit(CreationRecord? record, SkipReason reason)
    {
        if (record is null)
        {
            Statistics.OnSkipped(reason);
            return;
        }

        Statistics.OnRecorded();
        _sink(record);
    }
}
