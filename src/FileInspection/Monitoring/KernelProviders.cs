namespace FileInspection.Monitoring;

/// <summary>用到的内核 ETW 提供程序与事件（取自系统清单，可用 Get-WinEvent -ListProvider 查看）。</summary>
internal static class KernelProviders
{
    /// <summary>Microsoft-Windows-Kernel-File</summary>
    public static readonly Guid KernelFile = new("edd08927-9cc4-4e65-b970-c2560fb5c289");

    /// <summary>Microsoft-Windows-Kernel-Process</summary>
    public static readonly Guid KernelProcess = new("22fb2cd6-0e7b-422b-a0c7-2fad1fd0e716");

    /// <summary>KERNEL_FILE_KEYWORD_CREATE_NEW_FILE：只在真正新建了文件/文件夹时产生事件，打开已有文件不会触发。</summary>
    public const ulong KernelFileKeywordCreateNewFile = 0x1000;

    /// <summary>WINEVENT_KEYWORD_PROCESS：进程启动/退出。</summary>
    public const ulong KernelProcessKeywordProcess = 0x10;

    /// <summary>CreateNewFile（字段：Irp, FileObject, IssuingThreadId, CreateOptions, CreateAttributes, ShareAccess, FileName）。</summary>
    public const int EventCreateNewFile = 30;

    /// <summary>ProcessStart（字段含 ProcessID, CreateTime, ImageName）。</summary>
    public const int EventProcessStart = 1;

    /// <summary>ProcessStop（字段含 ProcessID）。</summary>
    public const int EventProcessStop = 2;

    /// <summary>Microsoft-Windows-Kernel-Registry</summary>
    public static readonly Guid KernelRegistry = new("70eb4f03-c1de-4f73-a051-33d13d5413bd");

    public const ulong KernelRegistryKeywordCloseKey = 0x1;
    public const ulong KernelRegistryKeywordSetValueKey = 0x100;
    public const ulong KernelRegistryKeywordCreateKey = 0x1000;
    public const ulong KernelRegistryKeywordOpenKey = 0x2000;

    /// <summary>CreateKey（字段：BaseObject, KeyObject, Status, Disposition, BaseName, RelativeName）。</summary>
    public const int EventRegistryCreateKey = 1;

    /// <summary>OpenKey（字段同 CreateKey）。</summary>
    public const int EventRegistryOpenKey = 2;

    /// <summary>SetValueKey（字段：KeyObject, Status, Type, DataSize, KeyName, ValueName, ...）。</summary>
    public const int EventRegistrySetValueKey = 5;

    /// <summary>CloseKey（字段：KeyObject, Status, KeyName）。</summary>
    public const int EventRegistryCloseKey = 13;

    /// <summary>CreateKey 的 Disposition：REG_CREATED_NEW_KEY（新建）；REG_OPENED_EXISTING_KEY = 2 为打开已有项。</summary>
    public const uint RegCreatedNewKey = 1;
}

/// <summary>NtCreateFile CreateOptions 的解析。</summary>
public static class CreateOptionsInfo
{
    public const uint FILE_DIRECTORY_FILE = 0x00000001;

    public static bool IsDirectory(uint createOptions) => (createOptions & FILE_DIRECTORY_FILE) != 0;

    public static uint Disposition(uint createOptions) => (createOptions >> 24) & 0xFF;

    public static string DispositionName(uint createOptions) => Disposition(createOptions) switch
    {
        0 => "SUPERSEDE",
        1 => "OPEN",
        2 => "CREATE",
        3 => "OPEN_IF",
        4 => "OVERWRITE",
        5 => "OVERWRITE_IF",
        var other => other.ToString(),
    };
}
