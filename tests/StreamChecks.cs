using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using YtDlpManager;

static partial class Program
{
    static async Task CheckStreams(string root)
    {
        var path = Path.Combine(root, "streams");
        var channel = ShortsOwner;
        var tab = Playlist.Streams(channel.Id);
        Check(tab.Url.EndsWith("/" + channel.Id + "/streams") &&
            YouTube.ParseLink("youtube.com/playlist?list=%3Astreams") == null, "Streams separate channel URL and reserved ID");
        const string prefix = """{"channel_id":"UC0000000000000000000002","entries":""";
        List<Video> Parse(string entries) => YouTube.ParseChannelTab(prefix + entries + "}", channel.Id, tab);
        Check(Parse("[]").Count == 0, "Streams valid empty response");
        Reject<InvalidDataException>(() => Parse("""[{"id":"invalid"}]"""), "Streams reject incomplete entries");
        Reject<InvalidDataException>(() => YouTube.ParseChannelTab(
            """{"channel_id":"UC0000000000000000000002","webpage_url":"https://www.youtube.com/@example/videos","entries":[]}""",
            channel.Id, tab), "Streams reject fallback to regular videos");
        var states = Parse("""
            [{"id":"Stream_0001","live_status":"is_upcoming"},{"id":"Stream_0002","is_live":true,"live_status":"was_live"},
             {"id":"Stream_0003","live_status":"post_live"},{"id":"Stream_0004","live_status":"was_live"},
             {"id":"Stream_0005"},{"id":"Stream_0006","live_status":"not_live"},{"id":"Stream_0007","live_status":"future"}]
            """);
        Check(states.Single(v => v.CanDownload).Id == "Stream_0004" && states.Take(4).Select(v => v.Detail).Distinct().Count() == 4 &&
              states.Where(v => !v.CanDownload).All(v => v.UnavailableReason != null), "Streams four states and unknown status fail closed");
        var unavailable = YouTube.ParseSingleVideo("""{"id":"Stream_0004","live_status":"was_live","formats":[]}""",
            "Stream_0004", includePending: true, expectStream: true);
        Check(!unavailable.Video.CanDownload, "Streams no media formats means recording is not confirmed");
        var noFormats = YouTube.ParseSingleVideo("""{"id":"Stream_0004","live_status":"was_live"}""",
            "Stream_0004", includePending: true, expectStream: true);
        Check(!noFormats.Video.CanDownload, "Streams missing formats in a full probe never confirm readiness");
        var upcoming = states[0] with { Author = channel.Name };
        Video Status(string status) => upcoming with { LiveStatus = status, Seconds = 520 };
        var ready = Status("was_live");
        var db = new CatalogStore(path);
        db.Initialize([channel]);
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var list = new Playlist("Playlist123", "Лекции", null);
        db.SavePlaylists(channel.Id, [list], default);
        long regularId = db.Follow(channel.Id, null, now);
        db.ConfigureWatch(regularId, 180, false, now);
        long shortsId = db.Follow(channel.Id, Playlist.ShortsId, now);
        Watch Get(long id) => db.Watches().Single(w => w.Id == id);
        var regular = Get(regularId);
        var shorts = Get(shortsId);
        db.ReplaceVideos(channel, tab, [upcoming, states[3]], default);
        db.SavePlaylists(channel.Id, [list], default);
        Check(db.Watches().Count == 2 && db.Playlists(channel.Id).Single().Id == list.Id && db.FindPlaylist(tab.Id) == null &&
            db.Search(channel.Id, null, "", 10).Total == 0, "Streams open without changing subscriptions, playlists or regular videos");
        Reject<InvalidDataException>(() => db.ReplaceVideos(channel, tab, [], default), "Streams empty refresh preserves the catalog");
        Reject<InvalidDataException>(() => db.ReplaceVideos(channel, Playlist.Streams("wrong"), states, default), "Streams cannot cross channels");
        var stale = upcoming with { LiveStatus = null };
        Check(db.Enqueue([stale], path, channel, list).Added == 0 &&
            db.EnqueueBatch([new(stale, channel, list)], path, DownloadProfile.Best) == 0,
            "Streams missing playlist status cannot bypass pending catalog state");
        Reject<InvalidOperationException>(() => db.ConfirmVideo(new(ready, channel, tab), path, DownloadProfile.Best),
            "Streams stale preview cannot bypass pending catalog state");
        var rejected = states.Where(v => !v.CanDownload).ToList();
        Check(db.Enqueue(rejected, path, channel, tab).Added == 0 &&
            db.EnqueueBatch(rejected.Select(v => new SingleVideo(v, channel, tab)), path, DownloadProfile.Best) == 0,
            "Streams no manual or batch job before readiness");
        Reject<InvalidOperationException>(() => db.ConfirmVideo(new(upcoming, channel, tab), path, DownloadProfile.Best),
            "Streams no direct confirmation before readiness");

        long liveId = db.Follow(channel.Id, tab.Id, now);
        long playlistId = db.Follow(channel.Id, list.Id, now);
        db.SetProfile(new(channel.Id, tab.Id), "hd");
        db.SaveRule(liveId, new DownloadRule(true, path, new AutoSchedule()));
        db.SaveRule(playlistId, new DownloadRule(true, path, new AutoSchedule()));
        Check(Get(liveId).Playlist == tab && Get(liveId).Name.Contains("Эфиры") && db.PreviewStateFor(new(ready, channel, tab)).Followed,
            "Streams distinct opt-in and playlist subscription");
        CheckResult Poll(long id, params Video[] videos) => db.ApplyCheck(Get(id), new(videos, true), now, default);
        Reject<InvalidDataException>(() => Poll(liveId), "Streams empty baseline rejected");
        Check(Poll(liveId, upcoming, states[3]).Baseline && Poll(playlistId, upcoming).Baseline &&
            db.UnreadCount() == 0 && db.QueueCandidates(Get(liveId)) == 0, "Streams first synchronization never downloads or alerts");
        foreach (var status in new[] { "is_live", "post_live" })
        {
            var next = Poll(liveId, Status(status), states[3]);
            var overlap = Poll(playlistId, upcoming with { LiveStatus = null });
            Check(next.Added == 0 && next.Alerts == 0 && overlap.Added == 0 && db.StreamStates(channel.Id)[upcoming.Id] == status &&
                db.Jobs().Count == 0 && Get(liveId).Waiting == 0, "Streams pending despite missing playlist status " + status);
        }

        db = new CatalogStore(path);
        db.Initialize([]);
        Check(db.TabLoaded(channel.Id, tab.Id) && db.StreamStates(channel.Id)[upcoming.Id] == "post_live" &&
            Get(regularId) == regular && Get(shortsId) == shorts && Get(liveId).LastSuccess != null,
            "Streams restart preserves independent settings and processing state");
        List<Video> incoming = [ready, states[3]];
        int probes = 0;
        await StreamRecordings.VerifyAsync(incoming, channel.Id, db.StreamStates(channel.Id), (id, ct) =>
        {
            probes++;
            return Task.FromResult(new SingleVideo(Status("post_live")));
        }, default);
        Check(probes == 1 && incoming[0].LiveStatus == "post_live" && Poll(liveId, incoming.ToArray()).Alerts == 0,
            "Streams verify a changed flat status without probing the whole archive");
        var archive = new List<Video> { ready, states[3], states[4] };
        var snapshot = archive.ToDictionary(v => v.Id, v => v.LiveStatus);
        await StreamRecordings.VerifyAsync(archive, channel.Id, snapshot,
            (_, _) => throw new Exception("Unexpected archive probe"), default);
        Check(!archive.Last().CanDownload, "Streams unknown archive status cannot silently become ready");
        db.UpdateStreamStatus(ready);
        var first = Poll(liveId, ready, states[3]);
        var duplicate = Poll(playlistId, ready);
        var again = Poll(liveId, ready, states[3]);
        Check(first is { Added: 1, Alerts: 1 } && duplicate is { Added: 0, Alerts: 0 } && again is { Added: 0, Alerts: 0 } &&
            db.UnreadCount() == 1 && db.Search(null, null, "", 10, feed: true).Rows.Single().NewsSource!.Contains("Лекции"),
            "Streams readiness creates one event across manual refresh, playlist and repeated checks");
        Check(db.QueueCandidates(Get(playlistId)) + db.QueueCandidates(Get(liveId)) == 1 &&
            db.Jobs().Single() is { VideoId: "Stream_0001", Playlist: "Лекции" } &&
            !db.ConfirmVideo(new(ready, channel, tab), path, DownloadProfile.Best).Added,
            "Streams one automatic job with playlist priority and no direct duplicate");
        var nextReady = states[3] with { Id = "Stream_0008" };
        Check(Poll(liveId, nextReady, ready, states[3]).Alerts == 1 && db.QueueCandidates(Get(liveId)) == 1 &&
            db.Jobs().First() is { Playlist: "Эфиры", Profile.Id: "hd" }, "Streams new recording uses its own rule, profile and folder");
        db.Unfollow(liveId);
        Check(Get(regularId) == regular && Get(shortsId) == shorts && db.StreamStates(channel.Id).Count == 3,
            "Streams unsubscribe keeps recordings and other watches");
    }

