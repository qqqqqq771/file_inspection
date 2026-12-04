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
/// 文件/文件夹：同一路径如果已被删除后重新创建（创建时间明显晚于记录时间），或类型变了，判定为"已被替换"。
/// 注册表项/值：只判断是否存在（注册表不记录创建时间）。
/// 一次验证中相同路径只检查一次。
/// </summary>
public sealed class ExistenceVerifier
{
    /// <summary>ETW 时间戳与文件系统创建时间之间允许的误差。</summary>
    public static readonly TimeSpan CreationTimeTolerance = TimeSpan.FromSeconds(2);

    private readonly Func<string, ProbeResult> _probe;
    private readonly Func<string, string?, ProbeResult> _registryProbe;
    private readonly Dictionary<string, ProbeResult> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="probe">检查文件路径（测试中可替换）。</param>
    /// <param name="registryProbe">检查注册表项（NT 路径）或值（测试中可替换）。</param>
    public ExistenceVerifier(Func<string, ProbeResult>? probe = null, Func<string, string?, ProbeResult>? registryProbe = null)
    {
        _probe = probe ?? FileProbe.Probe;
        _registryProbe = registryProbe ?? RegistryProbe.Probe;
    }

    public int ProbedPathCount => _cache.Count;

    public ExistenceStatus Verify(CreationRecord record)
    {
        if (record.IsRegistry)
        {
            return VerifyRegistry(record);
        }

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

    private ExistenceStatus VerifyRegistry(CreationRecord record)
    {
        if (!record.DevicePath.StartsWith('\\'))
        {
            return ExistenceStatus.Inaccessible;
        }

        string? valueName = record.Kind == RecordKind.RegistryValue ? record.ValueName ?? "" : null;

        // 缓存键与文件路径区分开；值名称可能含 \，用不会出现在路径中的字符分隔
        string cacheKey = valueName is null ? "reg:" + record.DevicePath : "reg:" + record.DevicePath + "\0" + valueName;
        if (!_cache.TryGetValue(cacheKey, out var result))
        {
            result = _registryProbe(record.DevicePath, valueName);
            _cache[cacheKey] = result;
        }

        return result.Kind switch
        {
            ProbeKind.NotFound => ExistenceStatus.Missing,
            ProbeKind.Inaccessible => ExistenceStatus.Inaccessible,
            _ => ExistenceStatus.Exists,
        };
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
