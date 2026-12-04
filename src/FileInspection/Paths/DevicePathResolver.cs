using System.Runtime.InteropServices;
using FileInspection.Native;

namespace FileInspection.Paths;

/// <summary>
/// 把 ETW 报告的 NT 设备路径（\Device\HarddiskVolume3\Users\...）转换为 Win32 路径（C:\Users\...）。
/// 覆盖：带盘符的卷、挂载到文件夹的卷、无盘符的卷（转换为 \\?\Volume{GUID}\...）、光驱等设备、网络路径（UNC）。
/// </summary>
public sealed class DevicePathResolver
{
    public readonly record struct DeviceMapping(string DevicePrefix, string DosRoot);

    private static readonly long RefreshIntervalMs = 5000;

    private readonly Func<IReadOnlyList<DeviceMapping>> _loader;
    private readonly object _refreshLock = new();
    private volatile DeviceMapping[] _mappings;
    private long _lastRefreshTick;

    public DevicePathResolver()
        : this(LoadSystemMappings)
    {
    }

    /// <summary>供测试注入映射表。</summary>
    internal DevicePathResolver(Func<IReadOnlyList<DeviceMapping>> loader)
    {
        _loader = loader;
        _mappings = Sort(loader());
        _lastRefreshTick = Environment.TickCount64;
    }

    public IReadOnlyList<DeviceMapping> Mappings => _mappings;

    /// <summary>尝试转换为 Win32 路径；无法识别的设备返回 null。</summary>
    public string? TryToDosPath(string ntPath)
    {
        if (string.IsNullOrEmpty(ntPath))
        {
            return null;
        }

        if (ntPath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            string rest = ntPath[4..];
            return rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + rest[4..] : rest;
        }

        if (TryStripPrefix(ntPath, @"\Device\Mup\", out string mup))
        {
            return @"\\" + StripRedirectorPrefix(mup);
        }

        if (TryStripPrefix(ntPath, @"\Device\LanmanRedirector\", out string lanman))
        {
            return @"\\" + StripRedirectorPrefix(lanman);
        }

        string? dos = Match(ntPath, _mappings);
        if (dos is null && ntPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) && TryRefresh())
        {
            // 可能是监视期间新插入的 U 盘等设备
            dos = Match(ntPath, _mappings);
        }

        return dos;
    }

    private static string? Match(string ntPath, DeviceMapping[] mappings)
    {
        foreach (var mapping in mappings)
        {
            string prefix = mapping.DevicePrefix;
            if (!ntPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ntPath.Length == prefix.Length)
            {
                return mapping.DosRoot + @"\";
            }

            // 必须在路径分隔符处结束，避免 HarddiskVolume1 误匹配 HarddiskVolume10
            if (ntPath[prefix.Length] == '\\')
            {
                return mapping.DosRoot + ntPath[prefix.Length..];
            }
        }

        return null;
    }

    private static bool TryStripPrefix(string value, string prefix, out string rest)
    {
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            rest = value[prefix.Length..];
            return true;
        }

        rest = "";
        return false;
    }

    /// <summary>去掉重定向器会话前缀，例如 ";LanmanRedirector\;Z:000000000001a2b3\server\share" → "server\share"。</summary>
    private static string StripRedirectorPrefix(string rest)
    {
        while (rest.StartsWith(';'))
        {
            int separator = rest.IndexOf('\\');
            if (separator < 0)
            {
                return "";
            }

            rest = rest[(separator + 1)..];
        }

        return rest;
    }

    private bool TryRefresh()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastRefreshTick) < RefreshIntervalMs)
        {
            return false;
        }

        lock (_refreshLock)
        {
            if (now - Interlocked.Read(ref _lastRefreshTick) < RefreshIntervalMs)
            {
                return false;
            }

            Interlocked.Exchange(ref _lastRefreshTick, now);
            try
            {
                _mappings = Sort(_loader());
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // 按前缀长度降序，保证最长匹配优先
    private static DeviceMapping[] Sort(IReadOnlyList<DeviceMapping> mappings) =>
        mappings
            .Where(m => !string.IsNullOrEmpty(m.DevicePrefix))
            .Select(m => m with { DevicePrefix = m.DevicePrefix.TrimEnd('\\'), DosRoot = m.DosRoot.TrimEnd('\\') })
            .OrderByDescending(m => m.DevicePrefix.Length)
            .ToArray();

    private static IReadOnlyList<DeviceMapping> LoadSystemMappings()
    {
        var result = new List<DeviceMapping>();
        var seenDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 枚举全部卷：包括挂载到文件夹、没有盘符的卷
        var volumeBuffer = new char[1024];
        IntPtr find = NativeMethods.FindFirstVolume(volumeBuffer, (uint)volumeBuffer.Length);
        if (find != NativeMethods.INVALID_HANDLE_VALUE)
        {
            try
            {
                do
                {
                    AddVolume(NativeMethods.ReadNullTerminated(volumeBuffer), result, seenDevices);
                }
                while (NativeMethods.FindNextVolume(find, volumeBuffer, (uint)volumeBuffer.Length));
            }
            finally
            {
                NativeMethods.FindVolumeClose(find);
            }
        }

        // 2. 盘符：补充光驱等不在卷枚举结果中的设备（网络盘与 subst 由其他规则处理）
        for (char letter = 'A'; letter <= 'Z'; letter++)
        {
            string drive = letter + ":";
            foreach (string target in QueryDosDeviceTargets(drive))
            {
                if (target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)
                    && !target.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase)
                    && !target.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase)
                    && seenDevices.Add(target))
                {
                    result.Add(new DeviceMapping(target, drive));
                }
            }
        }

        return result;
    }

    private static void AddVolume(string volumeName, List<DeviceMapping> result, HashSet<string> seenDevices)
    {
        // volumeName 形如 \\?\Volume{GUID}\；QueryDosDevice 需要 Volume{GUID}
        if (!volumeName.StartsWith(@"\\?\", StringComparison.Ordinal) || !volumeName.EndsWith('\\'))
        {
            return;
        }

        var targets = QueryDosDeviceTargets(volumeName[4..^1]);
        if (targets.Count == 0 || !seenDevices.Add(targets[0]))
        {
            return;
        }

        string? mountPoint = GetMountPoints(volumeName).OrderBy(m => m.Length).FirstOrDefault();
        result.Add(new DeviceMapping(targets[0], mountPoint ?? volumeName));
    }

    private static List<string> QueryDosDeviceTargets(string deviceName)
    {
        var buffer = new char[1024];
        while (true)
        {
            uint length = NativeMethods.QueryDosDevice(deviceName, buffer, (uint)buffer.Length);
            if (length > 0)
            {
                return NativeMethods.ParseMultiString(buffer, (int)length);
            }

            if (Marshal.GetLastWin32Error() != NativeMethods.ERROR_INSUFFICIENT_BUFFER || buffer.Length >= 65536)
            {
                return [];
            }

            buffer = new char[buffer.Length * 4];
        }
    }

    private static List<string> GetMountPoints(string volumeName)
    {
        var buffer = new char[512];
        if (!NativeMethods.GetVolumePathNamesForVolumeName(volumeName, buffer, (uint)buffer.Length, out uint needed))
        {
            if (Marshal.GetLastWin32Error() != NativeMethods.ERROR_MORE_DATA || needed == 0)
            {
                return [];
            }

            buffer = new char[needed];
            if (!NativeMethods.GetVolumePathNamesForVolumeName(volumeName, buffer, (uint)buffer.Length, out needed))
            {
                return [];
            }
        }

        return NativeMethods.ParseMultiString(buffer, buffer.Length);
    }
}
