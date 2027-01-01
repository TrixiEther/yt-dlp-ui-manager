using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using YtDlpManager;

static partial class Program
{
    const string FormatId = "FmtTest_001";
    static SingleVideo FormatExample() => YouTube.ParseSingleVideo("""
        {"id":"FmtTest_001","title":"Тест форматов","formats":[
            null, 1, {}, {"format_id":"77","ext":"webm","vcodec":"vp9"},
            {"format_id":"18","ext":"mp4","width":640,"height":360,"fps":29.97,"vcodec":"avc1.42001E","acodec":"mp4a.40.2","filesize":3145728,"filesize_approx":4000000},
            {"format_id":"137","ext":"mp4","width":1920,"height":1080,"fps":60,"vcodec":"avc1.640028","acodec":"none","filesize_approx":20971520,"url":"https://example.invalid/stream"},
            {"format_id":"248","ext":"webm","height":1080,"fps":"unknown","vcodec":"vp9","acodec":"none","filesize":0},
            {"format_id":"140-1","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":128,"language":"ru","filesize":1048576},
            {"format_id":"251","ext":"webm","vcodec":"none","acodec":"opus","abr":160,"language":"en","filesize":-1},
            {"format_id":"sb1","ext":"mhtml","vcodec":"none","acodec":"none"},
            {"format_id":"37","ext":"mp4","vcodec":"avc1","acodec":"mp4a","has_drm":true},
            {"format_id":"22","ext":"mp4","vcodec":"avc1","acodec":"mp4a"},
            {"format_id":"22","ext":"mp4","vcodec":"avc1","acodec":"mp4a"},
            {"format_id":"18/best","ext":"mp4","vcodec":"avc1","acodec":"mp4a"}
        ]}
        """, FormatId);

