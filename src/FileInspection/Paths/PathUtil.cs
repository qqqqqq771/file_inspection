namespace FileInspection.Paths;

public static class PathUtil
{
    /// <summary>是否为绝对的 Win32 路径（C:\... 或 \\server\share\... 或 \\?\...）。</summary>
    public static bool IsDosAbsolute(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>
    /// 计算用于检查存在性的路径：优先使用 Win32 路径；无法转换的 NT 设备路径通过 \\?\GLOBALROOT 访问；
    /// 相对路径等无法检查的返回 null。
    /// </summary>
    public static string? GetProbePath(string path, string devicePath)
    {
        if (IsDosAbsolute(path))
        {
            return path;
        }

        if (devicePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\?\GLOBALROOT" + devicePath;
        }

        return null;
    }

    /// <summary>超过 MAX_PATH 的路径加上 \\?\ 前缀，以便直接传给 Win32 API。</summary>
    public static string ToExtendedLength(string path)
    {
        if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    /// <summary>最后一级名称中含有冒号即为 NTFS 备用数据流（例如 a.exe:Zone.Identifier）。</summary>
    public static bool IsAlternateStream(string path)
    {
        int lastSeparator = path.LastIndexOf('\\');
        ReadOnlySpan<char> name = lastSeparator >= 0 ? path.AsSpan(lastSeparator + 1) : path.AsSpan();
        return name.Contains(':');
    }

    /// <summary>去掉结尾多余的反斜杠。</summary>
    public static string TrimTrailingSeparators(string path)
    {
        string trimmed = path.TrimEnd('\\');
        return trimmed.Length == 0 ? path : trimmed;
    }
}
