namespace FileInspection.Models;

/// <summary>记录的对象类型。</summary>
public enum RecordKind
{
    /// <summary>新建的文件。</summary>
    File,

    /// <summary>新建的文件夹。</summary>
    Directory,

    /// <summary>新建的注册表项。</summary>
    RegistryKey,

    /// <summary>写入的注册表值（新建或修改，ETW 无法区分）。</summary>
    RegistryValue,
}

public static class RecordKindExtensions
{
    public static readonly RecordKind[] All = Enum.GetValues<RecordKind>();

    public static bool IsRegistry(this RecordKind kind) => kind is RecordKind.RegistryKey or RecordKind.RegistryValue;

    public static string ToDbValue(this RecordKind kind) => kind switch
    {
        RecordKind.File => "file",
        RecordKind.Directory => "dir",
        RecordKind.RegistryKey => "key",
        RecordKind.RegistryValue => "value",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static RecordKind FromDbValue(string value) => value switch
    {
        "dir" => RecordKind.Directory,
        "key" => RecordKind.RegistryKey,
        "value" => RecordKind.RegistryValue,
        _ => RecordKind.File,
    };

    public static string ToLabel(this RecordKind kind) => kind switch
    {
        RecordKind.File => "文件",
        RecordKind.Directory => "文件夹",
        RecordKind.RegistryKey => "注册表项",
        RecordKind.RegistryValue => "注册表值",
        _ => kind.ToString(),
    };

    /// <summary>
    /// 解析命令行 --type 中的一项，接受英文值与中文标签；
    /// reg / registry 表示注册表项和值，fs 表示文件和文件夹。
    /// </summary>
    public static bool TryParse(string text, out RecordKind[] kinds)
    {
        kinds = text.Trim().ToLowerInvariant() switch
        {
            "file" or "f" or "文件" => [RecordKind.File],
            "dir" or "directory" or "folder" or "d" or "文件夹" or "目录" => [RecordKind.Directory],
            "fs" or "filesystem" or "文件和文件夹" => [RecordKind.File, RecordKind.Directory],
            "key" or "regkey" or "k" or "注册表项" or "项" => [RecordKind.RegistryKey],
            "value" or "regvalue" or "v" or "注册表值" or "值" => [RecordKind.RegistryValue],
            "reg" or "registry" or "注册表" => [RecordKind.RegistryKey, RecordKind.RegistryValue],
            _ => [],
        };
        return kinds.Length > 0;
    }
}
