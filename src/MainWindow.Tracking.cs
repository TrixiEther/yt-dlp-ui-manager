using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace YtDlpManager;

public partial class MainWindow
{
    readonly bool enableTray;
    readonly StartupShortcut shortcut;
    bool pendingTrayStart;
    readonly ScanSource? scanSource;
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    List<Watch> watches = [];
    UpdateMonitor? monitor;
    TrayIcon? tray;
    bool started, showingNews, exitRequested;
    WindowState restoreState;
    CheckBox KeepInTray => Subscriptions.Keep;
    Watch? CurrentWatch => watches.Find(w => w.Source.Id == SelectedSource?.Id && w.Playlist?.Id == currentPlaylist?.Id);
    internal Task ChecksIdle => monitor?.Idle ?? Task.CompletedTask;
    internal event Action? NotificationShown;

    void StartTracking()
    {
        Subscriptions.Back.Click += News_Click;
        Subscriptions.CheckAll.Click += CheckAll_Click;
        Subscriptions.Requested += SubscriptionAction;
        Subscriptions.Changed += ChangeSubscription;
        KeepInTray.Click += (_, _) => Save();
        if (enableTray)
        {
            try
            {
                tray = new TrayIcon(RestoreWindow, () => { RestoreWindow(); if (IsEnabled) ShowNews(); },
                    () => CheckNow(), () => { RestoreWindow(); if (IsEnabled) ShowSubscriptions(); },
                    () => { RestoreWindow(); if (IsEnabled) ShowDiagnostics(); }, ExitFromTray);
                tray.BalloonShown += () => NotificationShown?.Invoke();
                ToTray.Visibility = Visibility.Visible;
                StateChanged += (_, _) =>
                {
                    if (WindowState == WindowState.Minimized) HideInTray();
                    else restoreState = WindowState;
                };
            }
            catch (Exception ex) { log.Error(Area.App, ex); SetStatus("Трей недоступен. " + ex.Message, true); }
        }
        KeepInTray.IsEnabled = Subscriptions.TestNotification.IsEnabled = tray != null;
        Subscriptions.TestNotification.Click += (_, _) =>
        {
            try
            {
                tray?.TestNotification();
                TrackingMessage("Тест отправлен. Если баннер не появился, проверьте параметры уведомлений Windows.");
            }
            catch (Exception ex) { TrackingMessage(ex.Message, true); }
        };
        if (scanSource != null || engine != null)
        {
            monitor = new UpdateMonitor(store, scanSource ?? UpdateMonitor.YouTubeScan(store, engine!), () => DateTimeOffset.UtcNow) { Log = log };
            monitor.Changed += RefreshTracking;
            monitor.Completed += Checked;
            monitor.Failed += message => TrackingMessage(message, true);
            monitor.Alert += (count, text) =>
            {
                if (closed || exitRequested || tray == null) return;
                try { tray.Notify(count, text); }
                catch (Exception ex) { TrackingMessage("Не удалось показать уведомление. " + ex.Message, true); }
            };
            monitor.SweepFinished += () => RunAutomation(true);
            updateTimer.Tick += (_, _) =>
            {
                ScheduleChecks(false);
                RunAutomation(monitor.Idle.IsCompleted);
            };
            updateTimer.Start();
            ScheduleChecks(false);
        }
        RefreshTracking();
        RunAutomation(ChecksIdle.IsCompleted);
    }

    void RunAutomation(bool sweepComplete)
    {
        if (closed || exitRequested || queue == null) return;
        // Defer admission until all sources in this sweep have had a chance to match the ID.
        if (sweepComplete && watches.Any(w => w.Waiting > 0))
        {
            int added = 0;
            foreach (var watch in watches.Where(w => w.Waiting > 0))
            {
                try { added += store.QueueCandidates(watch); }
                catch (Exception ex) { log.Error(Area.Automation, ex, watch.Id); TrackingMessage($"Автозагрузка · {watch.Name} · {ex.Message}", true); }
            }
            RefreshTracking();
            if (added > 0)
            {
                log.Write(Area.Automation, Activity.Complete);
                SyncDownloads();
                TrackingMessage($"Добавлено по правилам — {added}. Расписание видно в загрузках.");
            }
        }
        if (jobs.Any(j => j.Active && (j.Schedule != null || j.NetworkDue != null))) queue.Wake();
    }

