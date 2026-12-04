namespace FileInspection.Models;

/// <summary>一次文件/文件夹/注册表项的新建，或一次注册表值的写入。</summary>
public sealed class CreationRecord
{
    public long Id { get; set; }

    /// <summary>事件发生时间（UTC）。</summary>
    public DateTime TimeUtc { get; init; }

    public int ProcessId { get; init; }

    /// <summary>进程映像名，例如 chrome.exe。</summary>
    public string ProcessName { get; init; } = "";

    /// <summary>进程映像完整路径；无法获取时为空字符串。</summary>
    public string ProcessPath { get; init; } = "";

    /// <summary>进程启动时间（UTC），用于区分 PID 复用。</summary>
    public DateTime? ProcessStartUtc { get; init; }

    public RecordKind Kind { get; init; }

    public bool IsDirectory => Kind == RecordKind.Directory;

    public bool IsRegistry => Kind.IsRegistry();

    /// <summary>
    /// 显示用路径。文件：能解析时为 Win32 路径（C:\...），否则为原始 NT 路径；
    /// 注册表：HKLM\... / HKCU\... / HKU\... 形式，值记录为"项路径\值名称"（默认值显示为"(默认)"）。
    /// </summary>
    public string Path { get; init; } = "";

    /// <summary>
    /// ETW 报告的原始 NT 路径。文件为 \Device\HarddiskVolume3\...；
    /// 注册表为所在项的 \REGISTRY\MACHINE\... 路径（不含值名称），验证时使用。
    /// </summary>
    public string DevicePath { get; init; } = "";

    /// <summary>注册表值的名称（默认值为空字符串）；其他类型为 null。</summary>
    public string? ValueName { get; init; }

    /// <summary>NtCreateFile 的 CreateOptions，高 8 位为 CreateDisposition。注册表记录为 0。</summary>
    public uint CreateOptions { get; init; }

    public ExistenceStatus Status { get; set; }

    public DateTime? VerifiedUtc { get; set; }
}
