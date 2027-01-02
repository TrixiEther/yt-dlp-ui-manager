using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using YtDlpManager;
using Page = YtDlpManager.Page;

static partial class Program
{
    [DllImport("kernel32.dll")]
    static extern uint GetACP();

    static void Check(bool success, string description)
    {
        if (!success) throw new Exception(description);
        Console.WriteLine("OK  " + description);
    }

    static void Reject<T>(Action action, string description) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, description); return; }
        throw new Exception(description);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        LinkChecks.Run();
        CheckSingleMetadata();
        const string url = "https://www.youtube.com/@jawed/videos";
        Check(YouTube.ChannelUrl(" @jawed ") == url, "Handle");
        Check(YouTube.ChannelUrl("m.youtube.com/@jawed/playlists?si=abc") == url, "Tab / mobile URL");
        Check(YouTube.ChannelUrl("@Пример").Contains(Uri.EscapeDataString("Пример")), "Unicode handle");
        Check(YouTube.ChannelUrl("https://youtube.com/channel/UC4QobU6STFB0P71PMvOGN5A").EndsWith("/videos"), "Channel ID");
        foreach (var input in new[] { "", "--exec", "https://youtube.com.example.org/@test",
                     "https://youtube.com/watch?v=abcdefghijk", "https://youtube.com/@test%2Fvideos" })
            Reject<ArgumentException>(() => YouTube.ChannelUrl(input), "Invalid input " + input);
        var page = YouTube.ParsePage("""
            {"channel_id":"UC4QobU6STFB0P71PMvOGN5A","channel":"Тест",
             "entries":[null,{"id":"abcdefghijk","title":"Тест видео","duration":3691,"view_count":123},
                        {"id":"00000000000","live_status":"is_live"},{"id":"abc"}]}
            """);
        Check(page.Videos.Count == 2 && page.Videos[0].Duration == "1:01:31", "Video JSON / invalid entries");
        Check(!page.Videos[1].CanDownload && page.Videos[1].Duration == "", "Live and missing fields");
        Check(YtDlp.ParseProgress("DL_PROGRESS:  42.3%| 2MiB/s|00:03")?.Percent == 42.3, "Progress");
        Check(YtDlp.ParseProgress("DL_PROGRESS:Unknown|NA|NA")?.Percent is null, "Unknown progress");
        Reject<InvalidDataException>(() => YtDlp.CompletedFile("unrelated log", "."), "No final file marker");
        var root = Path.GetFullPath(Path.Combine(".work", "checks", Guid.NewGuid().ToString("N")));
        var settings = Path.Combine(root, "prefs.json");
        var folder = Path.Combine(root, "Видео для проверки");
        new Preferences([page.Channel], page.Channel.Id, folder).Save(settings);
        Check(Preferences.Load(settings).Channels!.Single() == page.Channel, "Settings round trip");
        File.WriteAllText(settings, JsonSerializer.Serialize(new { Channels = new[] { page.Channel }, SelectedId = page.Channel.Id, Folder = folder }));
        var old = Preferences.Load(settings);
        Check(old.Theme == Appearance.System && old.Channels!.Single() == page.Channel && old.Folder == folder, "Upgrade 0.1 preferences");
        foreach (var choice in Enum.GetValues<Appearance>())
        {
            (old with { Theme = choice }).Save(settings);
            Check(Preferences.Load(settings).Theme == choice, $"Save {choice} theme");
        }
        string path = Path.Combine(root, "файл & 100%.mp4");
        var output = "DL_FILE:" + JsonSerializer.Serialize(path);
        Reject<IOException>(() => YtDlp.CompletedFile(output, root), "Missing video");
        File.WriteAllText(path, "fixture");
        Check(YtDlp.CompletedFile(output, root) == path, "Unicode output");
        Reject<IOException>(() => YtDlp.CompletedFile(output, folder), "Wrong destination");
        File.Delete(path);
        CheckStore(root, page);
        CheckPreviewStore(root);
        CheckFormats(root);
        CheckAudio(root).GetAwaiter().GetResult();
        CheckShorts(root).GetAwaiter().GetResult();
        CheckStreams(root).GetAwaiter().GetResult();
        CheckBatchStore(root);
        CheckAppUpdates(root).GetAwaiter().GetResult();
        CheckDirectPlaylists(root);
        DownloadChecks.Run(root).GetAwaiter().GetResult();
        CollectionChecks.Run(root);
        ProfileChecks.Run(root);
        TrackingChecks.Run(root).GetAwaiter().GetResult();
        AutomationChecks.Run(root).GetAwaiter().GetResult();
        ReleaseChecks.Run(root).GetAwaiter().GetResult();
        ProxyChecks.Run(root);
        if (args.Contains("--proxy-loopback")) ProxyChecks.Loopback(root).GetAwaiter().GetResult();
        if (args.Contains("--large")) ReleaseChecks.Large(root);
        if (!args.Contains("--live") && !args.Contains("--catalog") && !args.Contains("--themes") && !args.Contains("--offline")) return 0;

        // Explicit integration check. Use a separate settings file and an isolated output directory.
        Console.WriteLine("Live check  " + root);
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/yt-dlp-ui-manager;component/Theme.xaml", UriKind.Relative) });
        var testFile = Path.Combine(root, "live.json");
        bool windowsDark = false;
        var window = new MainWindow(testFile, args.Contains("--themes") ? () => windowsDark : null,
            enableTray: args.Contains("--catalog"))
        {
            ShowInTaskbar = false, ShowActivated = false, Opacity = 0
        };
        app.Startup += async (_, _) =>
        {
            try
            {
                window.Show();
                await Task.Delay(250);
                await WaitForIdle(window);
                Console.WriteLine(window.EngineLabel.Text);
                Snapshot(window, root, "start");
                if (args.Contains("--offline"))
                {
                    await CheckLinkInput(root, page);
                    if (args.Contains("--video-fixture"))
                    {
                        await CheckSingleDownloads(root);
                        await CheckFormatWindows(root);
                        await CheckAudioWindows(root);
                        await CheckShortsWindows(root);
                        await CheckStreamWindows(root);
                        await CheckPlaylistWindow(root);
                        await CheckBatchWindow(root);
                        await CheckReleaseWindow(root);
                    }
                    await CheckCollectionWindow(root);
                    var legacyFile = Path.Combine(root, "migration", "settings.json");
                    new Preferences([page.Channel], page.Channel.Id, folder, Appearance.Dark).Save(legacyFile);
                    var migrated = new MainWindow(legacyFile);
                    Check(migrated.Channels.Items.Count == 1 && File.Exists(legacyFile + ".v02.bak")
                          && Preferences.Load(legacyFile).Channels == null, "Legacy JSON migration and backup");
                    migrated.Close();
                    var db = new CatalogStore(Path.GetDirectoryName(legacyFile)!);
                    db.SavePage(page, default);
                    db.SavePlaylists(page.Channel.Id, [new Playlist("PLtest", "Лекции", null)], default);
                    db.ReplaceVideos(page.Channel, db.Playlists(page.Channel.Id).Single(), [page.Videos[0]], default);
                    var offline = new MainWindow(legacyFile) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                    offline.Show();
                    await WaitForIdle(offline);
                    Check(offline.Videos.Items.Count == 2 && offline.Folder.Text == folder && IsDark(offline), "Local catalog after restart");
                    offline.SearchBox.Text = "тЕсТ вИДЕО";
                    await Task.Delay(350);
                    Check(offline.Videos.Items.Count == 1, "Search in restarted WPF window");
                    Click(offline.PlaylistsTab);
                    await WaitForIdle(offline);
                    Check(offline.PlaylistList.Items.Count == 1, "Offline playlist list");
                    await OpenFirstPlaylist(offline);
                    Check(offline.Videos.Items.Count == 1 && offline.DownloadButton.IsEnabled, "Cached playlist without network");
                    Click(offline.DownloadsButton);
                    Click(offline.Transfers.Pause);
                    Check(db.Paused, "WPF queue pause");
                    Click(offline.DownloadsButton);
                    offline.ProfilePicker.IsDropDownOpen = true;
                    await Task.Delay(150);
                    Check(offline.ProfilePicker.ItemContainerGenerator.ContainerFromIndex(2) is ComboBoxItem { IsVisible: true },
                        "WPF profile menu opens");
                    offline.ProfilePicker.SelectedIndex = 2;
                    offline.ProfilePicker.IsDropDownOpen = false;
                    Check(offline.ProfilePicker.Text == "До 1080p", "WPF select profile");
                    EditProfile(offline, editor =>
                    {
                        Click(editor.Duplicate);
                        editor.ProfileName.Text = "Лекции";
                        editor.Subtitles.SelectedIndex = 2;
                        editor.Metadata.IsChecked = true;
                        editor.Rate.Text = "2M";
                        editor.FlagsTab.IsChecked = true;
                        editor.Flags.Text = "--exec test";
                        Click(editor.SaveProfile);
                        Check(editor.IsVisible && editor.Notice.Text.Contains("не поддерживается"), "WPF blocks unsupported flags");
                        editor.Flags.Text = "--write-thumbnail --concurrent-fragments 4";
                        Snapshot(editor, root, "flags");
                        editor.SettingsTab.IsChecked = true;
                        Snapshot(editor, root, "profile");
                        editor.CommandTab.IsChecked = true;
                        Snapshot(editor, root, "command");
                        Check(editor.CommandLine.Text.Contains("--limit-rate '2M'") && editor.PreviewPath.Text.EndsWith(".mp4"),
                            "WPF preview of command and output path");
                        Click(editor.SaveProfile);
                    });
                    Check(offline.ProfilePicker.Text == "Лекции", "Saved copy selected in current playlist");
                    OpenCard(offline, offline.DownloadButton, dialog =>
                    {
                        Check(dialog.SelectedProfile.Name == "Лекции" && dialog.Target.Text.StartsWith(Path.Combine(folder, "Тест", "Лекции"))
                            && dialog.Target.Text.EndsWith(".mp4"), "Preview preserves playlist context and selected profile");
                        Click(dialog.Confirm);
                    });
                    await Task.Delay(150);
                    Check(db.Jobs().Single().Folder == Path.Combine(folder, "Тест", "Лекции") &&
                        db.Jobs().Single().Profile is { Name: "Лекции", Metadata: true, Rate: "2M" }, "Playlist folder and profile captured");
                    var entries = new[] { "Как устроена оптика", "Свет и цвет", "Разбор задач по физике" }
                        .Select((title, i) => new Video($"xyz1230000{i}", title, 123, null, 7800, null, "Тест"));
                    db.ReplaceVideos(page.Channel, null, [page.Videos[0], .. entries], default);
                    Click(offline.VideosTab);
                    offline.Videos.SelectAll();
                    EditProfile(offline, editor =>
                    {
                        editor.Container.SelectedIndex = 2;
                        Click(editor.ApplyOnce);
                    });
                    Check(offline.ProfilePicker.Text.StartsWith("Один раз"), "WPF one-off profile selected");
                    Click(offline.DownloadButton);
                    await Task.Delay(200);
                    Check(db.Jobs().Count == 4 && db.Jobs().All(j => j.State == DownloadState.Queued), "WPF multi-selection, skip playlist duplicate");
                    Check(db.Jobs().Count(j => j.Profile is { Container: "mkv", Name: "Разовые настройки" }) == 3 && !offline.ProfilePicker.Text.StartsWith("Один раз"),
                        "One-off profile applied to batch and reset");
                    Click(offline.DownloadsButton);
                    Snapshot(offline, root, "queue");
                    offline.Width = offline.MinWidth;
                    offline.Height = offline.MinHeight;
                    await Task.Delay(200);
                    Snapshot(offline, root, "small-queue");
                    Check(offline.Transfers.Rows.Items.Count == 4, "Queue rows");
                    offline.Close();
                    await CheckTrackerWindow(root, page, args.Contains("--notice"));
                    if (!args.Contains("--catalog") && !args.Contains("--live") && !args.Contains("--themes")) { app.Shutdown(0); return; }
                }
                if (args.Contains("--themes"))
                {
                    var hwnd = new WindowInteropHelper(window).Handle;
                    const int wmGetIcon = 0x007F;
                    Check(window.Mascot.Source is BitmapSource { PixelWidth: >= 128 } && window.Mascot.ActualWidth >= 60
                          && SendMessage(hwnd, wmGetIcon, 0, 0) != 0 && SendMessage(hwnd, wmGetIcon, 1, 0) != 0,
                          "Mascot and both native window icons");
                    Check(window.SystemChoice.IsChecked == true && !IsDark(window), "System theme defaults to Windows");
                    windowsDark = true;
                    await SignalSettingsChange(window);
                    Check(IsDark(window) && window.SystemChoice.IsChecked == true, "System theme updates while open");
                    Snapshot(window, root, "system-dark");
                    window.LightChoice.IsChecked = true;
                    await SignalSettingsChange(window);
                    Check(!IsDark(window) && Preferences.Load(testFile).Theme == Appearance.Light, "Light overrides system");
                    var light = window.Background;
                    window.OriginalChoice.IsChecked = true;
                    await SignalSettingsChange(window);
                    Check(window.Background != light && window.AddButton.Background is SolidColorBrush { Color: { R: 254, G: 84, B: 79 } }
                          && Preferences.Load(testFile).Theme == Appearance.Original, "Original overrides light and system");
                    var restored = new MainWindow(testFile, () => true);
                    Check(restored.OriginalChoice.IsChecked == true && restored.Background is SolidColorBrush { Color: { R: 255, G: 252, B: 248 } },
                          "Restored Original before first render");
                    restored.Close();
                    Snapshot(window, root, "original-welcome");
                    window.DarkChoice.IsChecked = true;
                    windowsDark = false;
                    await SignalSettingsChange(window);
                    Check(IsDark(window) && Preferences.Load(testFile).Theme == Appearance.Dark, "Dark overrides system");
                    var reopened = new MainWindow(testFile, () => false);
                    Check(reopened.DarkChoice.IsChecked == true && IsDark(reopened), "Restored theme before first render");
                    reopened.Close();
                    window.SystemChoice.IsChecked = true;
                    Check(!IsDark(window) && Preferences.Load(testFile).Theme == Appearance.System, "Back to system");
                    if (!args.Contains("--catalog") && !args.Contains("--live")) { app.Shutdown(0); return; }
                }
                if (args.Contains("--catalog"))
                {
                    // Keep the Windows account name out of preview screenshots.
                    window.Folder.Text = Path.Combine(Path.GetPathRoot(root)!, "Видео");
                    window.ChannelInput.Text = "@3blue1brown";
                    Click(window.AddButton);
                    await Task.Delay(150);
                    Click(window.CancelButton);
                    await WaitForIdle(window);
                    Check(window.Status.Text.Contains("отменена") && window.Channels.Items.Count == 0, "Cancel before saving");
                    Click(window.AddButton);
                    await WaitForIdle(window);
                    Check(window.Videos.Items.Count == YouTube.PageSize, "First page");
                    await WaitForIndex(window);
                    Check(window.MoreButton.IsVisible && window.Channels.SelectedItem is Channel { Avatar: not null }, "Complete catalog and avatar");
                    await Task.Delay(1500);
                    window.LightChoice.IsChecked = true;
                    Snapshot(window, root, "catalog");
                    var current = window.Videos.SelectedItem;
                    window.OriginalChoice.IsChecked = true;
                    Snapshot(window, root, "catalog-original");
                    EditProfile(window, editor =>
                    {
                        Click(editor.NewProfile);
                        editor.ProfileName.Text = "Лекции";
                        editor.Quality.SelectedIndex = 4;
                        editor.Container.SelectedIndex = 1;
                        editor.Metadata.IsChecked = true;
                        editor.Subtitles.SelectedIndex = 2;
                        editor.Rate.Text = "2M";
                        editor.Flags.Text = "--concurrent-fragments 4 --write-thumbnail";
                        Snapshot(editor, root, "profile-original");
                        editor.FlagsTab.IsChecked = true;
                        Snapshot(editor, root, "flags-original");
                        editor.Close();
                    });
                    window.DarkChoice.IsChecked = true;
                    Snapshot(window, root, "catalog-dark");
                    Check(IsDark(window) && window.Videos.SelectedItem == current && window.DownloadButton.IsEnabled,
                        "Changing theme preserves selection and download action");
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                    await Task.Delay(200);
                    Snapshot(window, root, "small");
                    var firstRow = (ListBoxItem)window.Videos.ItemContainerGenerator.ContainerFromIndex(0);
                    Check(firstRow.ActualWidth <= window.Videos.ActualWidth, "Rows fit after resize");
                    Click(window.MoreButton);
                    await WaitForIdle(window);
                    Check(window.Videos.Items.Count > YouTube.PageSize && window.Videos.SelectedIndex == YouTube.PageSize, "Next page by channel ID");
                    var last = (Video)window.Videos.Items[45];
                    window.SearchBox.Text = last.Id;
                    await Task.Delay(350);
                    Check(window.Videos.Items.Count == 1 && ((Video)window.Videos.SelectedItem).Id == last.Id, "Search past page one");
                    Click(window.ClearSearch);
                    await Task.Delay(350);
                    window.Width = 1140;
                    window.Height = 862;
                    Click(window.PlaylistsTab);
                    await WaitForIdle(window);
                    await Task.Delay(1400);
                    Check(window.PlaylistList.Items.Count > 0, "Channel playlists");
                    Snapshot(window, root, "playlists");
                    await OpenFirstPlaylist(window);
                    await Task.Delay(1000);
                    Check(window.Videos.Items.Count > 0 && window.DownloadButton.IsEnabled, "Downloadable playlist contents");
                    Snapshot(window, root, "playlist");
                    Click(window.FollowButton);
                    await window.ChecksIdle.WaitAsync(TimeSpan.FromMinutes(2));
                    var tracked = new CatalogStore(root);
                    Check(tracked.Watches().Single().LastFull.HasValue && tracked.UnreadCount() == 0,
                        "Live playlist baseline without notifications");
                    Click(window.PlaylistBack);
                    Check(window.PlaylistList.Items[0] is Playlist { Count: > 0 }, "Stored playlist count");
                    Click(window.AllVideosButton);
                    window.SearchBox.Text = last.Id;
                    await Task.Delay(300);
                    Check(window.Videos.Items.Count == 1, "Global video search");
                    window.SearchBox.Text = "linear algebra";
                    await Task.Delay(2000);
                    Snapshot(window, root, "search");
                    window.Channels.SelectedIndex = 0;
                    Click(window.RefreshButton);
                    await WaitForIdle(window);
                    Check(window.Videos.Items.Count == YouTube.PageSize && window.Channels.Items.Count == 1, "Refresh, no duplicate channels");
                    await WaitForIndex(window);
                    Click(window.FollowButton);
                    await window.ChecksIdle.WaitAsync(TimeSpan.FromMinutes(2));
                    Check(tracked.Watches().Count == 2 && tracked.Watches().All(w => w.LastFull.HasValue) && tracked.UnreadCount() == 0,
                        "Live channel baseline and independent playlist");
                    Click(window.NewsButton);
                    Click(window.SubscriptionsButton);
                    await Task.Delay(150);
                    Snapshot(window, root, "subscriptions");
                    Click(window.Subscriptions.Back);
                    Click(window.AllVideosButton);
                    window.Channels.SelectedIndex = 0;
                    if (!args.Contains("--live"))
                    {
                        // Replay the last three additions against an older snapshot, in this test database only.
                        var owner = tracked.Watches().Single(w => w.Playlist == null);
                        var items = tracked.Search(owner.Source.Id, null, "", 5000).Rows;
                        tracked.Unfollow(owner.Id);
                        var now = DateTimeOffset.UtcNow;
                        long id = tracked.Follow(owner.Source.Id, null, now);
                        tracked.ConfigureWatch(id, 60, false, now);
                        var replay = tracked.Watches().Single(w => w.Id == id);
                        tracked.ApplyCheck(replay, new(items.Skip(3).ToArray(), true), now.AddHours(-1), default);
                        tracked.ApplyCheck(replay, new(items, true), now, default);
                        Click(window.NewsButton);
                        await Task.Delay(350);
                        Check(window.Videos.Items.Count == 3 && window.UnreadText.Text == "3", "Feed displays simulated additions with real metadata");
                        window.OriginalChoice.IsChecked = true;
                        Snapshot(window, root, "feed-catalog");
                        window.DarkChoice.IsChecked = true;
                        Click(window.AllVideosButton);
                        window.Channels.SelectedIndex = 0;
                        Click(window.DownloadsButton);
                        Click(window.Transfers.Pause);
                        Check(new CatalogStore(root).Paused, "Pause before queue preview");
                        Click(window.DownloadsButton);
                        window.Folder.Text = folder;
                        window.Videos.SelectedItems.Clear();
                        foreach (var video in window.Videos.Items.Cast<Video>().Where(v => v.CanDownload).Take(4))
                            window.Videos.SelectedItems.Add(video);
                        Click(window.DownloadButton);
                        Click(window.DownloadsButton);
                        await Task.Delay(1300);
                        Check(window.Transfers.Rows.Items.Count == 4, "Queue with real metadata");
                        Snapshot(window, root, "queue-catalog");
                        window.OriginalChoice.IsChecked = true;
                        Snapshot(window, root, "queue-original");
                        window.Subscriptions.Keep.IsChecked = false;
                        app.Shutdown(0);
                        return;
                    }
                }
                window.Folder.Text = folder;
                window.ChannelInput.Text = "@jawed";
                Click(window.AddButton);
                await WaitForIdle(window);
                await Task.Delay(1200);
                Snapshot(window, root, "list");
                Check(window.Videos.SelectedItem is Video { Id: "jNQXAC9IVRw" }
                     && window.DownloadButton.IsEnabled, "Selected Me at the zoo");
                EditProfile(window, editor =>
                {
                    editor.Quality.SelectedIndex = Array.IndexOf(DownloadProfile.Heights, 360);
                    editor.Container.SelectedIndex = 1;
                    editor.Metadata.IsChecked = true;
                    editor.Flags.Text = "--concurrent-fragments 2 --no-mtime";
                    editor.Rate.Text = "2M";
                    Click(editor.ApplyOnce);
                });
                var descriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
                bool sawProgress = false;
                descriptor.AddValueChanged(window.MiniSpeed, (_, _) =>
                {
                    if (window.MiniSpeed.Text.Contains('%')) sawProgress = true;
                });
                OpenCard(window, window.DownloadButton, dialog => Click(dialog.Confirm));
                var store = new CatalogStore(root);
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                while (store.Jobs().Any(j => j.Active)) await Task.Delay(100, timeout.Token);
                await Task.Delay(200);
                Console.WriteLine(window.Status.Text);
                Snapshot(window, root, "result");
                Check(store.Jobs().Single().Profile?.MaxHeight == 360 && store.Jobs().Single().FilePath?.EndsWith(".mp4") == true,
                    "Live one-off MP4 profile");
                Check(window.ShowButton.Visibility == Visibility.Visible &&
                      Directory.GetFiles(Path.Combine(folder, "jawed", "Без плейлиста")).Any(f =>
                          f.Contains("[jNQXAC9IVRw]") && !f.EndsWith(".part")), "Downloaded in WPF");
                Click(window.DownloadsButton);
                await Task.Delay(250);
                Snapshot(window, root, "history");
                Check(window.Transfers.HistoryTab.IsChecked == true && window.Transfers.Rows.Items.Count == 1, "Saved file shown in history");
                Check(store.Enqueue([(Video)window.Videos.SelectedItem], folder, null, null).Skipped == 1, "Block live duplicate");
                Check(Preferences.Load(Path.Combine(root, "live.json")).Folder == folder, "Last folder saved");
                Check(sawProgress, "Download percentage");
                await WaitForIndex(window);
                Check(store.Channels().Any(c => c.Name == "jawed") && store.Search(null, null, "Me at the zoo", 30).Total > 0,
                    "Second channel and global search");
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }

    static void CheckStore(string root, Page page)
    {
        var dir = Path.Combine(root, "store");
        var db = new CatalogStore(dir);
        var channel = page.Channel;
        db.Initialize([channel]);
        var old = new Video("AABBCCDDEEF", "Звёзды 100%_света", 42, null, 10, null, "Астрономия");
        var playlist = new Playlist("PLtest", "Лекции", null);
        db.SavePage(new Page(channel, [old, .. page.Videos], false), default);
        db.SavePlaylists(channel.Id, [playlist], default);
        db.ReplaceVideos(channel, playlist, [old with { Author = null }, old], default);
        db.SavePlaylists(channel.Id, [playlist with { Title = "Курс" }], default);
        db = new CatalogStore(dir);
        db.Initialize([]);
        Check(db.Playlists(channel.Id).Single() is { Count: 1, Title: "Курс" }, "Playlist relation survives metadata refresh");
        Check(db.Search(null, null, "", 2) is { Rows.Count: 2, Total: 3 }, "Global unique video IDs");
        Check(db.Search(channel.Id, null, "АСТРО звезды 100%_", 30).Rows.Single() == old, "Unicode, Cyrillic and literal LIKE symbols");
        db.SavePage(page with { HasMore = true }, default);
        Check(db.Search(channel.Id, null, "", 30).Total == 3 && !db.State(channel.Id).Complete, "Preserve older pages");
        Reject<OperationCanceledException>(() => db.ReplaceVideos(channel, null, [], new CancellationToken(true)), "Cancelled import");
        Check(db.Search(channel.Id, null, "", 30).Total == 3, "Preserve old links after cancellation");
        db.ReplaceVideos(channel, null, page.Videos, default);
        Check(db.Search(channel.Id, null, "", 30).Total == 2 && db.Search(null, null, "звёзды", 30).Total == 1, "Shared playlist video survives refresh");
        db.Remove(channel.Id);
        db.Initialize([channel]);
        Check(db.Channels().Count == 0 && db.Search(null, null, "", 30).Total == 0, "One-time migration and removal");
    }

    static async Task WaitForIndex(MainWindow window)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (window.IndexPanel.IsVisible) await Task.Delay(200, timeout.Token);
        Console.WriteLine(window.Status.Text);
    }

    static async Task CheckTrackerWindow(string root, Page page, bool testNotice)
    {
        string directory = Path.Combine(root, "tray");
        string prefs = Path.Combine(directory, "settings.json");
        var db = new CatalogStore(directory);
        db.Initialize([page.Channel]);
        db.Paused = true; // Exercise the real scheduling UI without starting any media downloads.
        db.SavePage(page, default);
        db.SavePlaylists(page.Channel.Id, [new Playlist("PLtest", "Лекции по физике", null)], default);
        db.ReplaceVideos(page.Channel, db.Playlists(page.Channel.Id).Single(), [page.Videos[0]], default);
        new Preferences(null, page.Channel.Id, Path.Combine(Path.GetPathRoot(root)!, "Видео"), Appearance.Original).Save(prefs);
        bool updated = false;
        var first = new Video("abc01234567", "Почему небо голубое?", 432, null, null, null, "Тест");
        var second = new Video("xyz01234567", "Что такое свет", 653, null, null, null, "Тест");
        Task<ScanResult> Response(Watch watch, bool full, CancellationToken token)
        {
            List<Video> items = [page.Videos[0]];
            if (updated && watch.Playlist == null) items.Insert(0, first);
            if (updated && watch.Playlist != null) items.AddRange([first, second]);
            return Task.FromResult(new ScanResult(items, true));
        }
        // Use the system ANSI code page for the WScript.Shell shortcut fixture.
        string shortcutTestFolder = GetACP() is 1251 or 65001 ? "Тест ярлыка" : "Startup";
        var startup = new StartupShortcut(Path.Combine(directory, shortcutTestFolder), Path.Combine(AppContext.BaseDirectory, "PrototypeChecks.exe"));
        var ui = new MainWindow(prefs, enableTray: true, scanSource: Response, startInTray: true, shortcut: startup)
            { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        ui.Show();
        await WaitForIdle(ui);
        Check(!ui.IsVisible && ui.IsLoaded, "Background startup hides the window after tray initialization");
        ui.RestoreWindow();
        Check(ui.IsVisible && ui.ShowInTaskbar && ui.Opacity == 1, "Restore after background startup");
        ui.ShowInTaskbar = false;
        ui.Opacity = 0;
        await Task.Delay(150);
        Check(ui.ToTray.IsVisible, "Tray icon initialized");
        Click(ui.FollowButton);
        await ui.ChecksIdle;
        Click(ui.PlaylistsTab);
        await OpenFirstPlaylist(ui);
        Click(ui.FollowButton);
        await ui.ChecksIdle;
        Check(db.Watches().Count == 2 && db.UnreadCount() == 0, "WPF opt-in and silent baseline");
        Click(ui.NewsButton);
        Click(ui.SubscriptionsButton);
        await Task.Delay(150);
        ui.Subscriptions.Rows.UpdateLayout();
        Check(ui.Subscriptions.Rows.Items.Count == 2, "WPF subscriptions list");
        if (testNotice)
        {
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ui.NotificationShown += () => shown.TrySetResult();
            Click(ui.Subscriptions.TestNotification);
            await Task.WhenAny(shown.Task, Task.Delay(4500));
            Console.WriteLine(shown.Task.IsCompleted ? "OK  Windows balloon shown" : "Windows did not report balloon display");
        }
        var row = (ListBoxItem)ui.Subscriptions.Rows.ItemContainerGenerator.ContainerFromIndex(0);
        var interval = Child<ComboBox>(row)!;
        interval.IsDropDownOpen = true;
        await Task.Delay(100);
        interval.SelectedIndex = 0;
        interval.IsDropDownOpen = false;
        await Task.Delay(100);
        Check(db.Watches()[0].Minutes == 15, "WPF interval saved");
        ui.Subscriptions.Rows.UpdateLayout();
        row = (ListBoxItem)ui.Subscriptions.Rows.ItemContainerGenerator.ContainerFromIndex(0);
        var notify = Child<CheckBox>(row)!;
        notify.IsChecked = false;
        Click(notify);
        Check(!db.Watches()[0].Notify, "WPF notification switch saved");
        db.ConfigureWatch(db.Watches()[1].Id, 60, false, DateTimeOffset.UtcNow);
        ui.Subscriptions.Rows.UpdateLayout();
        var target = (ListBoxItem)ui.Subscriptions.Rows.ItemContainerGenerator.ContainerFromIndex(1);
        var editRule = ui.Dispatcher.InvokeAsync(() =>
        {
            var editor = ui.OwnedWindows.OfType<RuleWindow>().Single();
            try
            {
                Check(editor.EnableRule.IsChecked == false && editor.Mode.SelectedIndex == 1, "New rule is opt-in with a night preset");
                editor.EnableRule.IsChecked = true;
                editor.Mode.SelectedIndex = 2;
                editor.StartTime.Text = "25:00";
                Click(editor.SaveRule);
                Check(editor.IsVisible && !db.Watches()[1].Automatic, "Invalid local time cannot enable a rule");
                editor.StartTime.Text = "22:30";
                editor.Include.Text = "свет, небо";
                editor.Exclude.Text = "анонс, трейлер";
                editor.Minimum.Text = "5";
                editor.Maximum.Text = "45";
                editor.Profile.SelectedIndex = 2;
                editor.Reserve.Text = "10";
                Snapshot(editor, root, "rule-initial");
                Click(editor.SaveRule);
            }
            finally { if (editor.IsVisible) editor.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        Click(FindButton(target, "rule")!);
        if (!editRule.Task.IsCompleted) throw new Exception(ui.Subscriptions.Note.Text);
        editRule.Task.GetAwaiter().GetResult();
        Check(db.Watches()[1].Rule is { Enabled: true, ProfileId: "hd", Schedule.ReserveGiB: 10 }, "WPF rule persisted");
        await Task.Delay(150);
        Snapshot(ui, root, "automation");
        updated = true;
        ui.Close();
        Check(!ui.IsVisible && ui.IsLoaded, "Close to tray keeps window alive");
        Click(ui.Subscriptions.CheckAll);
        await ui.ChecksIdle;
        ui.RestoreWindow();
        await Task.Delay(100);
        Click(ui.Subscriptions.Back);
        Check(ui.IsVisible && ui.UnreadText.Text == "2" && ui.Videos.Items.Count == 2, "Hidden checks and restore with unread counter");
        Check(db.Paused && db.Jobs().Count == 2 && db.Jobs().All(j => j.State == DownloadState.Queued &&
            j.AutoWatchId == db.Watches()[1].Id && j.Profile?.Id == "hd"), "Hidden monitor queues matching videos with the playlist's profile");
        Click(ui.DownloadsButton);
        await Task.Delay(150);
        Snapshot(ui, root, "scheduled");
        var journal = new DiagnosticLog(Path.Combine(directory, "logs"));
        journal.Write(Area.Queue, Activity.Retry, Problem.Connection, 2);
        journal.Write(Area.Queue, Activity.Complete, number: 2);
        var diagnostics = ui.Dispatcher.InvokeAsync(() =>
        {
            var panel = ui.OwnedWindows.OfType<DiagnosticsWindow>().Single();
            try
            {
                Snapshot(panel, root, "diagnostics");
                CheckProxyWindow(panel, directory, root);
                Check(panel.RunAtLogin.IsChecked == false && !startup.Exists, "Autostart defaults off");
                panel.RunAtLogin.IsChecked = true;
                Click(panel.RunAtLogin);
                Check(startup.Enabled, "Windows shortcut targets the EXE with --tray in isolated folder");
                panel.RunAtLogin.IsChecked = false;
                Click(panel.RunAtLogin);
                Check(!startup.Exists, "Disable startup removes test shortcut");
                panel.Warnings.IsChecked = true;
                Click(panel.Warnings);
                var report = Path.Combine(directory, "report.txt");
                panel.ExportTo(report);
                Check(panel.Rows.Items.Count == 1 && File.ReadAllText(report).Contains("Соединение прервано") &&
                    !File.ReadAllText(report).Contains(page.Channel.Name), "Filter and export diagnostic events");
            }
            finally { panel.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        Click(ui.DiagnosticsButton);
        diagnostics.Task.GetAwaiter().GetResult();
        Click(ui.NewsButton);
        Click(ui.SubscriptionsButton);
        ui.Subscriptions.Rows.UpdateLayout();
        target = (ListBoxItem)ui.Subscriptions.Rows.ItemContainerGenerator.ContainerFromIndex(1);
        var reopen = ui.Dispatcher.InvokeAsync(() =>
        {
            var editor = ui.OwnedWindows.OfType<RuleWindow>().Single();
            try
            {
                Check(editor.EnableRule.IsChecked == true && editor.StartTime.Text == "22:30" &&
                    editor.Preview.Text.EndsWith("— 2") && editor.Profile.SelectedIndex == 2, "Reopen rule, sample matches new arrivals");
                Snapshot(editor, root, "rule");
                editor.Mode.SelectedIndex = 0;
                Check(editor.Times.Visibility == Visibility.Collapsed, "All-day preset hides time inputs");
            }
            finally { editor.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        Click(FindButton(target, "rule")!);
        reopen.Task.GetAwaiter().GetResult();
        Click(ui.Subscriptions.Back);
        Snapshot(ui, root, "feed");
        ui.Width = ui.MinWidth;
        ui.Height = ui.MinHeight;
        await Task.Delay(150);
        Snapshot(ui, root, "feed-small");
        ui.UnreadOnly.IsChecked = true;
        Click(ui.UnreadOnly);
        Click(ui.ReadAll);
        Check(db.UnreadCount() == 0 && ui.Videos.Items.Count == 0, "Mark all and filter WPF feed");
        Click(ui.SubscriptionsButton);
        await Task.Delay(150);
        Snapshot(ui, root, "subscriptions-small");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Closed += (_, _) => closed.TrySetResult();
        ui.ExitFromTray();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!ui.IsVisible && new WindowInteropHelper(ui).Handle == 0, "Explicit tray exit");
    }

    static T? Child<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (Child<T>(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    static async Task OpenFirstPlaylist(MainWindow window)
    {
        window.PlaylistList.UpdateLayout();
        var row = (ListBoxItem)window.PlaylistList.ItemContainerGenerator.ContainerFromIndex(0);
        Click(FindButton(row)!);
        await WaitForIdle(window);
    }

    static Button? FindButton(DependencyObject node, string? tag = null)
    {
        if (node is Button button && (tag == null || Equals(tag, button.Tag))) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindButton(VisualTreeHelper.GetChild(node, i), tag) is { } result) return result;
        return null;
    }

    static void Click(System.Windows.Controls.Primitives.ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    static async Task CheckLinkInput(string root, Page page)
    {
        var directory = Path.Combine(root, "link-input");
        var db = new CatalogStore(directory);
        db.Initialize([page.Channel]);
        var video = page.Videos[0];
        var similar = video with { Id = video.Id.ToUpperInvariant(), Title = "Другой ролик " + video.Id };
        var playlist = new Playlist("PLtest", "Лекции", null);
        db.SavePage(page with { Videos = [similar, video] }, default);
        db.SavePlaylists(page.Channel.Id, [playlist, new Playlist("PLempty", "Обзор", null)], default);
        db.ReplaceVideos(page.Channel, playlist, [video], default);
        var file = Path.Combine(directory, "settings.json");
        new Preferences(null, page.Channel.Id, Path.Combine(Path.GetPathRoot(root)!, "Видео"), Appearance.Original).Save(file);
        var ui = new MainWindow(file) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        ui.Show();
        await WaitForIdle(ui);
        var field = ui.ChannelInput;
        const string mixed = "https://youtu.be/abcdefghijk?list=PLtest&index=4&si=ignore";

        void KeyInField(Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(field), 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            field.RaiseEvent(args);
            if (!args.Handled) throw new Exception("Unhandled link input key " + key);
        }

        // Route the WPF paste event with a local data object, leaving the user's clipboard intact.
        void Paste(string text)
        {
            var data = new DataObject(DataFormats.UnicodeText, text);
            var paste = new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText);
            field.SelectAll();
            field.RaiseEvent(paste);
            if (!paste.CommandCancelled) field.SelectedText = (string)paste.DataObject.GetData(paste.FormatToApply);
        }

        try
        {
            Check(!ui.AddButton.IsEnabled && !ui.ScanOnAdd.IsVisible, "Empty link input");
            field.Text = "@example";
            Check(ui.ScanOnAdd.IsVisible && ui.AddButton.IsEnabled && ui.AddLabel.Text == "Добавить канал", "Channel action");
            ui.ScanOnAdd.IsChecked = true;
            Paste("  " + mixed + "\r\n");
            Check(field.Text == mixed && !ui.AddButton.IsVisible && ui.VideoOnly.IsVisible && ui.WholePlaylist.IsVisible &&
                  !ui.ScanOnAdd.IsVisible && ui.ScanOnAdd.IsChecked == false, "Pasted mixed link offers two choices");
            Snapshot(ui, root, "link-choice");
            KeyInField(Key.Enter);
            Check(field.Text == mixed && ui.Videos.Items.Count == 2 && ui.ChannelTitle.Text == page.Channel.Name &&
                  db.Jobs().Count == 0, "Enter never selects a mixed link implicitly");
            Click(ui.WholePlaylist);
            Check(ui.ChannelTitle.Text == playlist.Title && ui.Videos.Items.Count == 1 && field.Text == "",
                "Explicit list opens the saved playlist");
            Paste(mixed);
            Click(ui.VideoOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (ui.Videos.SelectedItem is not Video selected || selected.Id != video.Id || !ui.DownloadButton.IsEnabled)
                await Task.Delay(30, timeout.Token);
            Check(ui.Channels.SelectedItem == null && ui.Videos.Items.Count == 1 && ui.SearchBox.Text == video.Id,
                "Only the requested case-sensitive video ID, even with a title match");
            ui.SearchBox.Text = "Другой";
            while ((ui.Videos.SelectedItem as Video)?.Id != similar.Id) await Task.Delay(30, timeout.Token);
            Check(ui.Videos.Items.Count == 1, "Typing restores normal search");
            Paste(playlist.Url);
            KeyInField(Key.Enter);
            Check(ui.ChannelTitle.Text == playlist.Title, "Keyboard opens playlist");
            ui.Width = ui.MinWidth;
            ui.Height = ui.MinHeight;
            ui.DarkChoice.IsChecked = true;
            Paste("m.youtube.com/shorts/abcdefghijk?si=ignore");
            Check(ui.LinkHint.Text.Contains("Shorts") && ui.AddButton.IsEnabled, "Shorts hint before submit");
            OpenCard(ui, ui.AddButton, card => Check(card.VideoId == video.Id && card.VideoTitle.Text == video.Title &&
                card.Confirm.IsEnabled, "Shorts link opens the same local video by exact ID in the single-video card"));
            Check(db.Jobs().Count == 0, "Closing a cached Shorts card does not enqueue a video");
            Paste(mixed);
            Snapshot(ui, root, "link-choice-small");
            Check(ui.LinkChoices.ActualWidth > 0 && field.ActualWidth > 180 &&
                  ui.WholePlaylist.TranslatePoint(new Point(ui.WholePlaylist.ActualWidth, 0), ui).X <= ui.ActualWidth,
                  "Both link actions fit the smallest window");
            KeyInField(Key.Escape);
            Check(field.Text == "" && !ui.LinkChoices.IsVisible, "Escape clears the choice");
            Paste("https://youtube.com.example.org/@test");
            KeyInField(Key.Enter);
            Check(!ui.AddButton.IsEnabled && ui.LinkHint.IsVisible && ui.ChannelInput.IsEnabled, "Invalid link blocks submit");
            Paste("m.youtube.com/playlist?list=PLempty&si=ignore");
            Click(ui.AddButton);
            Check(ui.ChannelTitle.Text == "Обзор" && ui.Status.Text.Contains("Обновить") && ui.Videos.Items.Count == 0,
                  "Unopened playlist offers an explicit refresh");
            Paste("youtu.be/0123456789A?list=PLmissing&index=22");
            Check(ui.WholePlaylist.IsVisible && ui.ChannelTitle.Text == "Обзор", "Unknown playlist waits for explicit action");
            Check(db.Jobs().Count == 0 && db.Watches().Count == 0 && db.Channels().Count == 1, "Link navigation is read-only");
        }
        finally { ui.Close(); }
    }

    static async Task CheckCollectionWindow(string root)
    {
        string path = Path.Combine(root, "folderUI"), media = Path.Combine(path, "Архив лекций");
        var channel = new Channel("UC0000000000000000000001", "Лекции о природе");
        var db = new CatalogStore(path);
        db.Initialize([channel]);
        db.SavePlaylists(channel.Id, [], default);
        db.ReplaceVideos(channel, null, Enumerable.Range(1, 10).Select(CollectionChecks.Video).ToList(), default);
        for (int i = 1; i <= 8; i++) CollectionChecks.FileFor(media, i);
        CollectionChecks.FileFor(media, 45);
        db.SetChannelFolder(channel.Id, new(media, true));
        var settings = Path.Combine(path, "settings.json");
        new Preferences(null, channel.Id, media, Appearance.Original).Save(settings);
        var ui = new MainWindow(settings) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        ui.Show();
        await WaitForIdle(ui);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Until(Func<bool> done)
        {
            while (!done()) await Task.Delay(50, timeout.Token);
        }
        await Until(() => !ui.ScanningFolders && ui.CollectionSummary.Text.Contains("0 из 10"));
        Check(ui.CollectionButtonLabel.Text == "К импорту · 8" && db.Jobs().Count == 0,
            "WPF startup scan presents matches without importing");
        Snapshot(ui, root, "collection-before");
        var inspect = ui.Dispatcher.InvokeAsync(() =>
        {
            var dialog = ui.OwnedWindows.OfType<CollectionWindow>().Single();
            try
            {
                Check(dialog.Matches.Items.Count == 8 && dialog.ApplyButton.IsEnabled && dialog.Automatic.IsChecked == true,
                    "WPF channel preview and persisted automatic scan");
                Snapshot(dialog, root, "collection-preview");
                dialog.Category.SelectedIndex = 2;
                Check(dialog.Matches.Items.Count == 1 && !dialog.ApplyButton.IsEnabled, "WPF excluded files are read-only");
                dialog.Category.SelectedIndex = 0;
                Click(dialog.ToggleAll);
                Check(!dialog.ApplyButton.IsEnabled, "WPF empty selection cannot import");
                Click(dialog.ToggleAll);
                dialog.Width = dialog.MinWidth;
                dialog.Height = dialog.MinHeight;
                Snapshot(dialog, root, "collection-preview-small");
                Click(dialog.ApplyButton);
            }
            catch { dialog.Close(); throw; }
        }, DispatcherPriority.ApplicationIdle);
        Click(ui.CollectionButton);
        await inspect.Task;
        await Until(() => ui.CollectionSummary.Text.Contains("8 из 10"));
        Check(ui.SavedProgress.Value == 80 && db.Jobs().Count == 8, "WPF counters after import");
        ui.HideSaved.IsChecked = true;
        Click(ui.HideSaved);
        await Until(() => ui.Videos.Items.Count == 2);
        Check(ui.Videos.Items.Cast<Video>().First().Id == CollectionChecks.Video(9).Id, "WPF unsaved filter");
        Snapshot(ui, root, "collection-after");
        ui.Width = ui.MinWidth;
        ui.Height = ui.MinHeight;
        ui.ChannelInput.Text = "@example";
        await Task.Delay(100);
        Snapshot(ui, root, "collection-small");
        Check(ui.ScanOnAdd.IsVisible && ui.CollectionButton.IsVisible, "WPF add-time scan option and compact view");
        ui.Close();
        var manual = new CollectionWindow(db, channel, media, Appearance.Dark)
            { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        manual.Show();
        await Until(() => !manual.IsBusy);
        Check(manual.Preview is { NewCount: 0 } && !manual.ApplyButton.IsEnabled, "Manual rescan has no duplicates");
        manual.Automatic.IsChecked = false;
        Click(manual.Automatic);
        Check(!db.ChannelFolders()[channel.Id].AutoScan, "Disable automatic scans independently");
        Click(manual.Unlink);
        Check(db.ChannelFolders().Count == 0 && db.Jobs().Count == 8 && !manual.ScanButton.IsEnabled,
            "WPF unlink keeps history");
        manual.Close();
        var global = new CollectionWindow(db, null, media, Appearance.Light)
            { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        global.Show();
        await Until(() => !global.IsBusy);
        Check(global.Preview is { NewCount: 1 } && global.Category.Items.Count == 3 && global.Matches.Items.Count == 1,
            "Global preview includes other channels and allows cancellation");
        global.Close();
        Check(db.Jobs().Count == 8, "Closing a preview without confirmation preserves history");
    }

    static void CheckProxyWindow(DiagnosticsWindow panel, string directory, string root)
    {
        void Open(Action<ProxyWindow> test)
        {
            var edit = panel.Dispatcher.InvokeAsync(() =>
            {
                var window = panel.OwnedWindows.OfType<ProxyWindow>().Single();
                try { test(window); }
                finally { if (window.IsVisible) window.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            Click(panel.ProxyButton);
            edit.Task.GetAwaiter().GetResult();
        }
        Open(dialog =>
        {
            Check(dialog.UseProxy.IsChecked == false && !dialog.Test.IsEnabled, "WPF proxy defaults off");
            dialog.UseProxy.IsChecked = true;
            Click(dialog.UseProxy);
            dialog.Kind.SelectedIndex = 1;
            dialog.Host.Text = "localhost";
            dialog.Port.Text = "65536";
            Click(dialog.SaveProxy);
            Check(dialog.IsVisible && dialog.Notice.Text.Contains("65535"), "WPF rejects invalid proxy port");
            dialog.Port.Text = "1080";
            dialog.Authenticate.IsChecked = true;
            Click(dialog.Authenticate);
            dialog.Login.Text = "example";
            dialog.Secret.Password = Guid.NewGuid().ToString("N");
            Check(dialog.Test.IsEnabled && dialog.Credentials.IsVisible, "WPF can edit proxy credentials");
            Snapshot(dialog, root, "proxy");
            Click(dialog.SaveProxy);
        });
        var stored = new ProxyStore(directory).Current;
        Check(stored.Enabled && stored.Kind == ProxyKind.Socks5 && panel.ProxyStatus.Text.Contains("SOCKS5"),
            "WPF applied and persisted the selected proxy");
        Open(dialog =>
        {
            Check(dialog.Secret.Password.Length == 0 && dialog.Authenticate.IsChecked == true,
                "WPF never fills saved password into editor");
            dialog.Kind.SelectedIndex = 0;
            Click(dialog.SaveProxy);
            Check(dialog.IsVisible && dialog.Notice.Text.Contains("пароль"), "No secret reuse across endpoints");
        });
        Check(new ProxyStore(directory).Current == stored, "Cancelling proxy changes leaves the prior state");
        Open(dialog => { Click(dialog.Reset); Click(dialog.SaveProxy); });
        Check(new ProxyStore(directory).Current == ProxySettings.Off, "Reset clears stored credentials");
    }

    static void EditProfile(MainWindow owner, Action<ProfileWindow> action)
    {
        var edit = owner.Dispatcher.InvokeAsync(() =>
        {
            var editor = owner.OwnedWindows.OfType<ProfileWindow>().Single();
            try { action(editor); }
            finally { if (editor.IsVisible) editor.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        Click(owner.EditProfile);
        if (!edit.Task.IsCompleted) throw new Exception("Profile window failed to open: " + owner.Status.Text);
        edit.Task.GetAwaiter().GetResult();
    }

    static bool IsDark(Window window) => ((SolidColorBrush)window.Background).Color.R < 128;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern nint SendMessage(nint handle, int message, nint wParam, nint lParam);

    static async Task SignalSettingsChange(Window window)
    {
        // Notify this test window only. The real Windows preference stays untouched.
        SendMessage(new WindowInteropHelper(window).Handle, 0x001A, 0, 0);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    static async Task WaitForIdle(MainWindow window)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        string previous = "";
        while (!window.ChannelInput.IsEnabled)
        {
            if (previous != window.Status.Text) Console.WriteLine(previous = window.Status.Text);
            await Task.Delay(150, timeout.Token);
        }
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Console.WriteLine(window.Status.Text);
    }

    static void Snapshot(Window window, string folder, string name)
    {
        var grid = (FrameworkElement)window.Content;
        grid.UpdateLayout();
        var bounds = grid.LayoutTransform.TransformBounds(new Rect(grid.RenderSize));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(grid);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        png.Save(file);
    }
}
