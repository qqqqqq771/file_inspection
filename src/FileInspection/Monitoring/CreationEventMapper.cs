using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Paths;
using FileInspection.Processes;

namespace FileInspection.Monitoring;

public enum SkipReason
{
    None,
    SelfProcess,
    EmptyName,
    NonFileDevice,
    AlternateStream,
    PathFiltered,
    ProcessFiltered,

    /// <summary>无法确定注册表项的名称（例如内核组件的句柄，或监视开始前打开、已关闭的句柄）。</summary>
    UnknownKey,

    /// <summary>同一进程实例重复写入同一个注册表值。</summary>
    DuplicateWrite,
}

/// <summary>把一条 CreateNewFile 事件转换为记录，并应用过滤规则。与 ETW 解耦，便于测试。</summary>
public sealed class CreationEventMapper
{
    // 这些设备上的"创建"不是磁盘上的文件
    private static readonly string[] NonFileDevices =
    [
        @"\Device\NamedPipe",
        @"\Device\Mailslot",
        @"\Device\Afd",
        @"\Device\ConDrv",
        @"\Device\Nsi",
        @"\Device\DeviceApi",
        @"\Device\KsecDD",
        @"\Device\CNG",
    ];

    private readonly DevicePathResolver _resolver;
    private readonly ProcessCache _processes;
    private readonly MonitorFilter _filter;
    private readonly int _selfProcessId;

    public CreationEventMapper(DevicePathResolver resolver, ProcessCache processes, MonitorFilter filter, int selfProcessId)
    {
        _resolver = resolver;
        _processes = processes;
        _filter = filter;
        _selfProcessId = selfProcessId;
    }

    public CreationRecord? Map(int processId, DateTime timeUtc, uint createOptions, string? ntFileName, out SkipReason reason)
    {
        if (processId == _selfProcessId)
        {
            reason = SkipReason.SelfProcess;
            return null;
        }

        if (string.IsNullOrWhiteSpace(ntFileName))
        {
            reason = SkipReason.EmptyName;
            return null;
        }

        string devicePath = PathUtil.TrimTrailingSeparators(ntFileName);
        if (IsNonFileDevice(devicePath))
        {
            reason = SkipReason.NonFileDevice;
            return null;
        }

        if (!_filter.IncludeStreams && PathUtil.IsAlternateStream(devicePath))
        {
            reason = SkipReason.AlternateStream;
            return null;
        }

        string path = _resolver.TryToDosPath(devicePath) ?? devicePath;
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
        return new CreationRecord
        {
            TimeUtc = timeUtc,
            ProcessId = processId,
            ProcessName = process.Name,
            ProcessPath = process.ImagePath ?? "",
            ProcessStartUtc = process.StartTimeUtc,
            Kind = CreateOptionsInfo.IsDirectory(createOptions) ? RecordKind.Directory : RecordKind.File,
            Path = path,
            DevicePath = devicePath,
            CreateOptions = createOptions,
            Status = ExistenceStatus.Unverified,
        };
    }

    private static bool IsNonFileDevice(string devicePath)
    {
        foreach (string device in NonFileDevices)
        {
            if (devicePath.StartsWith(device, StringComparison.OrdinalIgnoreCase)
                && (devicePath.Length == device.Length || devicePath[device.Length] == '\\'))
            {
                return true;
            }
        }

        return false;
    }
}
