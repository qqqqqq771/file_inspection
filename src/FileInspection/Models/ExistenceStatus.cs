namespace FileInspection.Models;

/// <summary>已记录对象当前的存在状态（由 verify 命令更新）。</summary>
public enum ExistenceStatus
{
    /// <summary>尚未验证。</summary>
    Unverified,

    /// <summary>路径仍存在，类型一致，且不是之后重新创建的对象。</summary>
    Exists,

    /// <summary>路径已不存在。</summary>
    Missing,

    /// <summary>路径存在，但已是另一个对象（类型不同，或创建时间晚于记录时间）。</summary>
    Replaced,

    /// <summary>无法确认（权限不足、卷或网络不可用、路径无法解析等）。</summary>
    Inaccessible,
}

public static class ExistenceStatusExtensions
{
    public static string ToDbValue(this ExistenceStatus status) => status switch
    {
        ExistenceStatus.Unverified => "unverified",
        ExistenceStatus.Exists => "exists",
        ExistenceStatus.Missing => "missing",
        ExistenceStatus.Replaced => "replaced",
        ExistenceStatus.Inaccessible => "inaccessible",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static ExistenceStatus FromDbValue(string value) => value switch
    {
        "exists" => ExistenceStatus.Exists,
        "missing" => ExistenceStatus.Missing,
        "replaced" => ExistenceStatus.Replaced,
        "inaccessible" => ExistenceStatus.Inaccessible,
        _ => ExistenceStatus.Unverified,
    };

    public static string ToLabel(this ExistenceStatus status) => status switch
    {
        ExistenceStatus.Unverified => "未验证",
        ExistenceStatus.Exists => "存在",
        ExistenceStatus.Missing => "已不存在",
        ExistenceStatus.Replaced => "已被替换",
        ExistenceStatus.Inaccessible => "无法确认",
        _ => status.ToString(),
    };

    /// <summary>解析命令行中的状态名，接受英文值与中文标签。</summary>
    public static bool TryParse(string text, out ExistenceStatus status)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "unverified" or "未验证":
                status = ExistenceStatus.Unverified;
                return true;
            case "exists" or "exist" or "存在":
                status = ExistenceStatus.Exists;
                return true;
            case "missing" or "deleted" or "已不存在" or "不存在":
                status = ExistenceStatus.Missing;
                return true;
            case "replaced" or "已被替换" or "替换":
                status = ExistenceStatus.Replaced;
                return true;
            case "inaccessible" or "unknown" or "无法确认":
                status = ExistenceStatus.Inaccessible;
                return true;
            default:
                status = ExistenceStatus.Unverified;
                return false;
        }
    }
}
