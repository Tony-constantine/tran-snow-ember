using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace TranSnowEmber;

internal sealed class WorkspaceTrayIcon : IDisposable
{
    private readonly Drawing.Icon icon;
    private readonly Forms.ContextMenuStrip menu;
    private readonly Forms.NotifyIcon notification;

    public WorkspaceTrayIcon(Dispatcher dispatcher, Action open, Action quit)
    {
        using var iconStream = typeof(WorkspaceTrayIcon).Assembly.GetManifestResourceStream("TranSnowEmber.Ember.ico")
            ?? throw new InvalidOperationException("无法加载雪烬的通知区域图标。");
        using var sourceIcon = new Drawing.Icon(iconStream);
        icon = (Drawing.Icon)sourceIcon.Clone();

        menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开学习记录库", null, (_, _) => dispatcher.BeginInvoke(open));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出雪烬", null, (_, _) => dispatcher.BeginInvoke(quit));

        notification = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "雪烬 · TranSnow Ember",
            ContextMenuStrip = menu
        };
        notification.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) dispatcher.BeginInvoke(open);
        };
        notification.Visible = true;
    }

    public void Dispose()
    {
        notification.Dispose();
        menu.Dispose();
        icon.Dispose();
    }
}