    static void CheckFormats(string root)
    {
        var item = FormatExample();
        var tracks = item.Formats;
        var ready = tracks.Single(t => t.Video && t.Audio);
        var mp4 = tracks.Single(t => t.Id == "137");
        var webm = tracks.Single(t => t.Id == "248");
        var audio = tracks.Single(t => t.Id == "140-1");
        var opus = tracks.Single(t => t.Id == "251");
        Check(tracks.Count == 5 && ready.Id == "18" && mp4.Height == 1080 && mp4.Fps == 60 &&
            audio.Language == "ru" && audio.AudioRate == 128, "Formats ignore incomplete, duplicate, DRM and unsafe entries");
        Check(ready.Size == "3 МиБ" && mp4.Size == "≈ 20 МиБ" && webm.Size.Contains("неизвестен") && webm.Fps == null,
            "Formats distinguish exact, estimated and unknown sizes");
        Check(YouTube.ParseSingleVideo("""{"id":"FmtTest_001","formats":false}""", FormatId).Formats.Count == 0,
            "Formats missing list still allows profile mode");
        var pair = new StreamChoice(mp4, audio);
        var mixed = new StreamChoice(mp4, opus);
        Check(pair.Size == "≈ 21 МиБ" && mixed.Size.Contains("неизвестен") && pair.Container == "mp4" &&
            new StreamChoice(webm, opus).Container == "webm" && mixed.Container == "mkv" &&
            StreamChoice.Sounds(mp4, tracks).First() == audio && StreamChoice.Sounds(webm, tracks).First() == opus,
            "Formats prefer matching sound, use MKV for mixed streams and label totals");
        Check(pair.Available(tracks) && !pair.Available([mp4]) && !pair.Available([mp4, audio with { Language = "en" }]) &&
            !pair.Available([mp4 with { Height = 720 }, audio]) && pair.Available([mp4 with { Bytes = 1000 }, audio]),
            "Formats notice changes to audio language, video quality and removed IDs but ignore size estimates");
        var profile = DownloadProfile.Defaults[2] with { Rate = "2M", Flags = "--write-description" };
        var chosen = profile with { Streams = pair };
        var args = chosen.Arguments();
        Check(args.Count(a => a == "-f") == 1 && args[1] == "137+140-1" && args.Contains("--merge-output-format") &&
            !args.Contains("--remux-video") && args.Contains("2M") && args.Contains("--write-description") &&
            profile.Arguments()[1].Contains("height<=480"), "Formats override only profile quality and container");
        var combined = profile with { Streams = new(ready, null) };
        combined.CheckTools(false);
        Check(combined.Arguments()[1] == "18" && !combined.Arguments().Contains("--merge-output-format"),
            "Formats ready file works without FFmpeg");
        Reject<InvalidOperationException>(() => chosen.CheckTools(false), "Formats missing FFmpeg blocks separate streams");
        Reject<InvalidOperationException>(() => (combined with { Metadata = true }).CheckTools(false),
            "Formats do not silently drop embedding without FFmpeg");
        Reject<ArgumentException>(() => (chosen with { Flags = "--exec command" }).Arguments(), "Formats keep the flag allowlist");
        foreach (var id in new[] { "best", "all", "-o", "18/22", "18+251", "18,22", "18[ext=mp4]", "18\n" })
            Reject<ArgumentException>(() => (chosen with { Streams = new(mp4 with { Id = id }, audio) }).Arguments(),
                "Formats reject selector expressions in stored IDs");
        foreach (var bad in new StreamChoice[] { new(mp4, null), new(audio, null), new(ready, audio), new(webm, mp4) })
            Reject<ArgumentException>(() => (chosen with { Streams = bad }).Arguments(), "Formats reject invalid track combinations");
        var dir = Path.Combine(root, "format-jobs");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        db.SaveProfile(profile, ProfileScope.Global);
        Reject<ArgumentException>(() => db.SaveProfile(chosen, ProfileScope.Global), "Formats cannot be saved as a profile");
        var snapshot = chosen with { Streams = mixed };
        var preview = db.PreviewVideo(item, dir, snapshot);
        var stage = DownloadPaths.StreamFolder(preview);
        Check(stage != null && stage != DownloadPaths.StreamFolder(preview with { Profile = chosen }) &&
            DownloadPaths.StreamFolder(preview with { Profile = profile }) == null &&
            YtDlp.DownloadOptions(preview).Contains("temp:" + stage),
            "Formats do not resume partial files from another selection");
        string? StageFor(StreamChoice streams) =>
            DownloadPaths.StreamFolder(preview with { Profile = profile with { Streams = streams } });
        Check(stage != StageFor(mixed with { Audio = opus with { Language = "ru" } }) &&
            stage != StageFor(mixed with { Video = mp4 with { VideoCodec = "av01" } }),
            "Formats isolate partial files when the same IDs now mean a different track");
        Check(stage == StageFor(mixed with { Video = mp4 with { Bytes = 1000000 } }),
            "Formats changing size estimates do not interrupt a valid resume");
        Check(DownloadPaths.PreviewPath(preview).EndsWith(".mkv") && db.ConfirmVideo(item, dir, snapshot).Added &&
            !db.ConfirmVideo(item, dir, profile).Added, "Formats preview matches merged file and preserves the ID reservation");
        var reopened = new CatalogStore(dir);
        reopened.Initialize([]);
        var job = reopened.TakeNext()!;
        Check(job.Profile == snapshot && DownloadPaths.StreamFolder(job) == stage && reopened.Profiles(ProfileScope.Global).Effective == profile &&
            !JsonSerializer.Serialize(job.Profile).Contains("example.invalid") &&
            YtDlp.DownloadOptions(job).Contains("137+251") && job.ProfileLabel.Contains("137+251"),
            "Formats exact selection survives restart without storing media URLs or modifying the profile");
        reopened.Finish(job, DownloadState.Failed, error: Failures.Describe(Problem.Format));
        var failed = reopened.Jobs().Single();
        reopened.Retry(failed, overrideProfile: combined);
        Reject<InvalidOperationException>(() => reopened.Retry(failed, overrideProfile: profile), "Formats reselect cannot duplicate an ID");
        var retry = reopened.TakeNext()!;
        Check(retry.Folder == job.Folder && retry.Profile == combined && reopened.Jobs().Last().Profile == snapshot,
            "Formats reselect keeps folder and previous attempt");
        reopened.Finish(retry, DownloadState.Cancelled);
        reopened.Retry(reopened.Jobs().First());
        Check(reopened.TakeNext()!.Profile == combined, "Formats ordinary retry keeps exact streams");
    }

