namespace FileInspection.Cli;

/// <summary>ui 命令：打开图形面板。面板是构建时可选的（dotnet build -p:EnableUI=true）。</summary>
public static class UiCommand
{
#if ENABLE_UI
    public const bool IsAvailable = true;
#else
    public const bool IsAvailable = false;
#endif

    public static int Run(ParsedArgs args)
    {
#if ENABLE_UI
        return Ui.UiLauncher.Run(CommandHelpers.GetDatabasePath(args), hideConsole: Ui.ConsoleWindow.IsOwnedByThisProcess());
#else
        throw new CliException("此版本构建时未包含 UI 面板。请用 dotnet build -c Release -p:EnableUI=true 重新构建。");
#endif
    }
}
