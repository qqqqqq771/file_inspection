using FileInspection.Native;
using FileInspection.Paths;

namespace FileInspection.Verification;

/// <summary>检查注册表项或值是否存在。只打开项读取元数据，不读取值的内容。</summary>
public static class RegistryProbe
{
    /// <param name="nativeKeyPath">项的 NT 路径（\REGISTRY\MACHINE\... 或 \REGISTRY\USER\...）。</param>
    /// <param name="valueName">要检查的值名称（默认值为空字符串）；为 null 时只检查项。</param>
    public static ProbeResult Probe(string nativeKeyPath, string? valueName)
    {
        if (!TrySplit(nativeKeyPath, out IntPtr root, out string subKey))
        {
            // 应用私有配置单元（\REGISTRY\A\...）等无法从外部打开
            return ProbeResult.Inaccessible(0);
        }

        // MAXIMUM_ALLOWED：只要对项有任何权限就能打开（例如 HKLM\SECURITY 只授予了 READ_CONTROL），用于判断存在性；
        // KEY_WOW64_64KEY：记录的是重定向后的真实路径，不能再被重定向
        int error = NativeMethods.RegOpenKeyEx(root, subKey, 0, NativeMethods.MAXIMUM_ALLOWED | NativeMethods.KEY_WOW64_64KEY, out var key);
        using (key)
        {
            if (error == NativeMethods.ERROR_SUCCESS)
            {
                return valueName is null ? ProbeResult.Found(false, null) : ProbeValue(key, valueName);
            }
        }

        if (error is NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND or NativeMethods.ERROR_KEY_DELETED)
        {
            // HKLM / HKU 下的第一级是配置单元的挂载点：如果它都不在（用户已注销、配置单元已卸载），不能断言项已删除
            return HiveLoaded(root, subKey) ? ProbeResult.NotFound(error) : ProbeResult.Inaccessible(error);
        }

        return ProbeResult.Inaccessible(error);
    }

    private static ProbeResult ProbeValue(Microsoft.Win32.SafeHandles.SafeRegistryHandle key, string valueName)
    {
        int size = 0;
        int error = NativeMethods.RegQueryValueEx(key, valueName, IntPtr.Zero, out _, IntPtr.Zero, ref size);
        return error switch
        {
            NativeMethods.ERROR_SUCCESS or NativeMethods.ERROR_MORE_DATA => ProbeResult.Found(false, null),
            NativeMethods.ERROR_FILE_NOT_FOUND => ProbeResult.NotFound(error),
            NativeMethods.ERROR_KEY_DELETED => ProbeResult.NotFound(error),
            _ => ProbeResult.Inaccessible(error), // 拒绝访问等
        };
    }

    private static bool HiveLoaded(IntPtr root, string subKey)
    {
        int separator = subKey.IndexOf('\\');
        string hive = separator < 0 ? subKey : subKey[..separator];
        if (hive.Length == 0)
        {
            return true;
        }

        int error = NativeMethods.RegOpenKeyEx(root, hive, 0, NativeMethods.MAXIMUM_ALLOWED | NativeMethods.KEY_WOW64_64KEY, out var key);
        key.Dispose();
        return error is not (NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND);
    }

    private static bool TrySplit(string nativeKeyPath, out IntPtr root, out string subKey)
    {
        foreach (var (prefix, handle) in new[] { (RegistryPath.MachineRoot, NativeMethods.HKEY_LOCAL_MACHINE), (RegistryPath.UserRoot, NativeMethods.HKEY_USERS) })
        {
            if (nativeKeyPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (nativeKeyPath.Length == prefix.Length || nativeKeyPath[prefix.Length] == '\\'))
            {
                root = handle;
                subKey = nativeKeyPath[prefix.Length..].TrimStart('\\');
                return true;
            }
        }

        root = IntPtr.Zero;
        subKey = "";
        return false;
    }
}
