namespace FileInspection.Cli;

public static class HelpText
{
    private const string Filters = """
          --process <名称>     按进程筛选，可重复或用逗号分隔；可省略 .exe；含 \ 时匹配完整路径
          --path <模式>        按路径筛选，可重复；不含通配符时匹配该路径及其下所有内容
          --type <类型>        file / dir / key（注册表项）/ value（注册表值）/ reg（项和值）/ fs（文件和文件夹），可逗号分隔
          --status <状态>      exists / missing / replaced / inaccessible / unverified，可逗号分隔
          --since <时间>       起始时间：30m、2h、7d 或 "2026-11-26 10:00"
          --until <时间>       截止时间，格式同上
          --pid <PID>          按进程 ID 筛选
        """;

    private const string Overview = """
        FileInspection —— 基于 ETW 的 Windows 文件/文件夹与注册表监视工具（只监视，不拦截）

        用法：FileInspection <命令> [选项]

        命令：
          monitor   开始监视：文件/文件夹/注册表项的新建、注册表值的写入（需要管理员权限）
          list      按进程分类查看记录
          verify    验证已记录的文件、文件夹、注册表项和值是否仍然存在，并更新状态
          export    导出记录为 CSV 或 JSON
          clear     删除记录
          ui        打开图形面板（构建时可选，见 FileInspection help ui）
          help      显示帮助，例如 FileInspection help monitor

        通用选项：
          --db <路径>          数据库文件，默认 %LOCALAPPDATA%\FileInspection\records.db
          --help, -h           显示命令帮助

        通配符：* 匹配任意字符（含 \），? 匹配单个字符，不区分大小写。
        """;

    private const string Monitor = """
        FileInspection monitor [选项]

        开始实时监视，按进程记录到数据库。需要管理员权限。默认记录：
          文件/文件夹   只记录"新建"，打开、覆盖已有文件不会记录
          注册表项      只记录"新建"，打开已有的项不会记录
          注册表值      记录写入（无法区分新建与修改）；同一进程实例反复写同一个值只记录第一次
        注册表路径显示为 HKLM\...、HKCU\...（当前用户）、HKU\<SID>\...（其他用户），值记录为"项路径\值名称"。

        选项：
          --include <模式>          只记录匹配的路径，可重复；对文件和注册表都生效。例：--include "C:\Users\*"
          --exclude <模式>          不记录匹配的路径，可重复。例：--exclude "*\AppData\Local\Temp\*"
          --process <名称>          只记录这些进程，可重复或逗号分隔。例：--process chrome,explorer
          --exclude-process <名称>  不记录这些进程
          --no-files                不监视文件和文件夹
          --no-registry             不监视注册表
          --no-values               注册表只记录新建的项，不记录值的写入
          --include-streams         同时记录 NTFS 备用数据流（如 file.exe:Zone.Identifier）
          --duration <秒>           运行指定秒数后自动停止
          --quiet                   不逐条显示，每 10 秒输出一次计数

        示例：
          FileInspection monitor
          FileInspection monitor --include "D:\work" --exclude "*\.git\*" --no-registry
          FileInspection monitor --no-files --include "HKLM\SOFTWARE" --include "HKCU\Software"
          FileInspection monitor --process winword,excel --duration 600
        """;

    private const string List = """
        FileInspection list [筛选选项] [--by image|instance] [--limit N] [--summary]

        按进程分类列出记录。每个分组显示记录数、各类型数量、状态统计以及最近的记录。

        选项：
          --by image            按程序（exe）分类，默认
          --by instance         按进程实例（PID + 启动时间）分类
          --limit N             每个分组最多显示 N 条，默认 20，0 表示全部
          --summary             只显示每个进程一行的汇总表
        """;

    private const string Verify = """
        FileInspection verify [筛选选项] [--by image|instance] [--show none|missing|all]

        逐条检查记录的路径当前是否存在，结果写回数据库并按进程汇总。
          存在       路径存在，类型一致
          已不存在   路径不存在
          已被替换   （仅文件/文件夹）路径存在，但类型不同，或是记录之后重新创建的同名对象
          无法确认   权限不足、所在卷/网络不可用、用户配置单元未加载等，无法判断
        检查只读取文件属性或打开注册表项查询，不打开文件、不读取值的内容，不影响其他程序。

        选项：
          --show missing        额外列出不是"存在"的记录
          --show all            额外列出全部记录
        """;

    private const string Export = """
        FileInspection export --out <文件> [--format csv|json] [筛选选项]

        导出记录。格式默认由扩展名决定（.json 为 JSON，其他为 CSV）。CSV 为带 BOM 的 UTF-8，可直接用 Excel 打开。
        """;

    private const string Clear = """
        FileInspection clear [筛选选项] [--yes]

        删除符合条件的记录；不带筛选条件时删除全部记录。默认会要求确认，--yes 跳过确认。
        """;

    private const string UiHelp = """
        FileInspection ui [--db <路径>]

        打开图形面板：开始/停止监视、按进程分组查看、筛选、验证存在性、导出、清除。
        未以管理员身份运行时可以查看和验证记录，面板中可一键以管理员身份重新启动以开始监视。
        在资源管理器中双击 FileInspection.exe 也会直接打开面板。

        面板是构建时可选的，需要这样构建：
          dotnet build -c Release -p:EnableUI=true
        """;

    public static void Print(string? command)
    {
        string? text = command?.ToLowerInvariant() switch
        {
            null or "" or "help" => Overview,
            "ui" => UiHelp + (UiCommand.IsAvailable ? "\n当前版本：已包含 UI 面板。" : "\n当前版本：未包含 UI 面板。"),
            "monitor" => Monitor,
            "list" => List + "\n筛选选项：\n" + Filters,
            "verify" => Verify + "\n筛选选项：\n" + Filters,
            "export" => Export + "\n筛选选项：\n" + Filters,
            "clear" => Clear + "\n筛选选项：\n" + Filters,
            _ => null,
        };

        if (text is null)
        {
            throw new CliException($"未知命令：{command}");
        }

        Console.WriteLine(text);
    }
}
