using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FileInspection.Monitoring;

/// <summary>CreateKey / OpenKey 事件。KeyObject 是打开后的项对象地址，RelativeName 相对于 BaseObject 所指的项。</summary>
public readonly record struct KeyOpenPayload(ulong BaseObject, ulong KeyObject, uint Status, uint Disposition, string BaseName, string RelativeName)
{
    public bool Succeeded => NtStatus.IsSuccess(Status);
}

/// <summary>SetValueKey 事件。KeyName 实际总是为空，需要通过 KeyObject 找到所在的项。</summary>
public readonly record struct ValueSetPayload(ulong KeyObject, uint Status, uint Type, string KeyName, string ValueName)
{
    public bool Succeeded => NtStatus.IsSuccess(Status);
}

public static class NtStatus
{
    /// <summary>NT_SUCCESS：成功和提示类状态（最高位为 0）。</summary>
    public static bool IsSuccess(uint status) => (int)status >= 0;
}

/// <summary>
/// 直接按字段布局解析 Kernel-Registry 事件（字段定义见 Get-WinEvent -ListProvider Microsoft-Windows-Kernel-Registry）。
/// OpenKey / CloseKey 事件量很大，手工解析比按名称动态取字段快得多，也不分配额外内存。
/// </summary>
public static class RegistryEventPayload
{
    /// <summary>布局：BaseObject(ptr) KeyObject(ptr) Status(u32) Disposition(u32) BaseName(sz) RelativeName(sz)。</summary>
    public static bool TryParseKeyOpen(ReadOnlySpan<byte> data, int pointerSize, out KeyOpenPayload payload)
    {
        payload = default;
        int fixedSize = (2 * pointerSize) + 8;
        if (!IsValidPointerSize(pointerSize) || data.Length < fixedSize)
        {
            return false;
        }

        ulong baseObject = ReadPointer(data, 0, pointerSize);
        ulong keyObject = ReadPointer(data, pointerSize, pointerSize);
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(data[(2 * pointerSize)..]);
        uint disposition = BinaryPrimitives.ReadUInt32LittleEndian(data[((2 * pointerSize) + 4)..]);
        int offset = fixedSize;

        // 失败的打开不影响任何状态，跳过字符串解析
        if (!NtStatus.IsSuccess(status))
        {
            payload = new KeyOpenPayload(baseObject, keyObject, status, disposition, "", "");
            return true;
        }

        string baseName = ReadString(data, ref offset);
        string relativeName = ReadString(data, ref offset);
        payload = new KeyOpenPayload(baseObject, keyObject, status, disposition, baseName, relativeName);
        return true;
    }

    /// <summary>布局：KeyObject(ptr) Status(u32) Type(u32) DataSize(u32) KeyName(sz) ValueName(sz) ...。</summary>
    public static bool TryParseValueSet(ReadOnlySpan<byte> data, int pointerSize, out ValueSetPayload payload)
    {
        payload = default;
        int fixedSize = pointerSize + 12;
        if (!IsValidPointerSize(pointerSize) || data.Length < fixedSize)
        {
            return false;
        }

        ulong keyObject = ReadPointer(data, 0, pointerSize);
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(data[pointerSize..]);
        uint type = BinaryPrimitives.ReadUInt32LittleEndian(data[(pointerSize + 4)..]);
        int offset = fixedSize;
        string keyName = ReadString(data, ref offset);
        string valueName = ReadString(data, ref offset);
        payload = new ValueSetPayload(keyObject, status, type, keyName, valueName);
        return true;
    }

    /// <summary>CloseKey 等以 KeyObject 开头的事件。</summary>
    public static bool TryReadKeyObject(ReadOnlySpan<byte> data, int pointerSize, out ulong keyObject)
    {
        keyObject = 0;
        if (!IsValidPointerSize(pointerSize) || data.Length < pointerSize)
        {
            return false;
        }

        keyObject = ReadPointer(data, 0, pointerSize);
        return true;
    }

    private static bool IsValidPointerSize(int pointerSize) => pointerSize is 4 or 8;

    private static ulong ReadPointer(ReadOnlySpan<byte> data, int offset, int pointerSize) => pointerSize == 8
        ? BinaryPrimitives.ReadUInt64LittleEndian(data[offset..])
        : BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    /// <summary>读取以 NUL 结尾的 UTF-16 字符串；没有结尾 NUL 时读到数据末尾。</summary>
    private static string ReadString(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset >= data.Length)
        {
            return "";
        }

        var chars = MemoryMarshal.Cast<byte, char>(data[offset..(offset + ((data.Length - offset) & ~1))]);
        int end = chars.IndexOf('\0');
        int length = end < 0 ? chars.Length : end;
        string value = length == 0 ? "" : new string(chars[..length]);
        offset += (length + 1) * 2;
        return value;
    }
}