    static async Task CheckStreamWindows(string root)
    {
        var path = Path.Combine(root, "streams-ui");
        var prefs = Path.Combine(path, "prefs.json");
        var db = new CatalogStore(path);
        var channel = ShortsOwner;
        db.Initialize([channel]);
        db.SavePage(new(channel, [new("Single_0008", "Ледники", 49, null, null, null)], false), default);
        db.SavePlaylists(channel.Id, [], default);
        db.Paused = true;
        new Preferences(null, channel.Id, Path.Combine(path, "output"), Appearance.Original, false).Save(prefs);
        var engine = new YtDlp();
        Check(await engine.VersionAsync(default) == "offline-test", "Streams isolated metadata fixture");
        var only = await engine.ReadInitialPageAsync("@onlystreams", default);
        Check(only.Channel == channel && only.Videos.Count == 0, "Streams-only channel keeps its videos tab empty");
        var missing = new Channel(channel.Id[..^1] + "3", "Тест");
        try
        {
            await engine.ReadChannelTabAsync(missing, Playlist.Streams(missing.Id), default);
            throw new Exception("Missing streams tab accepted");
        }
        catch (EngineException ex)
        {
            Check(ex.Problem == Problem.NoStreamsTab && !ex.Message.Contains("https"), "Streams missing tab has a safe diagnostic");
        }
        MainWindow Open() => new(prefs) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        var ui = Open();
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            Check(!db.TabLoaded(channel.Id, Playlist.StreamsId) && ui.Videos.Items.Count == 1, "Streams never fetched on startup");
            const string link = "https://www.youtube.com/live/Stream_000";
            foreach (var (n, hint) in new[] { (1, "Запланировано"), (2, "Сейчас в эфире"), (3, "обработка") })
            {
                ui.ChannelInput.Text = link + n + "?si=discard";
                Click(ui.AddButton);
                await WaitForIdle(ui);
                Check(ui.LinkHint.Text.Contains(hint) && ui.AddLabel.Text == "Обновить" && ui.ChannelInput.Text == link + n &&
                    !ui.OwnedWindows.OfType<SingleVideoWindow>().Any() && db.Jobs().Count == 0 && db.Watches().Count == 0,
                    "Streams link explains state, allows refresh and never queues " + n);
            }
            var batch = await BatchLinks.CheckAsync(BatchLine.Parse(link + "2\n" + link + "4"), engine, db, new Progress<int>(), default);
            Check(!batch.First().Available && batch.First().Status.Contains("Сейчас в эфире") && batch.Last().Available &&
                db.Jobs().Count == 0, "Streams batch separates ready and active links without side effects");
            ui.ChannelInput.Clear();
            Check(ui.ShortsTab.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                FocusManager.GetFocusedElement(ui) == ui.StreamsTab, "Streams tab in keyboard order");
            Click(ui.StreamsTab);
            await WaitForIdle(ui);
            ui.UpdateLayout();
            Check(ui.StreamsTab.IsChecked == true && !ui.PlaylistBack.IsVisible && ui.Videos.Items.Count == 4 &&
                ui.Videos.Items.Cast<Video>().Select(v => v.LiveStatus).SequenceEqual(["is_upcoming","is_live","post_live","was_live"]) &&
                ui.ProfileScopeLabel.Text.Contains("эфиров") && db.Watches().Count == 0, "Streams tab shows all four states without opt-in");
            ui.Videos.SelectedIndex = 0;
            var button = FindButton(ui.Videos, "check-stream")!;
            Check(!ui.DownloadButton.IsEnabled && button.IsVisible, "Streams blocked row offers metadata refresh");
            Click(button);
            await WaitForIdle(ui);
            Check(ui.Status.Text.Contains("ещё не начался") && db.Jobs().Count == 0, "Streams update single row without download");
            Snapshot(ui, root, "streams-tab");
            ui.Width = ui.MinWidth;
            ui.Height = ui.MinHeight;
            foreach (var choice in new[] { ui.SystemChoice, ui.LightChoice, ui.DarkChoice, ui.OriginalChoice })
            {
                choice.IsChecked = true;
                ui.UpdateLayout();
                var refresh = FindButton(ui.Videos, "check-stream")!;
                var browser = FindButton(ui.Videos, "watch")!;
                Check(refresh.TranslatePoint(new Point(refresh.ActualWidth, 0), ui).X <= browser.TranslatePoint(new(), ui).X &&
                    ui.StreamsTab.IsVisible && ui.SearchBox.ActualWidth > 120 && ui.FollowButton.IsVisible &&
                    ui.PlaylistsTab.TranslatePoint(new Point(ui.PlaylistsTab.ActualWidth, 0), ui).X < ui.SearchBox.TranslatePoint(new(), ui).X,
                    "Streams compact layout " + choice.Tag);
            }
            Snapshot(ui, root, "streams-compact");
            ui.Width = 1140;
            ui.Height = 830;
            var body = (FrameworkElement)ui.Content;
            body.LayoutTransform = new ScaleTransform(1.25, 1.25);
            ui.UpdateLayout();
            Check(ui.SearchBox.ActualWidth > 120 && ui.StreamsTab.IsVisible && ui.FollowButton.IsVisible, "Streams layout at 125 percent scale");
            body.LayoutTransform = Transform.Identity;
            Click(ui.FollowButton);
            await ui.ChecksIdle;
            Check(db.Watches().Single() is { Playlist.IsStreams: true, LastSuccess: not null } &&
                db.UnreadCount() == 0 && db.Jobs().Count == 0, "Streams explicit follow, silent initial scan");
            Click(ui.RefreshButton);
            await ui.ChecksIdle;
            Check(db.UnreadCount() == 0 && db.Jobs().Count == 0, "Streams unchanged refresh remains silent");
            ui.ChannelInput.Text = link + "4";
            Click(ui.AddButton);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!ui.OwnedWindows.OfType<SingleVideoWindow>().Any(w => w.IsVisible))
                await Task.Delay(20, timeout.Token);
            var card = ui.OwnedWindows.OfType<SingleVideoWindow>().Single();
            Check(card.Confirm.IsEnabled && card.Info.Text.Contains("Запись готова") &&
                card.Target.Text.Contains("Эфиры") && card.ChannelHint.Text.Contains("уже отслеживаются"),
                "Streams direct link to ready recording opens preview with watch state");
            Click(card.Confirm);
            while (!ui.Transfers.IsVisible) await Task.Delay(20, timeout.Token);
            ui.ChannelInput.Text = YouTube.WatchUrl("Stream_0004");
            Click(ui.AddButton);
            Check(ui.Transfers.IsVisible && db.Jobs().Single() is { VideoId: "Stream_0004", Playlist: "Эфиры" },
                "Streams watch URL selects the same queued recording");
            Click(ui.Transfers.Pause);
            while (db.Jobs().Single().Active) await Task.Delay(30, timeout.Token);
            var done = db.Jobs().Single();
            Check(done.State == DownloadState.Completed && File.Exists(done.FilePath), "Streams simulated file and completed history");
            ui.Close();
            ui = Open();
            ui.Show();
            await WaitForIdle(ui);
            Click(ui.StreamsTab);
            Check(ui.Videos.Items.Count == 4 && ui.Status.Text.Contains("локального") && ui.FollowLabel.Text == "Отслеживается",
                "Streams restores cached list and watch after restart");
        }
        finally
        {
            foreach (Window child in ui.OwnedWindows.Cast<Window>().ToArray()) child.Close();
            ui.Close();
        }
    }
}
