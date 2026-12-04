using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileInspection.Filtering;
using FileInspection.Storage;

namespace FileInspection.Ui;

/// <summary>面板的持久化设置：监视范围、分组方式等。保存在 %LOCALAPPDATA%\FileInspection\ui-settings.json。</summary>
internal sealed class UiSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileInspection", "ui-settings.json");

    public List<string> IncludePaths { get; set; } = [];

    public List<string> ExcludePaths { get; set; } = [];

    public List<string> IncludeProcesses { get; set; } = [];

    public List<string> ExcludeProcesses { get; set; } = [];

    public bool IncludeStreams { get; set; }

    /// <summary>要监视的内容：文件/文件夹、注册表项、注册表值。</summary>
    public MonitorTargets Targets { get; set; } = MonitorTargets.All;

    public GroupMode GroupMode { get; set; } = GroupMode.Image;

    public bool AutoRefresh { get; set; } = true;

    /// <summary>读取设置；文件不存在或损坏时返回默认值。</summary>
    public static UiSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return Normalize(JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(path), JsonOptions));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 损坏或无法读取：使用默认设置
        }

        return new UiSettings();
    }

    /// <summary>先写临时文件再替换，避免写到一半时崩溃导致设置损坏。</summary>
    public void Save(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    public MonitorFilter ToMonitorFilter() =>
        MonitorFilter.Create(IncludePaths, ExcludePaths, IncludeProcesses, ExcludeProcesses, IncludeStreams, Targets);

    /// <summary>监视范围的简短描述，例如"全部路径和进程"或"仅注册表，仅路径 2 项，排除进程 1 项"。</summary>
    public string DescribeScope()
    {
        var parts = new List<string>();
        if (Targets != MonitorTargets.All)
        {
            parts.Add("仅" + DescribeTargets(Targets));
        }

        if (IncludePaths.Count > 0)
        {
            parts.Add($"仅路径 {IncludePaths.Count} 项");
        }

        if (ExcludePaths.Count > 0)
        {
            parts.Add($"排除路径 {ExcludePaths.Count} 项");
        }

        if (IncludeProcesses.Count > 0)
        {
            parts.Add($"仅进程 {IncludeProcesses.Count} 项");
        }

        if (ExcludeProcesses.Count > 0)
        {
            parts.Add($"排除进程 {ExcludeProcesses.Count} 项");
        }

        if (IncludeStreams && (Targets & MonitorTargets.Files) != 0)
        {
            parts.Add("含备用数据流");
        }

        return parts.Count == 0 ? "全部路径和进程" : string.Join("，", parts);
    }

    private static UiSettings Normalize(UiSettings? settings)
    {
        if (settings is null)
        {
            return new UiSettings();
        }

        // JSON 中写成 null 的列表恢复为空列表，并去掉空白项
        settings.IncludePaths = Clean(settings.IncludePaths);
        settings.ExcludePaths = Clean(settings.ExcludePaths);
        settings.IncludeProcesses = Clean(settings.IncludeProcesses);
        settings.ExcludeProcesses = Clean(settings.ExcludeProcesses);
        if (!Enum.IsDefined(settings.GroupMode))
        {
            settings.GroupMode = GroupMode.Image;
        }

        settings.Targets &= MonitorTargets.All;
        if (settings.Targets == MonitorTargets.None)
        {
            settings.Targets = MonitorTargets.All;
        }

        return settings;
    }

    /// <summary>例如"文件、注册表项"。</summary>
    internal static string DescribeTargets(MonitorTargets targets)
    {
        if ((targets & MonitorTargets.Registry) == MonitorTargets.Registry && (targets & MonitorTargets.Files) == 0)
        {
            return "注册表";
        }

        var parts = new List<string>();
        if ((targets & MonitorTargets.Files) != 0)
        {
            parts.Add("文件");
        }

        if ((targets & MonitorTargets.RegistryKeys) != 0)
        {
            parts.Add("注册表项");
        }

        if ((targets & MonitorTargets.RegistryValues) != 0)
        {
            parts.Add("注册表值");
        }

        return string.Join("、", parts);
    }

    internal static List<string> Clean(IEnumerable<string?>? values) =>
        values?.Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).ToList() ?? [];
}
