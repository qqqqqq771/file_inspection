using System.Text;

namespace FileInspection.Monitoring;

/// <summary>
/// 手动读取 Kernel-Process ProcessStart 事件中的 ImageName。
/// TraceEvent 无法解析 v3 及以上版本中的 MandatoryLabel（win:SID）字段，导致其后的 ImageName 等字段全部丢失，
/// 因此按系统清单的字段布局直接从原始负载中读取。
/// </summary>
internal static class ProcessStartPayload
{
    // v3/v4: ProcessID(4) ProcessSequenceNumber(8) CreateTime(8) ParentProcessID(4) ParentProcessSequenceNumber(8)
    //        SessionID(4) Flags(4) ProcessTokenElevationType(4) ProcessTokenIsElevated(4) MandatoryLabel(SID) ImageName ...
    private const int SidOffsetV3 = 48;

    public static string? TryReadImageName(ReadOnlySpan<byte> payload, int version)
    {
        int offset = version switch
        {
            0 => 20,       // ProcessID, CreateTime, ParentProcessID, SessionID
            1 or 2 => 24,  // 增加 Flags
            _ => SkipSid(payload, SidOffsetV3),
        };

        return offset > 0 && offset < payload.Length ? ReadNtPath(payload, offset) : null;
    }

    /// <summary>SID：Revision(1) SubAuthorityCount(1) IdentifierAuthority(6) SubAuthority(4 × N)。</summary>
    private static int SkipSid(ReadOnlySpan<byte> payload, int offset)
    {
        if (payload.Length < offset + 8)
        {
            return -1;
        }

        byte revision = payload[offset];
        byte subAuthorityCount = payload[offset + 1];
        if (revision != 1 || subAuthorityCount > 15)
        {
            return -1;
        }

        int end = offset + 8 + (4 * subAuthorityCount);
        return end <= payload.Length ? end : -1;
    }

    /// <summary>读取以 NUL 结尾的 UTF-16 字符串；ImageName 一定是以 \ 开头的 NT 路径，否则视为布局不符。</summary>
    private static string? ReadNtPath(ReadOnlySpan<byte> payload, int offset)
    {
        for (int i = offset; i + 1 < payload.Length; i += 2)
        {
            if (payload[i] != 0 || payload[i + 1] != 0)
            {
                continue;
            }

            if (i == offset)
            {
                return null;
            }

            string value = Encoding.Unicode.GetString(payload[offset..i]);
            return value.StartsWith('\\') ? value : null;
        }

        return null;
    }
}
