using System.Text;

namespace FileInspection.Output;

/// <summary>控制台显示宽度（中日韩字符占 2 列），用于对齐表格。</summary>
public static class TextWidth
{
    public static int Of(string text)
    {
        int width = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            width += IsWide(rune.Value) ? 2 : 1;
        }

        return width;
    }

    public static string PadRight(string text, int width) => text + new string(' ', Math.Max(0, width - Of(text)));

    public static string PadLeft(string text, int width) => new string(' ', Math.Max(0, width - Of(text))) + text;

    /// <summary>超出宽度时从中间截断，保留开头和结尾（路径的结尾通常更重要）。</summary>
    public static string Truncate(string text, int maxWidth)
    {
        if (maxWidth < 5 || Of(text) <= maxWidth)
        {
            return text;
        }

        var runes = text.EnumerateRunes().ToArray();
        int budget = maxWidth - 1;
        int headBudget = budget / 3;
        var head = new StringBuilder();
        var tail = new StringBuilder();
        int used = 0;
        int i = 0;
        for (; i < runes.Length; i++)
        {
            int w = IsWide(runes[i].Value) ? 2 : 1;
            if (used + w > headBudget)
            {
                break;
            }

            head.Append(runes[i].ToString());
            used += w;
        }

        var tailRunes = new List<Rune>();
        for (int j = runes.Length - 1; j >= i; j--)
        {
            int w = IsWide(runes[j].Value) ? 2 : 1;
            if (used + w > budget)
            {
                break;
            }

            tailRunes.Add(runes[j]);
            used += w;
        }

        tailRunes.Reverse();
        foreach (var rune in tailRunes)
        {
            tail.Append(rune.ToString());
        }

        return head + "…" + tail;
    }

    private static bool IsWide(int cp) =>
        cp >= 0x1100 && (
            cp <= 0x115F
            || cp is 0x2329 or 0x232A
            || (cp >= 0x2E80 && cp <= 0xA4CF && cp != 0x303F)
            || (cp >= 0xAC00 && cp <= 0xD7A3)
            || (cp >= 0xF900 && cp <= 0xFAFF)
            || (cp >= 0xFE30 && cp <= 0xFE6F)
            || (cp >= 0xFF00 && cp <= 0xFF60)
            || (cp >= 0xFFE0 && cp <= 0xFFE6)
            || (cp >= 0x1F300 && cp <= 0x1F64F)
            || (cp >= 0x1F900 && cp <= 0x1F9FF)
            || (cp >= 0x20000 && cp <= 0x3FFFD));
}
