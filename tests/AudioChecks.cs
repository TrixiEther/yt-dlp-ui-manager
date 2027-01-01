using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YtDlpManager;

static partial class Program
{
    static SingleVideo Lecture(int number) =>
        new(new Video($"Audio_{number:00000}", "Лекция", 900, null, null, null, "Тест"));

    static async Task CheckAudio(string root)
    {
        var video = JsonSerializer.Deserialize<DownloadProfile>(
            """{"Id":"hd","Name":"До 1080p","MaxHeight":1080,"Container":"mp4"}""")!;
        Check(video == DownloadProfile.Defaults[1] && !JsonSerializer.Serialize(video).Contains("AudioFormat") &&
            video.Arguments().Contains("--remux-video"), "Audio legacy profiles still download video");
        var source = video with { AudioFormat = "m4a", Subtitles = "both", AutoSubs = true, Rate = "2M", Flags = "-4" };
        var mp3 = source with { AudioFormat = "mp3" };
        var opus = source with { AudioFormat = "opus" };
        source.CheckTools(false);
        Check(source.Arguments().SequenceEqual(["-f", "ba[ext=m4a]", "--no-post-overwrites", "--limit-rate", "2M", "--force-ipv4"]),
            "Audio M4A uses a separate native track, no conversion, remux, height or subtitles");
        Check(mp3.Arguments().Contains("ba") && mp3.Arguments().Contains("192K") &&
            opus.Arguments().Contains("ba[acodec=opus]/ba") &&
            new[] { mp3, opus }.All(p => string.Join(" ", p.Arguments()).Contains("--extract-audio --audio-format " + p.AudioFormat)),
            "Audio MP3 and Opus require audio-only selectors and explicit outputs");
        Reject<InvalidOperationException>(() => mp3.CheckTools(false, true), "Audio conversion requires FFmpeg");
        Reject<InvalidOperationException>(() => opus.CheckTools(true, false), "Audio extraction requires FFprobe");
        Reject<InvalidOperationException>(() => (source with { Metadata = true }).CheckTools(false), "Audio metadata requires FFmpeg");
        Reject<ArgumentException>(() => (source with { AudioFormat = "wav" }).Arguments(), "Audio unknown output rejected");
        Reject<ArgumentException>(() => (source with { Flags = "--audio-format wav" }).Arguments(), "Audio cannot override format via flags");
        Reject<ArgumentException>(() => (source with { Streams = new(FormatExample().Formats.First(), null) }).Arguments(),
            "Audio and manual video choices are mutually exclusive");

        var dir = Path.Combine(root, "audio-db");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        db.SaveProfile(mp3, ProfileScope.Global);
        var item = Lecture(1);
        Check(db.ConfirmVideo(item, dir, opus).Added && db.Enqueue([item.Video], dir, null, null, video).Skipped == 1,
            "Audio queue reservation blocks a video in another source");
        db = new CatalogStore(dir);
        db.Initialize([]);
        var job = db.TakeNext()!;
        Check(db.Profiles(ProfileScope.Global).Effective == mp3 && job.Profile == opus &&
            job.ProfileLabel.Contains("OPUS") && DownloadPaths.PreviewPath(job).EndsWith(".opus"),
            "Audio saved profile and independent one-off choice survive restart");
        var staging = DownloadPaths.StreamFolder(job)!;
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "Лекция [Audio_00001].webm"), "intermediate");
        Check(staging != DownloadPaths.StreamFolder(job with { Profile = mp3 }) &&
            db.PreviewFolder(dir, null, default).Files.Count == 0 && DownloadPaths.FindExisting(job) == null,
            "Audio unfinished conversion is excluded from resume in another format and from imports");
        var old = Path.Combine(job.Folder, "Лекция [Audio_00001].mp4");
        File.WriteAllText(old, "original");
        int calls = 0;
        using var queue = new DownloadQueue(db, dir, (_, _, _) => { calls++; throw new Exception("Unexpected transfer"); });
        queue.Start();
        await queue.Idle;
        var failed = db.Jobs().Single();
        Check(failed.Retryable && failed.Error!.Contains("YouTube ID") && calls == 0 && File.ReadAllText(old) == "original",
            "Audio interrupted job does not overwrite or claim an existing video");
        db.Retry(failed);
        Check(db.Jobs().First().Profile == opus, "Audio retry keeps the original output");
        queue.Cancel(db.Jobs().First());
        db.Retry(db.Jobs().First(), overrideProfile: mp3);
        Check(db.Jobs().First().Profile == mp3 && db.Jobs().First().Folder == job.Folder,
            "Audio explicit retry changes only the new attempt");
        queue.Cancel(db.Jobs().First());
        var second = Lecture(2);
        var saved = Path.Combine(dir, "Лекция [Audio_00002].MP3");
        File.WriteAllText(saved, "original audio");
        db.ConfirmVideo(second, dir, video);
        queue.SetPaused(false);
        await queue.Idle;
        Check(db.Jobs().First().Error!.Contains("YouTube ID") && calls == 0 && File.ReadAllText(saved) == "original audio",
            "Audio on disk blocks a video even without history");
        var preview = db.PreviewFolder(dir, null, default);
        Check(db.Import(preview, new HashSet<string> { item.Video.Id, second.Video.Id }, default) == 2 &&
            !db.ConfirmVideo(item, dir, mp3).Added && !db.ConfirmVideo(second, dir, video).Added,
            "Audio and video imports protect both directions by ID");
        var imported = db.Jobs().Single(j => j.FilePath == saved);
        Check(imported.ProfileLabel.Contains("MP3") && imported.IsAudio, "Audio imported file format recognized");
        var wrong = Path.Combine(dir, "Лекция [Audio_00002].mp4");
        File.WriteAllText(wrong, "video");
        Reject<InvalidDataException>(() => db.Relink(imported, wrong), "Audio cannot be relinked to a video");
        File.Delete(saved);
        db.Retry(imported, replaceMissing: true);
        Check(db.Jobs().First().AudioFormat == "mp3", "Audio missing imported file keeps format on explicit replacement");

        var channel = new Channel("UC0000000000000000000002", "Тест");
        var rules = new CatalogStore(Path.Combine(root, "audio-rules"));
        rules.Initialize([channel]);
        var now = DateTimeOffset.UtcNow;
        long watch = rules.Follow(channel.Id, null, now);
        rules.SaveProfile(source, ProfileScope.Global);
        rules.SaveRule(watch, new DownloadRule(true, dir, new AutoSchedule(), ProfileId: source.Id));
        rules.ApplyCheck(rules.Watches().Single(), new ScanResult([item.Video], true), now, default);
        Check(rules.QueueCandidates(rules.Watches().Single()) == 0, "Audio rule skips old videos on first synchronization");
        rules.ApplyCheck(rules.Watches().Single(), new ScanResult([second.Video, item.Video], true), now, default);
        Check(rules.QueueCandidates(rules.Watches().Single()) == 1 && rules.Jobs().Single().Profile == source &&
            !rules.ConfirmVideo(second, dir, video).Added, "Audio scheduled job reserves ID and snapshots profile");
    }

    static async Task CheckAudioWindows(string root)
    {
        var dir = Path.Combine(root, "audio-ui");
        var output = Path.Combine(dir, "output");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        var item = Lecture(1);
        var source = DownloadProfile.Best with { AudioFormat = "m4a" };
        var engine = new YtDlp();
        Check(await engine.VersionAsync(default) == "offline-test", "Audio integration uses only local fixtures");
        using var images = new Thumbnails(dir, new ProxyStore(dir));
        foreach (var theme in Enum.GetValues<Appearance>())
        {
            var editor = new ProfileWindow(db, ProfileScope.Global, source, db.PreviewVideo(item, output, source),
                "Лекция", theme, false) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
            try
            {
                editor.Show();
                Check(editor.Audio.Format == "m4a" && !editor.VideoOptions.IsVisible && editor.Audio.Hint.Text.Contains("без конвертации"),
                    "Audio restore profile in " + theme);
                editor.Audio.Formats.SelectedIndex = 1;
                Check(editor.Audio.Hint.Text.Contains("FFmpeg") && editor.Audio.Hint.Text.Contains("FFprobe"), "Audio tools in " + theme);
                if (theme == Appearance.Original) Snapshot(editor, root, "audio-profile");
                editor.CommandTab.IsChecked = true;
                Check(editor.PreviewPath.Text.EndsWith(".mp3") && editor.CommandLine.Text.Contains("--extract-audio"),
                    "Audio editor command matches output in " + theme);
                editor.SettingsTab.IsChecked = true;
                editor.Audio.OnlyAudio.IsChecked = false;
                Check(editor.VideoOptions.IsVisible && !editor.Audio.Formats.IsVisible, "Audio return to video in " + theme);
            }
            finally { editor.Close(); }
        }

        var card = new SingleVideoWindow(db, item, output, DownloadProfile.Best, images, Appearance.Dark, engine: engine)
            { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        var edit = card.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                CheckPreviewKeys(card);
                Check(card.Browse.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                    FocusManager.GetFocusedElement(card) == card.Audio.OnlyAudio, "Audio mode reachable using Tab");
                card.Audio.OnlyAudio.IsChecked = true;
                card.UpdateLayout();
                Check(!card.Formats.IsVisible && card.Target.Text.EndsWith(".m4a") && card.Confirm.IsEnabled,
                    "Audio one-off preview hides manual video streams and shows final extension");
                Snapshot(card, root, "audio-once");
                ((FrameworkElement)card.Content).LayoutTransform = new ScaleTransform(1.25, 1.25);
                card.UpdateLayout();
                Check(card.Audio.Formats.ActualWidth > 100 && card.Confirm.IsVisible, "Audio scaled selector and confirmation");
                Click(card.Confirm);
            }
            finally { if (card.IsVisible) card.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        card.ShowDialog();
        await edit;
        Check(card.Added && db.Jobs().Single().Profile == source && db.Profiles(ProfileScope.Global).Effective == DownloadProfile.Best,
            "Audio one-off leaves the saved video profile unchanged");
        db.ConfirmVideo(Lecture(2), output, source);
        db.ConfirmVideo(Lecture(4), output, source);
        using var queue = new DownloadQueue(db, dir, engine.DownloadAsync);
        queue.Start();
        await queue.Idle;
        var history = db.Jobs();
        var completed = history.Single(j => j.VideoId == item.Video.Id);
        Check(completed.CanOpen && completed.FilePath == DownloadPaths.PreviewPath(db.PreviewVideo(item, output, source)) &&
            !db.ConfirmVideo(item, output, DownloadProfile.Best).Added, "Audio after_move path retained and duplicate video blocked");
        var open = MainWindow.SavedFileAction(completed, false);
        Check(open.FileName == completed.FilePath && open.UseShellExecute && MainWindow.SavedFileAction(completed, true)
            .Arguments.Contains(open.FileName), "Audio history opens or reveals the final file");
        var missing = history.Single(j => j.VideoId == Lecture(2).Video.Id);
        Check(missing.Retryable && missing.Error == Failures.Describe(Problem.AudioMissing) && missing.FilePath == null,
            "Audio missing native stream does not silently download video");
        Check(history.First().Retryable && history.First().FilePath == null && history.First().Error!.Contains("контейнер"),
            "Audio wrong final extension is not a success");
        var conversion = db.PreviewVideo(Lecture(3), output, source with { AudioFormat = "mp3" });
        try
        {
            // Exercise the process adapter even on CI machines without FFmpeg.
            await engine.RunAsync(YtDlp.DownloadOptions(conversion), null, default);
            throw new Exception("Expected conversion failure");
        }
        catch (EngineException ex)
        {
            Check(ex.Problem == Problem.AudioProcessing && !ex.Message.Contains("https") && !Failures.Temporary(ex.Problem),
                "Audio conversion failure has a safe, non-network diagnostic");
        }
        await CheckAudioRetry(root);
    }

    static async Task CheckAudioRetry(string root)
    {
        var dir = Path.Combine(root, "audio-retry");
        var settings = Path.Combine(dir, "prefs.json");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        var profile = DownloadProfile.Best with { AudioFormat = "mp3" };
        db.ConfirmVideo(Lecture(3), dir, profile);
        var failed = db.TakeNext()!;
        db.Finish(failed, DownloadState.Failed, error: Failures.Describe(Problem.AudioProcessing));
        db.Paused = true;
        new Preferences(null, "*", dir, Appearance.Light, false).Save(settings);
        var ui = new MainWindow(settings) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            EditProfile(ui, editor =>
            {
                editor.Audio.OnlyAudio.IsChecked = true;
                editor.Audio.Formats.SelectedIndex = 2;
                Click(editor.ApplyOnce);
            });
            Check(ui.ProfileSummary.Text.Contains("OPUS") && db.Profiles(ProfileScope.Global).Effective.AudioFormat == null,
                "Audio editor can apply just once");
            EditProfile(ui, editor =>
            {
                Click(editor.Duplicate);
                editor.ProfileName.Text = "Лекции";
                Click(editor.SaveProfile);
            });
            Check(db.Profiles(ProfileScope.Global).Effective.AudioFormat == "opus", "Audio editor saves a reusable profile");
            Click(ui.DownloadsButton);
            ui.Transfers.Rows.UpdateLayout();
            OpenCard(ui, FindButton(ui.Transfers.Rows, "formats")!, retry =>
            {
                Check(retry.Audio.Format == "mp3" && !retry.RootFolder.IsEnabled && !retry.AuthorActions.IsVisible,
                    "Audio history uses the failed job and keeps the original location");
                retry.Audio.Formats.SelectedIndex = 0;
                Check(retry.Confirm.IsEnabled && retry.Target.Text.EndsWith(".m4a"), "Audio retry with native M4A");
                Click(retry.Confirm);
            });
            Check(db.Jobs() is [{ AudioFormat: "m4a" } next, { AudioFormat: "mp3" }] && next.Folder == failed.Folder &&
                db.Profiles(ProfileScope.Global).Effective.AudioFormat == "opus", "Audio retry leaves history and saved profile unchanged");
            ui.ChannelInput.Text = YouTube.WatchUrl(failed.VideoId);
            Click(ui.AddButton);
            Check(ui.Transfers.Note.Text.Contains("YouTube ID") && db.Jobs().Count == 2,
                "Audio repeated link explains shared ID without creating a second job");
        }
        finally { ui.Close(); }
    }
}