    void Checked(Watch watch, CheckResult result)
    {
        if (closed || exitRequested) return;
        if (watch.Source is PlaylistSource)
        {
            ReloadDirectPlaylists();
            if (SelectedSource == null) RenderCatalog(preserve: true);
        }
        else IndexChanged(watch.Source.Id);
        if (watch.Playlist == null || watch.ChannelTab) ScheduleFolderScan(watch.Source.Id);
        if (currentPlaylist?.Id == watch.Playlist?.Id && currentPlaylist != null && SelectedSource?.Id == watch.Source.Id)
            RenderCatalog(preserve: true);
        string info = result.Baseline ? "Первый список сохранён. Уведомления придут только о новых видео."
            : result.Added == 0 ? "Новых видео нет." : $"Новых видео — {result.Added}.";
        TrackingMessage($"{watch.Name} · {info}");
    }

    void TrackingMessage(string text, bool error = false)
    {
        if (closed) return;
        Subscriptions.Note.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        Subscriptions.Note.Text = text;
        if (operation == null && (showingNews || CurrentWatch != null || error)) SetStatus(text, error);
    }

    void RefreshTracking()
    {
        if (!storageReady || closed) return;
        watches = store.Watches();
        var current = CurrentWatch;
        int unread = store.UnreadCount();
        UnreadText.Text = unread.ToString();
        UnreadBadge.Visibility = unread == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReadAll.IsEnabled = unread != 0;
        SubscriptionsButton.Content = $"Подписки  {watches.Count}";
        FollowButton.Visibility = SelectedSource != null && !listingPlaylists ? Visibility.Visible : Visibility.Collapsed;
        TabHint.Text = ShowingStreams
            ? current == null ? "Подписка на записи выключена." : "Отслеживаем готовые записи."
            : current == null ? "Подписка на Shorts выключена." : "Отслеживание Shorts включено.";
        FollowLabel.Text = current == null ? "Отслеживать" : "Отслеживается";
        Bell.Text = current == null ? "\uEA8F" : "\uE73E";
        FollowButton.SetResourceReference(BackgroundProperty, current == null ? "Canvas" : "Soft");
        FollowButton.ToolTip = current != null ? "Управление подпиской\n" + current.Timing :
            ShowingStreams ? "Сообщать о готовых записях. Первая проверка пройдёт без уведомлений и скачивания." :
            ShowingShorts ? "Следить только за Shorts. Первая проверка пройдёт без уведомлений и скачивания." :
            "Следить за этим списком. Первая проверка пройдёт без уведомлений.";
        bool canCheck = watches.Count > 0 && monitor != null && monitor.Current == null;
        CheckFeed.IsEnabled = Subscriptions.CheckAll.IsEnabled = canCheck;
        CheckFeed.Content = Subscriptions.CheckAll.Content = monitor?.Current == null ? "Проверить все" : "Проверяем…";
        if (Subscriptions.Visibility == Visibility.Visible) Subscriptions.Update(watches, monitor?.Current);
        tray?.Update(unread, canCheck);
    }

    void ScheduleChecks(bool force, long? only = null)
    {
        if (monitor == null || exitRequested) return;
        try { monitor.Schedule(force, only); }
        catch (Exception ex) { TrackingMessage("Не удалось запланировать проверку. " + ex.Message, true); }
    }

    void CheckNow(long? id = null)
    {
        if (monitor == null) { TrackingMessage("Для проверки нужен yt-dlp.", true); return; }
        TrackingMessage("Проверяем обновления…");
        ScheduleChecks(true, id);
    }

