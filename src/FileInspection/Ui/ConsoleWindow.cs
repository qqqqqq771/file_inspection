using System.Runtime.InteropServices;

namespace FileInspection.Ui;

/// <summary>
/// 程序是控制台程序：在资源管理器中双击或以管理员身份重新启动时，系统会为它单独创建一个控制台窗口。
/// 打开面板时把这种"专属"控制台释放掉，避免多出一个黑窗口；从终端启动时保留终端。
/// </summary>
internal static class ConsoleWindow
{
    /// <summary>当前控制台是否只连接了本进程（即不是从终端启动的）。</summary>
    public static bool IsOwnedByThisProcess()
    {
        var processes = new uint[2];
        return GetConsoleProcessList(processes, (uint)processes.Length) == 1;
    }

    public static void Detach() => FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();
}
