namespace FileInspection.Models;

/// <summary>一次文件或文件夹创建事件。</summary>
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

    public bool IsDirectory { get; init; }

    /// <summary>显示用路径：能解析时为 Win32 路径（C:\...），否则为原始 NT 路径。</summary>
    public string Path { get; init; } = "";

    /// <summary>ETW 报告的原始 NT 设备路径（\Device\HarddiskVolume3\...）。</summary>
    public string DevicePath { get; init; } = "";

    /// <summary>NtCreateFile 的 CreateOptions，高 8 位为 CreateDisposition。</summary>
    public uint CreateOptions { get; init; }

    public ExistenceStatus Status { get; set; }

    public DateTime? VerifiedUtc { get; set; }
}
