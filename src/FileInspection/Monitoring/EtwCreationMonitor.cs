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
/// 基于实时 ETW 会话的文件/文件夹创建监视器：
/// Microsoft-Windows-Kernel-File 的 CreateNewFile 事件提供创建动作，
/// Microsoft-Windows-Kernel-Process 的进程启动/退出事件用于把 PID 映射到进程。
/// 需要管理员权限。
/// </summary>
public sealed class EtwCreationMonitor
{
    public const string SessionName = "FileInspection-CreateMonitor";

    private readonly CreationEventMapper _mapper;
    private readonly ProcessCache _processes;
    private readonly Action<CreationRecord> _sink;

    public EtwCreationMonitor(CreationEventMapper mapper, ProcessCache processes, Action<CreationRecord> sink)
    {
        _mapper = mapper;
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

        // 先启用进程事件，确保后续文件事件到达前已能识别新启动的进程
        session.EnableProvider(KernelProviders.KernelProcess, TraceEventLevel.Informational, KernelProviders.KernelProcessKeywordProcess);
        session.EnableProvider(KernelProviders.KernelFile, TraceEventLevel.Verbose, KernelProviders.KernelFileKeywordCreateNewFile);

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
            if (data.ProviderGuid == KernelProviders.KernelFile)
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
}
