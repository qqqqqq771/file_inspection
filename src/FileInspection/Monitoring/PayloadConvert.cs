namespace FileInspection.Monitoring;

/// <summary>TraceEvent 动态解析出的字段类型不固定（UInt32 可能装箱为 int），这里统一转换。</summary>
internal static class PayloadConvert
{
    public static ulong ToUInt64(object? value) => value switch
    {
        null => 0,
        ulong v => v,
        long v => unchecked((ulong)v),
        uint v => v,
        int v => unchecked((uint)v),
        ushort v => v,
        short v => unchecked((ushort)v),
        byte v => v,
        sbyte v => unchecked((byte)v),
        IntPtr v => unchecked((ulong)v.ToInt64()),
        UIntPtr v => v.ToUInt64(),
        string s when s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out ulong hex) => hex,
        string s when ulong.TryParse(s, out ulong dec) => dec,
        _ => 0,
    };

    public static uint ToUInt32(object? value) => unchecked((uint)ToUInt64(value));

    public static int ToInt32(object? value) => unchecked((int)ToUInt64(value));

    public static DateTime? ToUtcDateTime(object? value) => value switch
    {
        DateTime { Kind: DateTimeKind.Utc } dt => dt,
        DateTime dt when dt == DateTime.MinValue => null,
        DateTime dt => dt.ToUniversalTime(),
        long ft when ft > 0 => DateTime.FromFileTimeUtc(ft),
        ulong ft when ft > 0 && ft < long.MaxValue => DateTime.FromFileTimeUtc((long)ft),
        _ => null,
    };
}
