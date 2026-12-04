using System.Text;
using FileInspection.Cli;

namespace FileInspection;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
#if ENABLE_UI
        // 在资源管理器中双击启动（没有参数、控制台是专为本进程创建的）时直接打开面板
        if (args.Length == 0 && Ui.ConsoleWindow.IsOwnedByThisProcess())
        {
            return Ui.UiLauncher.Run(Storage.RecordStore.DefaultPath, hideConsole: true);
        }
#endif

        try
        {
            var parsed = ArgParser.Parse(args, CommandSpecs.All);
            if (parsed.Command == "help")
            {
                HelpText.Print(parsed.Positional.FirstOrDefault());
                return 0;
            }

            if (parsed.Has("--help"))
            {
                HelpText.Print(parsed.Command);
                return 0;
            }

            return parsed.Command switch
            {
                "monitor" => await MonitorCommand.RunAsync(parsed),
                "list" => ListCommand.Run(parsed),
                "verify" => VerifyCommand.Run(parsed),
                "export" => ExportCommand.Run(parsed),
                "clear" => ClearCommand.Run(parsed),
                "ui" => UiCommand.Run(parsed),
                _ => throw new CliException($"未知命令：{parsed.Command}"),
            };
        }
        catch (CliException ex)
        {
            Console.Error.WriteLine($"错误：{ex.Message}");
            Console.Error.WriteLine("运行 FileInspection help 查看用法。");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"运行失败：{ex.GetType().Name}: {ex.Message}");
            return 3;
        }
    }
}
