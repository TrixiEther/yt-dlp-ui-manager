using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using YtDlpManager;

static partial class Program
{
    static void CheckSingleMetadata()
    {
        const string id = "Single_0001";
        const string json = """
            {"id":"Single_0001","_type":"video","title":"Сияние","duration":492.5,"channel":"Мир природы",
             "channel_id":"UC0000000000000000000002","thumbnail":"image","live_status":"was_live"}
            """;
        var item = YouTube.ParseSingleVideo(json, id);
        Check(item.Video is { Id: id, Duration: "8:12", Title: "Сияние", Thumbnail: "image" } &&
              item.Author == new Channel("UC0000000000000000000002", "Мир природы"), "Single video metadata and author identity");
        var minimal = YouTube.ParseSingleVideo("""{"id":"Single_0001","title":"  ","channel_id":"unknown"}""", id);
        Check(minimal.Video.Title == id && minimal.Author == null, "Single video with incomplete metadata");
        Reject<ArgumentException>(() => YouTube.WatchUrl(id + "&list=PLdemo"), "Single video requires a bare ID");
        foreach (var invalid in new[] { "{", "null", "[]", "{}", """{"id":"single_0001"}""",
                     """{"id":"Single_0001","entries":[]}""", """{"id":"Single_0001","_type":"playlist"}""" })
            Reject<InvalidDataException>(() => YouTube.ParseSingleVideo(invalid, id), "Reject invalid or unrelated metadata");
        foreach (var blocked in new[] { """{"id":"Single_0001","availability":"private"}""",
                     """{"id":"Single_0001","availability":"subscriber_only"}""",
                     """{"id":"Single_0001","title":"[Deleted video]"}""" })
            Reject<EngineException>(() => YouTube.ParseSingleVideo(blocked, id), "Single unavailable video");
        foreach (var live in new[] { """{"id":"Single_0001","is_live":true}""",
                     """{"id":"Single_0001","live_status":"is_upcoming"}""",
                     """{"id":"Single_0001","live_status":"post_live"}""" })
            Reject<InvalidOperationException>(() => YouTube.ParseSingleVideo(live, id), "Single video not ready yet");
    }

