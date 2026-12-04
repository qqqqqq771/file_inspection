using System.Security.Principal;
using FileInspection.Models;

namespace FileInspection.Paths;

/// <summary>
/// 注册表路径的转换。ETW 和内核使用 NT 路径（\REGISTRY\MACHINE\...、\REGISTRY\USER\&lt;SID&gt;\...），
/// 记录和显示使用短形式：HKLM\...、HKU\...，当前用户的配置单元显示为 HKCU\...。
/// </summary>
public static class RegistryPath
{
    public const string MachineRoot = @"\REGISTRY\MACHINE";
    public const string UserRoot = @"\REGISTRY\USER";

    /// <summary>默认值（名称为空）在路径中的显示名称。</summary>
    public const string DefaultValueDisplayName = "(默认)";

    private const string ClassesSuffix = "_Classes";

    private static readonly Lazy<string?> CurrentSid = new(() =>
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    });

    /// <summary>当前用户的 SID，用于把 \REGISTRY\USER\&lt;SID&gt; 显示为 HKCU。</summary>
    public static string? CurrentUserSid => CurrentSid.Value;

    /// <summary>路径是否属于注册表（短形式、长形式或 NT 形式）。</summary>
    public static bool IsRegistryPath(string path) =>
        StartsWithComponent(path, "HKLM") || StartsWithComponent(path, "HKCU") || StartsWithComponent(path, "HKU")
        || StartsWithComponent(path, "HKEY_LOCAL_MACHINE") || StartsWithComponent(path, "HKEY_CURRENT_USER")
        || StartsWithComponent(path, "HKEY_USERS") || StartsWithComponent(path, @"\REGISTRY");

    /// <summary>NT 路径 → 显示路径。无法识别的根（例如应用私有配置单元 \REGISTRY\A\...）保持原样。</summary>
    public static string ToFriendly(string ntPath, string? currentUserSid)
    {
        if (StartsWithComponent(ntPath, MachineRoot))
        {
            return "HKLM" + ntPath[MachineRoot.Length..];
        }

        if (!StartsWithComponent(ntPath, UserRoot))
        {
            return ntPath;
        }

        string rest = ntPath[UserRoot.Length..]; // "" 或 "\S-1-5-...\..."
        if (currentUserSid is not null && rest.Length > 1)
        {
            ReadOnlySpan<char> afterSlash = rest.AsSpan(1);
            if (StartsWithComponent(afterSlash, currentUserSid + ClassesSuffix))
            {
                return @"HKCU\Software\Classes" + afterSlash[(currentUserSid.Length + ClassesSuffix.Length)..].ToString();
            }

            if (StartsWithComponent(afterSlash, currentUserSid))
            {
                return "HKCU" + afterSlash[currentUserSid.Length..].ToString();
            }
        }

        return "HKU" + rest;
    }

    /// <summary>NT 路径 → 显示路径（使用当前用户的 SID）。</summary>
    public static string ToFriendly(string ntPath) => ToFriendly(ntPath, CurrentUserSid);

    /// <summary>
    /// 显示路径（或长形式 HKEY_*、PowerShell 的 HKLM:\、regedit 地址栏的 "计算机\HKEY_..."）→ NT 路径。
    /// 不是注册表路径时返回 null。
    /// </summary>
    public static string? ToNative(string path, string? currentUserSid)
    {
        string text = StripRegeditPrefix(path.Trim());
        int separator = text.IndexOf('\\');
        string root = separator < 0 ? text : text[..separator];
        string rest = separator < 0 ? "" : text[separator..];
        if (root.EndsWith(':'))
        {
            root = root[..^1]; // PowerShell 驱动器形式 HKLM:\...
        }

        switch (root.ToUpperInvariant())
        {
            case "HKLM" or "HKEY_LOCAL_MACHINE":
                return MachineRoot + rest;
            case "HKU" or "HKEY_USERS":
                return UserRoot + rest;
            case "HKCU" or "HKEY_CURRENT_USER" when currentUserSid is not null:
                if (StartsWithComponent(rest, @"\Software\Classes"))
                {
                    return UserRoot + "\\" + currentUserSid + ClassesSuffix + rest[@"\Software\Classes".Length..];
                }

                return UserRoot + "\\" + currentUserSid + rest;
        }

        return StartsWithComponent(text, @"\REGISTRY") ? text : null;
    }

    /// <summary>
    /// 规范化用户输入的注册表路径或模式（筛选与监视规则共用），使其与记录中的显示路径一致：
    /// HKEY_LOCAL_MACHINE\x → HKLM\x，HKU\&lt;当前用户 SID&gt;\x → HKCU\x，\REGISTRY\MACHINE\x → HKLM\x。
    /// 不是注册表路径时原样返回。
    /// </summary>
    public static string NormalizeUserInput(string text, string? currentUserSid)
    {
        string? native = ToNative(text, currentUserSid);
        return native is null ? text : ToFriendly(native, currentUserSid);
    }

    public static string NormalizeUserInput(string text) => NormalizeUserInput(text, CurrentUserSid);

    public static string DisplayValueName(string valueName) => valueName.Length == 0 ? DefaultValueDisplayName : valueName;

    /// <summary>值记录的显示路径：项路径\值名称。</summary>
    public static string CombineValue(string friendlyKeyPath, string valueName) =>
        friendlyKeyPath + "\\" + DisplayValueName(valueName);

    /// <summary>注册表记录所在项的显示路径：项记录为自身，值记录为去掉值名称后的项路径。</summary>
    public static string KeyPathOf(CreationRecord record)
    {
        if (record.Kind != RecordKind.RegistryValue || record.ValueName is null)
        {
            return record.Path;
        }

        string suffix = "\\" + DisplayValueName(record.ValueName);
        if (record.Path.EndsWith(suffix, StringComparison.Ordinal))
        {
            return record.Path[..^suffix.Length];
        }

        int last = record.Path.LastIndexOf('\\');
        return last > 0 ? record.Path[..last] : record.Path;
    }

    /// <summary>上一级项的显示路径；已经是根（HKLM、HKCU、HKU）时返回 null。</summary>
    public static string? Parent(string friendlyPath)
    {
        int last = friendlyPath.TrimEnd('\\').LastIndexOf('\\');
        return last > 0 ? friendlyPath[..last] : null;
    }

    /// <summary>显示路径 → 注册表编辑器可识别的长形式（HKEY_LOCAL_MACHINE\...）。无法识别时返回 null。</summary>
    public static string? ToLongForm(string friendlyPath)
    {
        int separator = friendlyPath.IndexOf('\\');
        string root = separator < 0 ? friendlyPath : friendlyPath[..separator];
        string rest = separator < 0 ? "" : friendlyPath[separator..];
        string? longRoot = root.ToUpperInvariant() switch
        {
            "HKLM" => "HKEY_LOCAL_MACHINE",
            "HKCU" => "HKEY_CURRENT_USER",
            "HKU" => "HKEY_USERS",
            _ => null,
        };
        return longRoot is null ? null : longRoot + rest;
    }

    /// <summary>规范化 NT 路径：统一根的大小写，去掉结尾的反斜杠。</summary>
    public static string NormalizeNative(string ntPath)
    {
        string trimmed = ntPath.Length > 1 ? ntPath.TrimEnd('\\') : ntPath;
        if (StartsWithComponent(trimmed, MachineRoot))
        {
            return MachineRoot + trimmed[MachineRoot.Length..];
        }

        if (StartsWithComponent(trimmed, UserRoot))
        {
            return UserRoot + trimmed[UserRoot.Length..];
        }

        return trimmed;
    }

    /// <summary>拼接相对路径（ETW 的 RelativeName 相对于 BaseObject 所指的项）。</summary>
    public static string Combine(string basePath, string relative)
    {
        string trimmed = relative.Trim('\\');
        if (trimmed.Length == 0)
        {
            return basePath;
        }

        return basePath.EndsWith('\\') ? basePath + trimmed : basePath + "\\" + trimmed;
    }

    private static string StripRegeditPrefix(string text)
    {
        // regedit 地址栏复制出的路径带有"计算机\"或"Computer\"前缀
        int separator = text.IndexOf('\\');
        if (separator > 0 && text.AsSpan(separator + 1).StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase)
            && text.AsSpan(0, separator).IndexOfAny(":*?") < 0)
        {
            return text[(separator + 1)..];
        }

        return text;
    }

    private static bool StartsWithComponent(ReadOnlySpan<char> path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (path.Length == prefix.Length || path[prefix.Length] == '\\');
}
