using System.Windows;
using Forms = System.Windows.Forms;

namespace YtDlpManager;

internal sealed class TrayIcon : IDisposable
{
    readonly Forms.NotifyIcon icon;
    readonly Forms.ContextMenuStrip menu = new();
    readonly System.Drawing.Icon mascot;
    readonly Forms.ToolStripItem news;
    readonly Forms.ToolStripItem check;
    Action? releaseClick;
    public event Action? BalloonShown;

    public TrayIcon(Action restore, Action showNews, Action checkNow, Action settings, Action diagnostics, Action quit)
    {
        using var stream = Application.GetResourceStream(new Uri("/yt-dlp-ui-manager;component/App.ico", UriKind.Relative)).Stream;
        mascot = new System.Drawing.Icon(stream, 32, 32);
        menu.Items.Add("Открыть yt-dlp-ui-manager", null, (_, _) => restore());
        news = menu.Items.Add("Новые видео", null, (_, _) => showNews());
        check = menu.Items.Add("Проверить сейчас", null, (_, _) => checkNow());
        menu.Items.Add("Подписки", null, (_, _) => settings());
        menu.Items.Add("Настройки и журнал", null, (_, _) => diagnostics());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => quit());
        icon = new Forms.NotifyIcon { Icon = mascot, Text = "yt-dlp-ui-manager", ContextMenuStrip = menu };
        icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) restore(); };
        icon.BalloonTipClicked += (_, _) => (releaseClick ?? showNews)();
        icon.BalloonTipShown += (_, _) => BalloonShown?.Invoke();
        icon.Visible = true;
    }

    public void Update(int unread, bool canCheck)
    {
        news.Text = unread == 0 ? "Новые видео" : $"Новые видео ({unread})";
        icon.Text = unread == 0 ? "yt-dlp-ui-manager" : $"yt-dlp-ui-manager · Непрочитанных видео — {unread}";
        check.Enabled = canCheck;
    }

    public void Notify(int count, string first)
    {
        releaseClick = null;
        string title = count == 1 ? "Новое видео" : $"Новых видео — {count}";
        string text = first.ReplaceLineEndings(" ");
        if (text.Length > 165) text = text[..164] + "…";
        if (count > 1) text += $" и ещё {count - 1}";
        icon.ShowBalloonTip(7000, title, text, Forms.ToolTipIcon.None);
    }

    public void NotifyRelease(string message, Action open)
    {
        releaseClick = open;
        icon.ShowBalloonTip(7000, "Обновление yt-dlp-ui-manager", message, Forms.ToolTipIcon.None);
    }

    public void TestNotification()
    {
        releaseClick = null;
        icon.ShowBalloonTip(5000, "yt-dlp-ui-manager",
            "Тест уведомлений. Нажмите, чтобы открыть ленту новых видео.", Forms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        mascot.Dispose();
    }
}
