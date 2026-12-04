using System.Text;
using System.Text.RegularExpressions;
using FileInspection.Paths;

namespace FileInspection.Filtering;

/// <summary>
/// 通配符模式：* 匹配任意字符（包括 \），? 匹配单个字符，不区分大小写。
/// 路径模式（ForPath）如果不含通配符，则匹配该路径本身以及其下的所有内容。
/// </summary>
public sealed class WildcardPattern
{
    private readonly Regex _regex;

    private WildcardPattern(string pattern, bool prefixSemantics)
    {
        Pattern = pattern;
        HasWildcards = pattern.AsSpan().IndexOfAny('*', '?') >= 0;
        IsPrefix = prefixSemantics && !HasWildcards;

        var sb = new StringBuilder("^");
        foreach (char c in pattern)
        {
            sb.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        }

        if (IsPrefix)
        {
            sb.Append(@"(\\.*)?");
        }

        sb.Append('$');
        _regex = new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    public string Pattern { get; }

    public bool HasWildcards { get; }

    /// <summary>不含通配符的路径模式：匹配自身及其子路径。</summary>
    public bool IsPrefix { get; }

    /// <summary>
    /// 路径模式。注册表路径会规范化为记录中使用的形式
    /// （HKEY_LOCAL_MACHINE → HKLM，当前用户的 HKU\&lt;SID&gt; → HKCU 等）。
    /// </summary>
    public static WildcardPattern ForPath(string pattern)
    {
        string normalized = RegistryPath.NormalizeUserInput(pattern.Trim().Trim('"').Replace('/', '\\'));
        if (normalized.Length > 1)
        {
            normalized = normalized.TrimEnd('\\');
        }

        if (normalized.Length == 0)
        {
            throw new ArgumentException("路径模式不能为空", nameof(pattern));
        }

        return new WildcardPattern(normalized, prefixSemantics: true);
    }

    public static WildcardPattern ForName(string pattern)
    {
        string normalized = pattern.Trim().Trim('"');
        if (normalized.Length == 0)
        {
            throw new ArgumentException("名称模式不能为空", nameof(pattern));
        }

        return new WildcardPattern(normalized, prefixSemantics: false);
    }

    public bool IsMatch(string? value) => value is not null && _regex.IsMatch(value);

    /// <summary>转换为 SQLite LIKE 模式（配合 ESCAPE '^' 使用）。</summary>
    public string ToSqlLike()
    {
        var sb = new StringBuilder(Pattern.Length + 4);
        foreach (char c in Pattern)
        {
            switch (c)
            {
                case '*':
                    sb.Append('%');
                    break;
                case '?':
                    sb.Append('_');
                    break;
                case '%' or '_' or '^':
                    sb.Append('^').Append(c);
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    public override string ToString() => Pattern;
}
