using System.Windows.Forms;

namespace FileInspection.Ui;

/// <summary>开启双缓冲的 ListView：监视时每秒刷新也不会闪烁。</summary>
internal sealed class BufferedListView : ListView
{
    public BufferedListView()
    {
        DoubleBuffered = true;
        View = View.Details;
        FullRowSelect = true;
        HideSelection = false;
        GridLines = false;
        ShowItemToolTips = true;
    }
}