    void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSource == null || listingPlaylists) return;
        if (CurrentWatch != null) { ShowSubscriptions(); return; }
        try
        {
            long id = store.Follow(SelectedSource.Id, currentPlaylist?.Id, DateTimeOffset.UtcNow);
            RefreshTracking();
            SetStatus(monitor == null ? "Подписка сохранена. Для проверки нужен yt-dlp."
                : "Отслеживание включено. Первая проверка пройдёт без уведомлений.");
            ScheduleChecks(false, id);
        }
        catch (Exception ex) { SetStatus("Не удалось добавить подписку. " + ex.Message, true); }
    }

    void ChangeSubscription(Watch watch, int minutes, bool notify)
    {
        try
        {
            store.ConfigureWatch(watch.Id, minutes, notify, DateTimeOffset.UtcNow);
            RefreshTracking();
            TrackingMessage("Настройки сохранены.");
            ScheduleChecks(false);
        }
        catch (Exception ex) { TrackingMessage(ex.Message, true); }
    }

    void SubscriptionAction(string action, Watch watch)
    {
        try
        {
            switch (action)
            {
                case "open":
                    if (watch.Source is PlaylistSource direct)
                        OpenDirect(directPlaylists.Single(p => p.Id == direct.PlaylistId));
                    else SelectChannel(channels.Single(c => c.Id == watch.Source.Id), playlist: watch.Playlist);
                    break;
                case "check":
                    CheckNow(watch.Id);
                    break;
                case "rule":
                    var editor = new RuleWindow(store, watch, Folder.Text, theme.Choice) { Owner = this };
                    if (editor.ShowDialog() != true) return;
                    RefreshTracking();
                    SyncDownloads();
                    RunAutomation(ChecksIdle.IsCompleted);
                    TrackingMessage(editor.SavedEnabled
                        ? "Правило сохранено. Автозагрузка действует для новых поступлений."
                        : "Автозагрузка выключена. Ожидающие задания этой подписки отменены.");
                    break;
                case "remove":
                    if (watch.Automatic && MessageBox.Show(this, "Отключить подписку и отменить ожидающие автозагрузки?",
                            watch.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    monitor?.Cancel(watch.Id);
                    store.Unfollow(watch.Id);
                    RefreshTracking();
                    SyncDownloads();
                    TrackingMessage("Отслеживание отключено. Видео остались в ленте.");
                    break;
            }
        }
        catch (Exception ex) { TrackingMessage(ex.Message, true); }
    }

    void News_Click(object sender, RoutedEventArgs e) => ShowNews();
    void CheckAll_Click(object sender, RoutedEventArgs e) => CheckNow();
    void Subscriptions_Click(object sender, RoutedEventArgs e) => ShowSubscriptions();

    void ShowNews()
    {
        SelectChannel(null, feed: true);
        SetStatus("Новые видео из отслеживаемых каналов и плейлистов.");
    }

    void ShowSubscriptions()
    {
        LibraryPane.Visibility = LibraryFooter.Visibility = Transfers.Visibility = Visibility.Collapsed;
        Subscriptions.Visibility = Visibility.Visible;
        NewsButton.SetResourceReference(BackgroundProperty, "Soft");
        AllVideosButton.SetResourceReference(BackgroundProperty, "Sidebar");
        DirectButton.SetResourceReference(BackgroundProperty, "Sidebar");
        DownloadsButton.SetResourceReference(BackgroundProperty, "Sidebar");
        RefreshTracking();
        Subscriptions.Note.Text = monitor == null ? "Для проверки нужен yt-dlp." : "";
    }

    string FeedHint() => UnreadOnly.IsChecked == true || HideSaved.IsChecked == true
        ? "Нет видео с такими фильтрами."
        : watches.Count == 0 ? "Откройте канал или плейлист и нажмите «Отслеживать». Здесь появятся новые видео."
        : "Новых видео пока нет. Первая проверка каждой подписки проходит без уведомлений.";

    void Filter_Click(object sender, RoutedEventArgs e)
    {
        limit = YouTube.PageSize;
        RenderCatalog();
    }

    void MarkAll_Click(object sender, RoutedEventArgs e) => ReadNews(null);
    void MarkOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Video item }) ReadNews(item.Id);
    }

    void ReadNews(string? id)
    {
        try
        {
            store.MarkRead(id);
            RefreshTracking();
            RenderCatalog(preserve: true);
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    void Tray_Click(object sender, RoutedEventArgs e) => HideInTray();

    void Diagnostics_Click(object sender, RoutedEventArgs e) => ShowDiagnostics();

    void ShowDiagnostics()
    {
        var window = new DiagnosticsWindow(log, shortcut, EngineLabel.Text, theme.Choice, proxies) { Owner = this };
        if (window.ShowDialog() == true) ExitFromTray();
        else if (window.OpenReleases) ShowReleases(true);
    }

    void RevealStartup()
    {
        if (!pendingTrayStart) return;
        pendingTrayStart = false;
        Opacity = 1;
        ShowActivated = ShowInTaskbar = true;
    }

    void HideInTray()
    {
        if (tray == null || exitRequested) return;
        Save();
        Hide();
    }

    internal void RestoreWindow()
    {
        if (closed || exitRequested) return;
        RevealStartup();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = restoreState;
        Activate();
        foreach (Window child in OwnedWindows)
            if (child.IsVisible) child.Activate();
    }

    internal void ExitFromTray()
    {
        if (closed || exitRequested) return;
        if (!IsEnabled || queue?.Current != null) RestoreWindow();
        if (!IsEnabled) return;
        exitRequested = true;
        Close();
    }

    internal void EndSession()
    {
        exitRequested = closeAfterCancel = true;
        StopReleases();
        updateTimer.Stop();
        _ = monitor?.StopAsync();
        indexer?.CancelAll();
        tray?.Dispose();
        tray = null;
        Save();
    }
}
