namespace FileInspection.Filtering;

/// <summary>
/// 进程匹配模式：
/// 不含 \ 时匹配进程名（可省略 .exe，例如 chrome 与 chrome.exe 等价）；
/// 含 \ 时匹配进程完整路径（例如 C:\Program Files\*）。
/// </summary>
public sealed class ProcessPattern
{
    private ProcessPattern(WildcardPattern pattern, bool matchesPath)
    {
        Pattern = pattern;
        MatchesPath = matchesPath;
        if (!matchesPath)
        {
            WithExe = WildcardPattern.ForName(pattern.Pattern + ".exe");
        }
    }

    public WildcardPattern Pattern { get; }

    /// <summary>省略扩展名时的补充模式（pattern + ".exe"）。</summary>
    public WildcardPattern? WithExe { get; }

    public bool MatchesPath { get; }

    public static ProcessPattern Parse(string text)
    {
        var pattern = WildcardPattern.ForName(text);
        return new ProcessPattern(pattern, pattern.Pattern.Contains('\\'));
    }

    public bool IsMatch(string name, string? imagePath) =>
        MatchesPath
            ? Pattern.IsMatch(imagePath)
            : Pattern.IsMatch(name) || WithExe!.IsMatch(name);

    public override string ToString() => Pattern.Pattern;
}
