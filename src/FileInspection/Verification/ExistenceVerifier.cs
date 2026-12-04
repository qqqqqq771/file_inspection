using System.Runtime.InteropServices;
using FileInspection.Models;
using FileInspection.Native;
using FileInspection.Paths;

namespace FileInspection.Verification;

public enum ProbeKind
{
    NotFound,
    Found,
    Inaccessible,
}

public readonly record struct ProbeResult(ProbeKind Kind, bool IsDirectory, DateTime? CreationTimeUtc, int ErrorCode)
{
    public static ProbeResult NotFound(int error) => new(ProbeKind.NotFound, false, null, error);

    public static ProbeResult Inaccessible(int error) => new(ProbeKind.Inaccessible, false, null, error);

    public static ProbeResult Found(bool isDirectory, DateTime? creationTimeUtc) => new(ProbeKind.Found, isDirectory, creationTimeUtc, 0);
}

public static class FileProbe
{
    /// <summary>
    /// 用 GetFileAttributesEx 检查路径：只读取元数据，不打开文件句柄，
    /// 不会与其他程序产生共享冲突，也不会改变文件的访问时间。
    /// </summary>
    public static ProbeResult Probe(string path)
    {
        if (NativeMethods.GetFileAttributesEx(PathUtil.ToExtendedLength(path), NativeMethods.GetFileExInfoStandard, out var data))
        {
            long fileTime = ((long)data.ftCreationTimeHigh << 32) | data.ftCreationTimeLow;
            return ProbeResult.Found(
                (data.dwFileAttributes & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0,
                fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime) : null);
        }

        int error = Marshal.GetLastWin32Error();
        return error is NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND
            ? ProbeResult.NotFound(error)
            : ProbeResult.Inaccessible(error); // 拒绝访问、设备未就绪、网络不可达等：不能断言已删除
    }
}

/// <summary>
/// 判断记录的对象是否仍存在。
/// 同一路径如果已被删除后重新创建（创建时间明显晚于记录时间），或类型变了，判定为"已被替换"。
/// 一次验证中相同路径只检查一次。
/// </summary>
public sealed class ExistenceVerifier
{
    /// <summary>ETW 时间戳与文件系统创建时间之间允许的误差。</summary>
    public static readonly TimeSpan CreationTimeTolerance = TimeSpan.FromSeconds(2);

    private readonly Func<string, ProbeResult> _probe;
    private readonly Dictionary<string, ProbeResult> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ExistenceVerifier(Func<string, ProbeResult>? probe = null) => _probe = probe ?? FileProbe.Probe;

    public int ProbedPathCount => _cache.Count;

    public ExistenceStatus Verify(CreationRecord record)
    {
        string? probePath = PathUtil.GetProbePath(record.Path, record.DevicePath);
        if (probePath is null)
        {
            return ExistenceStatus.Inaccessible;
        }

        if (!_cache.TryGetValue(probePath, out var result))
        {
            result = _probe(probePath);
            _cache[probePath] = result;
        }

        return Evaluate(record, result);
    }

    public static ExistenceStatus Evaluate(CreationRecord record, ProbeResult probe) => probe.Kind switch
    {
        ProbeKind.NotFound => ExistenceStatus.Missing,
        ProbeKind.Inaccessible => ExistenceStatus.Inaccessible,
        _ when probe.IsDirectory != record.IsDirectory => ExistenceStatus.Replaced,
        _ when probe.CreationTimeUtc is { } created && created > record.TimeUtc + CreationTimeTolerance => ExistenceStatus.Replaced,
        _ => ExistenceStatus.Exists,
    };
}
