using System.Drawing;
using System.Windows.Forms;
using FileInspection.Monitoring;

namespace FileInspection.Ui;

/// <summary>在独立的 STA 线程上运行 WinForms 面板（Main 是异步的，不能直接标记 STAThread）。</summary>
internal static class UiLauncher
{
    public static int Run(string databasePath, bool hideConsole)
    {
        if (hideConsole)
        {
            ConsoleWindow.Detach();
        }

        int exitCode = 0;
        var thread = new Thread(() => exitCode = RunOnUiThread(databasePath)) { Name = "UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static int RunOnUiThread(string databasePath)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetDefaultFont(new Font("Microsoft YaHei UI", 9F));
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "FileInspection 出错", MessageBoxButtons.OK, MessageBoxIcon.Error);

        MainForm form;
        try
        {
            form = new MainForm(databasePath, UiSettings.DefaultPath, EtwCreationMonitor.IsElevated());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开面板：{ex.Message}", "FileInspection", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        // 从终端启动时按 Ctrl+C：像点关闭按钮一样正常退出（停止 ETW 会话、写完队列），而不是直接结束进程
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            if (form.IsHandleCreated && !form.IsDisposed)
            {
                form.BeginInvoke(form.Close);
            }
        };

        Console.CancelKeyPress += onCancel;
        try
        {
            using (form)
            {
                Application.Run(form);
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        return 0;
    }
}