    static async Task CheckSingleDownloads(string root)
    {
        var fixture = Path.GetFullPath(Path.Combine(".work", "offline-engine", "yt-dlp.exe"));
        Check(string.Equals(YtDlp.Locate("yt-dlp.exe"), fixture, StringComparison.OrdinalIgnoreCase),
            "Single video uses only the offline test executable");
        const string id = "Single_0001";
        var directory = Path.Combine(root, "single");
        var settings = Path.Combine(directory, "settings.json");
        var original = Path.Combine(Path.GetPathRoot(root)!, "Видео");
        var target = Path.Combine(directory, "output");
        var db = new CatalogStore(directory);
        db.Initialize([]);
        db.Paused = true;
        CachePreviewCover(directory);
        new Preferences(null, null, original, Appearance.Original, false).Save(settings);
        MainWindow Open() => new(settings) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        var ui = Open();

        static async Task Until(Func<bool> ready, string message)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!ready())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException(message);
                await Task.Delay(30);
            }
        }

        void Submit(string url)
        {
            ui.ChannelInput.Text = url;
            if (ui.VideoOnly.IsVisible) Click(ui.VideoOnly);
            else Click(ui.AddButton);
        }

        async Task<SingleVideoWindow> Preview(string url)
        {
            Submit(url);
            await Until(() => ui.OwnedWindows.OfType<SingleVideoWindow>().Any(w => w.IsVisible), "Missing video preview");
            var dialog = ui.OwnedWindows.OfType<SingleVideoWindow>().Single();
            dialog.UpdateLayout();
            return dialog;
        }

        try
        {
            ui.Show();
            await WaitForIdle(ui);
            Check(ui.EngineLabel.Text.Contains("offline-test"), "Single video fixture started");
            foreach (var (key, message) in new[] { ("Single_0002", "ограничил доступ"),
                         ("Single_0003", "временно недоступен"), ("Single_0006", "Проверьте ссылку") })
            {
                Submit("youtu.be/" + key + "?si=ignore");
                await WaitForIdle(ui);
                Check(ui.Status.Text.Contains(message) && !ui.Status.Text.Contains(key) && ui.ChannelInput.Text == YouTube.WatchUrl(key) &&
                      ui.AddLabel.Text == "Повторить" && db.Jobs().Count == 0, "Single video failure allows retry without enqueuing " + key);
            }
            Click(ui.AddButton);
            await WaitForIdle(ui);
            Check(ui.AddLabel.Text == "Повторить" && ui.ChannelInput.Text == YouTube.WatchUrl("Single_0006")
                && ui.Status.Text.Contains("Проверьте ссылку") && db.Jobs().Count == 0, "Preview explicit retry keeps the same ID");
            Submit("youtu.be/Single_0004");
            await Until(() => ui.CancelButton.IsVisible, "Missing cancellation action");
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(ui), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            ui.RaiseEvent(escape);
            await Until(() => ui.ChannelInput.IsEnabled, "Metadata cancellation did not stop the process");
            Check(escape.Handled && ui.Status.Text.Contains("отменена") && db.Jobs().Count == 0, "Single metadata cancellation with Escape");

            var dialog = await Preview("youtu.be/Single_0001?list=PLdemo&index=7");
            await Until(() => dialog.Cover.Source != null, "Missing cached cover");
            Check(ui.ChannelInput.Text == YouTube.WatchUrl(id) && dialog.VideoTitle.Text == "Как устроено северное сияние" &&
                  dialog.Author.Text == "Мир природы" && dialog.Info.Text.Contains("8:12") &&
                  dialog.Info.Text.Contains("29.02.2024") && dialog.SelectedProfile.Id == "best" && dialog.AutoHint.IsVisible &&
                  dialog.Target.Text == Path.Combine(original, "Мир природы", "Без плейлиста", $"Как устроено северное сияние [{id}].<формат>"),
                  "Single video preview shows exactly one item, profile and destination");
            Check(dialog.AddChannel.IsChecked == false && dialog.FollowChannel.IsChecked == false &&
                !dialog.FollowChannel.IsEnabled && dialog.StateLabel.Text == "Не скачано", "Preview is opt-in by default");
            Snapshot(dialog, root, "single-video");
            CheckPreviewKeys(dialog);
            dialog.AddChannel.IsChecked = true;
            dialog.FollowChannel.IsChecked = true;
            dialog.AddChannel.IsChecked = false;
            Check(!dialog.FollowChannel.IsEnabled && dialog.FollowChannel.IsChecked == false, "Preview prevents accidental subscription");
            dialog.AddChannel.IsChecked = dialog.FollowChannel.IsChecked = true;
            dialog.Close();
            await Until(() => ui.Status.Text.Contains("отменено"), "Preview did not close");
            Check(db.Jobs().Count == 0 && db.Channels().Count == 0 && db.Watches().Count == 0,
                  "Single preview cancellation leaves no job, channel or watch");

            ui.LightChoice.IsChecked = true;
            dialog = await Preview(YouTube.WatchUrl("Single_0007"));
            Check(!IsDark(dialog) && dialog.VideoTitle.Text == "Single_0007" && dialog.Author.Text.Contains("не указан") &&
                !dialog.Info.IsVisible && !dialog.AddChannel.IsVisible && !dialog.FollowChannel.IsVisible &&
                dialog.Cover.Source == null && dialog.Confirm.IsEnabled, "Preview minimal metadata and light theme");
            dialog.Close();
            await Until(() => ui.IsEnabled && !ui.OwnedWindows.OfType<SingleVideoWindow>().Any(), "Minimal preview did not close");
            ui.SystemChoice.IsChecked = true;
            dialog = await Preview(YouTube.WatchUrl(id));
            ((FrameworkElement)dialog.Content).LayoutTransform = new ScaleTransform(1.5, 1.5);
            dialog.Width = 750;
            dialog.MaxHeight = 570;
            await Task.Delay(120);
            Snapshot(dialog, root, "single-scaled");
            Check(dialog.Body.ScrollableHeight > 0 && dialog.Confirm.IsVisible && dialog.RootFolder.ActualWidth >= 140 &&
                  dialog.Confirm.TranslatePoint(new Point(dialog.Confirm.ActualWidth, dialog.Confirm.ActualHeight), dialog).Y <= dialog.ActualHeight,
                  "Preview system theme and simulated 150 percent scale keep confirmation visible");
            dialog.Close();
            await Until(() => ui.IsEnabled && !ui.OwnedWindows.OfType<SingleVideoWindow>().Any(), "Scaled preview did not close");
            ui.DarkChoice.IsChecked = true;
            dialog = await Preview(YouTube.WatchUrl(id));
            dialog.Width = dialog.MinWidth;
            dialog.Profiles.SelectedItem = DownloadProfile.Defaults[1];
            await Task.Delay(80);
            Snapshot(dialog, root, "single-small");
            Check(IsDark(dialog) && dialog.Profiles.ActualWidth >= 150 && dialog.RootFolder.ActualWidth >= 160 &&
                  dialog.Target.Text.EndsWith("[Single_0001].mp4") && !dialog.AutoHint.IsVisible &&
                  dialog.Confirm.TranslatePoint(new Point(dialog.Confirm.ActualWidth, dialog.Confirm.ActualHeight),
                      dialog).X <= dialog.ActualWidth, "Single preview fits the smallest window");
            dialog.RootFolder.Text = "relative";
            await Until(() => dialog.Target.Text.Contains("полный путь"), "Invalid path did not block confirmation");
            Click(dialog.Confirm);
            Check(dialog.IsVisible && !dialog.Confirm.IsEnabled && dialog.Target.Text.Contains("полный путь") && db.Jobs().Count == 0,
                  "Single video rejects a relative folder");
            dialog.RootFolder.Text = target;
            await Until(() => dialog.Target.Text == Path.Combine(target, "Мир природы", "Без плейлиста",
                    $"Как устроено северное сияние [{id}].mp4") && dialog.Confirm.IsEnabled,
                  "Preview did not update after folder correction");
            Click(dialog.Confirm);
            await Until(() => ui.Transfers.IsVisible, "Queue did not open");
            var job = db.Jobs().Single();
            Check(job is { State: DownloadState.Queued, VideoId: id, Profile.Id: "hd", Playlist: null } &&
                  job.Root == target && job.Folder == Path.Combine(target, "Мир природы", "Без плейлиста") &&
                  Preferences.Load(settings).Folder == original && db.Profiles(ProfileScope.Global).Effective.Id == "best",
                  "Single video uses chosen folder and profile once");
            Submit("youtu.be/Single_0001");
            Check(ui.Transfers.Rows.SelectedItem is DownloadJob queued && queued.Id == job.Id &&
                  ui.ChannelInput.Text == "" && db.Jobs().Count == 1, "Single short link selects the queued item");
            CheckExistingCard(ui, job);
            Click(ui.Transfers.Pause);
            await Until(() => ui.Transfers.Rows.Items.Count == 0, "Fixture download did not finish");
            var done = db.Jobs().Single();
            Check(done.State == DownloadState.Completed && done.Bytes > 0 && File.Exists(done.FilePath) &&
                  db.Channels().Count == 0 && db.Watches().Count == 0 && !db.ContainsVideo(id),
                  "Single download completes without adding a channel, subscription or catalog video");
            ui.Close();

            db = new CatalogStore(directory);
            db.Initialize([]);
            ui = Open();
            ui.Show();
            await WaitForIdle(ui);
            Submit(YouTube.WatchUrl(id) + "&t=45");
            await Until(() => ui.Transfers.Rows.SelectedItem is DownloadJob, "Missing history selection");
            Check(ui.Transfers.HistoryTab.IsChecked == true && ui.Transfers.Rows.SelectedItem is DownloadJob saved &&
                  saved.Id == job.Id && saved.VideoId == id && saved.State == DownloadState.Completed &&
                  saved.FilePath == done.FilePath && saved.Profile?.Id == "hd" && db.Jobs().Count == 1 &&
                  db.Channels().Count == 0 && db.Watches().Count == 0, "Single full link reopens durable history after restart");
            CheckExistingCard(ui, done);

            var author = new Channel("UC0000000000000000000002", "Мир природы");
            var video = new Video(id, done.Title, 492, null, null, null, author.Name);
            db.SavePage(new Page(author, [video], false), default);
            Check(db.Enqueue([video], target, author, null).Skipped == 1, "Single download blocks duplicates from the catalog");
            db.Paused = true;
            dialog = await Preview("youtu.be/Single_0005");
            db.Enqueue([video with { Id = "Single_0005" }], target, author, null);
            dialog.RootFolder.Text = target;
            await Until(() => dialog.Confirm.IsEnabled, "Preview path validation failed");
            Click(dialog.Confirm);
            await Until(() => ui.Transfers.Rows.SelectedItem is DownloadJob { VideoId: "Single_0005" }, "Concurrent job not selected");
            Check(!dialog.Added && db.Jobs().Count == 2, "Single preview handles a concurrent enqueue");
            Click(ui.Transfers.Pause);
            await Until(() => ui.Transfers.Rows.SelectedItem is DownloadJob { NetworkAttempts: 1, NetworkDue: not null },
                  "Connection failure did not schedule a retry");
            Submit(YouTube.WatchUrl("Single_0005"));
            Check(ui.Transfers.Rows.SelectedItem is DownloadJob { State: DownloadState.Queued, NetworkAttempts: 1 } &&
                  db.Jobs().Count == 2, "Single video waiting for a network retry cannot be duplicated");
            ui.Transfers.Rows.UpdateLayout();
            Click(FindButton(ui.Transfers.Rows, "cancel")!);
            Submit("youtu.be/Single_0005");
            ui.Transfers.Rows.UpdateLayout();
            Check(ui.Transfers.Rows.SelectedItem is DownloadJob { State: DownloadState.Cancelled, Retryable: true } &&
                  FindButton(ui.Transfers.Rows, "retry")?.IsVisible == true && db.Jobs().Count == 2,
                  "Single cancelled download opens history with an explicit retry");

            ui.Close();
            directory = Path.Combine(root, "preview-opt-in");
            settings = Path.Combine(directory, "settings.json");
            db = new CatalogStore(directory);
            db.Initialize([]);
            db.Paused = true;
            new Preferences(null, null, Path.Combine(directory, "output"), Appearance.Original, false).Save(settings);
            ui = Open();
            ui.Show();
            await WaitForIdle(ui);
            dialog = await Preview("youtu.be/Single_0008");
            dialog.AddChannel.IsChecked = true;
            dialog.FollowChannel.IsChecked = true;
            Check(db.Jobs().Count == 0 && db.Watches().Count == 0 && db.Channels().Count == 0,
                "Preview opt-in actions wait for confirmation");
            Click(dialog.Confirm);
            await Until(() => ui.Transfers.IsVisible && !ui.IndexPanel.IsVisible, "Author indexing not complete");
            await ui.ChecksIdle.WaitAsync(TimeSpan.FromSeconds(15));
            Check(db.Jobs().Single() is { VideoId: "Single_0008", State: DownloadState.Queued } &&
                ui.Channels.Items.Count == 1 && db.Channels().Single().Name == "Мир природы" && db.IncompleteChannels().Count == 0 &&
                db.Watches().Single() is { Playlist: null, LastSuccess: not null } && db.UnreadCount() == 0,
                "Preview explicit opt-in adds one job, indexes the channel and baselines the subscription");
        }
        finally
        {
            foreach (var dialog in ui.OwnedWindows.OfType<SingleVideoWindow>().ToList()) dialog.Close();
            ui.Close();
        }
    }
}