    static async Task CheckFormatWindows(string root)
    {
        var item = FormatExample();
        var profile = DownloadProfile.Defaults[2];
        foreach (var theme in Enum.GetValues<Appearance>())
        {
            var window = new FormatWindow(item.Video.Title, profile, theme, _ => Task.FromResult(item),
                theme != Appearance.Light, item.Formats) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
            try
            {
                window.Show();
                window.UpdateLayout();
                Check(window.Ready.IsChecked == true && window.Pictures.Items.Count == 1 && window.Apply.IsEnabled &&
                    window.Selection.Streams?.Selector == "18", "Formats ready file in " + theme);
                window.Separate.IsChecked = true;
                window.UpdateLayout();
                Check(window.Sounds.Items.Count == 2 && window.Selection.Streams?.Selector == "137+140-1" &&
                    window.Apply.IsEnabled == (theme != Appearance.Light), "Formats pair and FFmpeg availability in " + theme);
                if (theme == Appearance.Light)
                    Check(window.Result.Text.Contains("FFmpeg"), "Formats explain why a pair is disabled");
                if (theme == Appearance.Original)
                {
                    Snapshot(window, root, "format-pair");
                    window.Sounds.SelectedIndex = 1;
                    Check(window.Selection.OutputContainer == "mkv" && window.Result.Text.Contains("137+251"),
                        "Formats explicit mixed audio selection");
                    window.Pictures.SelectedIndex = 1;
                    Check(window.Selection.Streams?.Selector == "248+251" && window.Result.Text.Contains("WEBM"),
                        "Formats change preferred audio with video");
                    ((FrameworkElement)window.Content).LayoutTransform = new ScaleTransform(1.25, 1.25);
                    Snapshot(window, root, "format-scaled");
                    Check(window.Sounds.ActualHeight > 55 && window.Pictures.ActualHeight > 75 &&
                        window.Apply.TranslatePoint(new Point(window.Apply.ActualWidth, window.Apply.ActualHeight), window).Y <= window.ActualHeight,
                        "Formats scaled lists and confirmation fit");
                }
                window.Automatic.IsChecked = true;
                Check(window.Selection == profile && window.Apply.IsEnabled && window.Dismiss.IsCancel && window.Apply.IsDefault,
                    "Formats return to profile and support Enter and Escape");
            }
            finally { window.Close(); }
        }

        var stale = profile with { Streams = new(item.Formats.Single(t => t.Id == "18") with { Id = "999" }, null) };
        var changed = new FormatWindow(item.Video.Title, stale, Appearance.Dark,
            _ => Task.FromResult(item), true, retry: true) { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            changed.Show();
            Check(!changed.Apply.IsEnabled && changed.Pictures.SelectedIndex == -1 && changed.Result.Text.Contains("999"),
                "Formats missing previous selection requires a new choice");
            changed.Pictures.SelectedIndex = 0;
            Check(changed.Apply.IsEnabled && changed.Selection.Streams?.Selector == "18", "Formats accept explicit replacement");
        }
        finally { changed.Close(); }
        var empty = new FormatWindow(item.Video.Title, profile, Appearance.System,
            _ => Task.FromResult(item with { Formats = [] }), true, item.Formats)
            { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            empty.Show();
            Click(empty.Refresh);
            Check(empty.Empty.IsVisible && empty.Pictures.Items.Count == 0 && !empty.Apply.IsEnabled,
                "Formats refresh drops stale rows after incomplete metadata");
            empty.Automatic.IsChecked = true;
            Check(empty.Apply.IsEnabled && empty.Selection.Streams == null, "Formats missing list permits explicit profile fallback");
        }
        finally { empty.Close(); }
        var pending = new TaskCompletionSource<SingleVideo>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var slow = new FormatWindow(item.Video.Title, profile, Appearance.Dark,
            t => { token = t; return pending.Task.WaitAsync(t); }, true) { Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        slow.Show();
        slow.Close();
        Check(token.IsCancellationRequested, "Formats closing during a metadata request cancels it");

        var dir = Path.Combine(root, "formats-ui");
        var settings = Path.Combine(dir, "prefs.json");
        var output = Path.Combine(dir, "output");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        db.Paused = true;
        new Preferences(null, "*", output, Appearance.Dark, false).Save(settings);
        var ui = new MainWindow(settings) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        static async Task Wait(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!ready()) await Task.Delay(20, timeout.Token);
        }
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            Check(ui.EngineLabel.Text.Contains("offline-test"), "Formats use offline engine");
            var engine = new YtDlp();
            var missing = db.PreviewVideo(item, output, stale);
            try
            {
                await engine.DownloadAsync(missing, new Progress<Transfer>(), default);
                throw new Exception("Unavailable format started downloading");
            }
            catch (EngineException ex) when (ex.Problem == Problem.Format)
            {
                Check(!Directory.Exists(output), "Formats preflight rejects a missing stream before writing to disk");
            }
            ui.ChannelInput.Text = YouTube.WatchUrl(FormatId);
            Click(ui.AddButton);
            await Wait(() => ui.OwnedWindows.OfType<SingleVideoWindow>().Any(w => w.IsVisible));
            var card = ui.OwnedWindows.OfType<SingleVideoWindow>().Single();
            var choose = ui.Dispatcher.InvokeAsync(() => Click(card.Formats));
            await Wait(() => card.OwnedWindows.OfType<FormatWindow>().Any(w => w.Apply.IsEnabled));
            var picker = card.OwnedWindows.OfType<FormatWindow>().Single();
            Check(picker.Selection.Streams?.Selector == "22" && db.Jobs().Count == 0 && !Directory.Exists(output),
                "Formats list from simulated metadata does not download media");
            Click(picker.Apply);
            await choose;
            Check(card.Target.Text.EndsWith(".mp4") && card.FormatInfo.Text.Contains("22") &&
                !card.AutoHint.IsVisible && db.Jobs().Count == 0, "Formats choice previews the extension without enqueuing");
            Click(card.Confirm);
            await Wait(() => ui.Transfers.IsVisible);
            Check(db.Jobs().Single().Profile?.Streams?.Selector == "22", "Formats card confirms a one-off stream");
            Click(ui.Transfers.Pause);
            await Wait(() => db.Jobs().Single().State == DownloadState.Failed);
            var failed = db.Jobs().Single();
            Check(failed.Error?.Contains("Выбрать формат") == true && failed.NetworkAttempts == 0,
                "Formats unavailable at transfer time offer a new choice without automatic fallback");
            ui.Transfers.HistoryTab.IsChecked = true;
            Click(ui.Transfers.HistoryTab);
            ui.Transfers.Rows.UpdateLayout();
            var button = FindButton(ui.Transfers.Rows, "formats")!;
            Check(button.IsVisible, "Formats reselect offered in history");
            var replace = ui.Dispatcher.InvokeAsync(() => Click(button));
            await Wait(() => ui.OwnedWindows.OfType<FormatWindow>().Any(w => w.Apply.IsEnabled));
            var retry = ui.OwnedWindows.OfType<FormatWindow>().Single();
            retry.Pictures.SelectedIndex = 1;
            Click(retry.Apply);
            await replace;
            await Wait(() => db.Jobs().First().State == DownloadState.Completed);
            var completed = db.Jobs().First();
            Check(db.Jobs().Count == 2 && completed.Profile?.Streams?.Selector == "18" &&
                completed.Folder == failed.Folder && File.Exists(completed.FilePath) &&
                db.Profiles(ProfileScope.Global).Effective.Streams == null, "Formats replacement finishes with new ID and original folder");
        }
        finally
        {
            foreach (Window child in ui.OwnedWindows.Cast<Window>().ToArray()) child.Close();
            ui.Close();
        }
    }
}
