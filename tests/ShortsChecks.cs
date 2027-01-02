using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using YtDlpManager;

static partial class Program
{
    static readonly Channel ShortsOwner = new("UC0000000000000000000002", "Мир природы");

    static async Task CheckShorts(string root)
    {
        var path = Path.Combine(root, "shorts-store");
        var channel = ShortsOwner;
        var shorts = Playlist.Shorts(channel.Id);
        Check(shorts.Url.EndsWith("/" + channel.Id + "/shorts") && !channel.Url.Contains("shorts") &&
            YouTube.ParseLink("youtube.com/playlist?list=%3Ashorts") == null, "Shorts tab cannot collide with a public playlist ID");
        Reject<ArgumentException>(() => YouTube.TabUrl("wrong", false), "Shorts validates channel IDs");
        Reject<InvalidDataException>(() => YouTube.ParseChannelTab("""{"channel_id":"other","entries":[]}""", channel.Id, shorts),
            "Shorts rejects another channel");
        Reject<InvalidDataException>(() => YouTube.ParseChannelTab(
            """{"channel_id":"UC0000000000000000000002","webpage_url":"https://www.youtube.com/@example/videos","entries":[]}""", channel.Id, shorts),
            "Shorts rejects a fallback to regular videos");
        Reject<InvalidDataException>(() => YouTube.ParseChannelTab(
            """{"channel_id":"UC0000000000000000000002","entries":[{"id":"Short_00001"},{"id":"bad"}]}""", channel.Id, shorts),
            "Shorts rejects malformed partial lists");
        Check(Failures.Classify("Channel does not have a shorts tab", true) == Problem.NoShortsTab,
            "Shorts missing tab through a proxy uses a fixed diagnostic");

        var db = new CatalogStore(path);
        db.Initialize([channel]);
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        Video Clip(int n) => new($"Short_{n:00000}", $"Ролик {n}", 45, null, null, null, channel.Name) { AuthorId = channel.Id };
        var userList = new Playlist("Playlist123", "Shorts", null);
        db.SavePlaylists(channel.Id, [userList], default);
        long main = db.Follow(channel.Id, null, now);
        db.ConfigureWatch(main, 180, false, now);
        db.SetProfile(new(channel.Id, ""), "hd");
        db.SaveRule(main, new DownloadRule(true, path, new AutoSchedule(), ProfileId: "hd"));
        Watch WatchFor(long id) => db.Watches().Single(w => w.Id == id);
        db.ApplyCheck(WatchFor(main), new([Clip(1), Clip(2)], true, channel), now, default);
        var original = WatchFor(main);
        var state = db.State(channel.Id);
        Check(!db.TabLoaded(channel.Id, Playlist.ShortsId) && db.Watches().Count == 1, "Shorts are opt-in for existing installations");
        db.ReplaceVideos(channel, shorts, [], default);
        Check(db.TabLoaded(channel.Id, Playlist.ShortsId) && db.Search(channel.Id, shorts.Id, "", 10).Total == 0,
            "Shorts empty initial directory can be cached");
        db.ReplaceVideos(channel, shorts, [Clip(2), Clip(3), Clip(3)], default);
        Check(db.State(channel.Id) == state && db.Watches().Single() == original &&
            db.Search(channel.Id, null, "", 10).Rows.Select(v => v.Id).SequenceEqual([Clip(1).Id, Clip(2).Id]) &&
            db.Search(null, null, "", 10).Total == 3 && db.CollectionStats()[channel.Id].Total == 2,
            "Shorts preserves ordinary list, state, settings, counts and unique global catalog");
        db.SavePlaylists(channel.Id, [], default);
        db.SavePlaylists(channel.Id, [userList], default);
        db.ReplaceVideos(channel, null, [Clip(1), Clip(2)], default);
        db = new CatalogStore(path);
        db.Initialize([]);
        Check(db.Playlists(channel.Id).Single().Id == userList.Id && db.FindPlaylist(shorts.Id) == null &&
            db.TabLoaded(channel.Id, Playlist.ShortsId) && db.ShortsChannel(Clip(3).Id) == channel &&
            db.Search(channel.Id, shorts.Id, "", 10).Rows.Select(v => v.Id).SequenceEqual([Clip(2).Id, Clip(3).Id]),
            "Shorts survives directory refresh and restart without appearing among playlists");
        Reject<InvalidDataException>(() => db.ReplaceVideos(channel, shorts, [], default),
            "Shorts empty refresh keeps a nonempty catalog");
        Reject<OperationCanceledException>(() => db.ReplaceVideos(channel, shorts, [Clip(5)], new CancellationToken(true)),
            "Shorts cancelled refresh leaves the catalog unchanged");
        Check(db.Search(channel.Id, shorts.Id, "ролик", 1, offset: 1).Rows.Single().Id == Clip(3).Id,
            "Shorts search and pagination retain channel order");
        var file = Path.Combine(path, $"Ролик [{Clip(3).Id}].mp4");
        File.WriteAllText(file, "fixture");
        var preview = db.PreviewFolder(path, channel.Id, default);
        Check(preview.NewCount == 1 && db.Jobs().Count == 0 && db.Import(preview, new HashSet<string> { Clip(3).Id }, default) == 1 &&
            db.Search(channel.Id, shorts.Id, "", 5, hideSaved: true).Rows.Single().Id == Clip(2).Id,
            "Shorts bound folder import requires confirmation and supports hiding saved videos");

        var single = new SingleVideo(Clip(2), channel, shorts);
        Check(!db.PreviewStateFor(single).Followed && db.ConfirmVideo(single, path, DownloadProfile.Best, follow: true).Added &&
            !db.ConfirmVideo(new(Clip(2), channel), path, DownloadProfile.Best).Added,
            "Shorts opt-in is independent and a regular link cannot duplicate the queued ID");
        long watch = db.Watches().Single(w => w.Shorts).Id;
        Check(watch != main && db.Follow(channel.Id, shorts.Id, now) == watch && db.PreviewStateFor(single).Followed &&
            db.Jobs().Single(j => j.Active).Folder.EndsWith(Path.DirectorySeparatorChar + "Shorts"), "Shorts separate watch and destination");
        var scope = new ProfileScope(channel.Id, shorts.Id);
        Check(db.Profiles(scope).Effective.Id == "hd", "Shorts inherits the channel profile");
        db.SetProfile(scope, "small");
        db.SaveRule(watch, new DownloadRule(true, path, new AutoSchedule()));
        Reject<InvalidDataException>(() => db.ApplyCheck(WatchFor(watch), new([], true), now, default),
            "Shorts an empty first scan cannot arm notifications or downloads");
        Reject<InvalidDataException>(() => db.ApplyCheck(WatchFor(watch), new([Clip(3)], false), now, default),
            "Shorts partial baseline rejected");
        List<Video> clips = [Clip(2), Clip(3), Clip(4)];
        int alerts = 0;
        var monitor = new UpdateMonitor(db, (w, full, token) => Task.FromResult(new ScanResult(clips, true)), () => now);
        monitor.Alert += (n, _) => alerts += n;
        async Task Poll()
        {
            monitor.Schedule(force: true, only: watch);
            await monitor.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await Poll();
        Check(WatchFor(watch) is { LastSuccess: not null, Waiting: 0 } && alerts == 0 && db.UnreadCount() == 0 &&
            db.QueueCandidates(WatchFor(watch)) == 0 && db.Jobs().Count == 2, "Shorts initial synchronization is silent even with a rule");
        clips.Insert(0, Clip(5));
        await Poll();
        await Poll();
        Check(alerts == 1 && db.UnreadCount() == 1 && db.Search(null, null, "", 10, feed: true).Rows.Single().NewsSource!.Contains("Shorts") &&
            db.QueueCandidates(WatchFor(watch)) == 1 && db.Jobs().First() is { VideoId: "Short_00005", Playlist: "Shorts", Profile.Id: "small" },
            "Shorts later arrivals notify once and use the separate download rule");
        Check(WatchFor(main) == original && db.Profiles(new(channel.Id, "")).Effective.Id == "hd",
            "Shorts scheduling does not change ordinary preferences");
        var repeat = db.ApplyCheck(WatchFor(main), new([Clip(5), Clip(2), Clip(1)], true, channel), now, default);
        Check(repeat.Added == 0 && repeat.Alerts == 0 && db.QueueCandidates(WatchFor(main)) == 0,
            "Shorts duplicate in regular videos adds no alert, news item or download");
        db.Unfollow(watch);
        Check(db.Watches().Single().Id == main && db.Search(channel.Id, shorts.Id, "", 10).Total == 4,
            "Shorts unfollow retains cached list and ordinary subscription");
        db.Remove(channel.Id);
        Check(db.ShortsChannel(Clip(3).Id) == null && !db.TabLoaded(channel.Id, Playlist.ShortsId) && db.Jobs().Count == 3,
            "Shorts channel removal keeps history and deletes the tab");
    }

    static async Task CheckShortsWindows(string root)
    {
        var dir = Path.Combine(root, "shorts-ui");
        var prefs = Path.Combine(dir, "prefs.json");
        var db = new CatalogStore(dir);
        var channel = ShortsOwner;
        db.Initialize([channel]);
        db.SavePage(new(channel, [new("Single_0008", "Ледники", 49, null, null, null)], false), default);
        db.SavePlaylists(channel.Id, [], default);
        db.Paused = true;
        new Preferences(null, channel.Id, Path.Combine(dir, "output"), Appearance.Original, false).Save(prefs);
        var engine = new YtDlp();
        Check(await engine.VersionAsync(default) == "offline-test", "Shorts uses an offline metadata fixture");
        var first = await engine.ReadInitialPageAsync("@onlyshorts", default);
        Check(first is { Videos.Count: 0, HasMore: false } && first.Channel == channel,
            "Shorts-only channel can be added without seeding the regular tab");
        Reject<InvalidDataException>(() => db.SavePage(first, default), "Shorts-only response cannot erase existing regular videos");
        foreach (var (suffix, problem) in new[] { ("3", Problem.NoShortsTab), ("5", Problem.Incomplete) })
        {
            try
            {
                var missing = new Channel(channel.Id[..^1] + suffix, "Тест");
                await engine.ReadChannelTabAsync(missing, Playlist.Shorts(missing.Id), default);
                throw new Exception("Unavailable Shorts tab accepted");
            }
            catch (EngineException ex)
            {
                Check(ex.Problem == problem && !ex.Message.Contains("https"), "Shorts safe response " + problem);
            }
        }
        var empty = new Channel(channel.Id[..^1] + "4", "Тест");
        Check((await engine.ReadChannelTabAsync(empty, Playlist.Shorts(empty.Id), default)).Count == 0,
            "Shorts valid empty list distinguished from a missing tab");
        MainWindow Open() => new(prefs) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        var ui = Open();
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            Check(!db.TabLoaded(channel.Id, Playlist.ShortsId) && ui.Videos.Items.Count == 1 && ui.VideosTab.IsChecked == true,
                "Shorts not fetched on normal startup");
            ui.ChannelInput.Text = "https://m.youtube.com/shorts/Single_0005?feature=share";
            Click(ui.AddButton);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!ui.OwnedWindows.OfType<SingleVideoWindow>().Any(w => w.IsVisible))
                await Task.Delay(20, timeout.Token);
            var single = ui.OwnedWindows.OfType<SingleVideoWindow>().Single();
            Check(single.VideoId == "Single_0005" && single.FollowChannel.Content.ToString()!.Contains("Shorts") &&
                single.FollowChannel.IsChecked == false && single.Target.Text.Contains("Shorts") &&
                db.Jobs().Count == 0 && db.Watches().Count == 0, "Shorts uncached direct link previews exactly one item without opt-in");
            single.Close();
            ui.ChannelInput.Clear();
            Check(ui.VideosTab.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                FocusManager.GetFocusedElement(ui) == ui.ShortsTab, "Shorts tab follows Videos in keyboard order");
            Click(ui.ShortsTab);
            await WaitForIdle(ui);
            ui.UpdateLayout();
            Check(ui.ShortsTab.IsChecked == true && !ui.PlaylistBack.IsVisible && ui.Videos.Items.Count == 2 &&
                ui.ProfileScopeLabel.Text.Contains("Shorts") && db.Watches().Count == 0 && db.Jobs().Count == 0,
                "Shorts tab loads distinct public entries without subscribing");
            Snapshot(ui, root, "shorts-tab");
            Click(ui.FollowButton);
            await ui.ChecksIdle;
            Check(db.Watches().Single() is { Shorts: true, LastSuccess: not null } && !ui.UnreadBadge.IsVisible &&
                ui.FollowLabel.Text == "Отслеживается", "Shorts explicit opt-in uses the correct tab in the monitor");
            Click(ui.VideosTab);
            Check(ui.Videos.Items.Count == 1 && ui.FollowLabel.Text == "Отслеживать", "Shorts watch does not subscribe to regular videos");
            Click(ui.PlaylistsTab);
            Check(ui.PlaylistList.Items.Count == 0, "Shorts does not appear in the playlist directory");
            ui.Width = ui.MinWidth;
            ui.Height = ui.MinHeight;
            foreach (var choice in new[] { ui.SystemChoice, ui.LightChoice, ui.DarkChoice, ui.OriginalChoice })
            {
                choice.IsChecked = true;
                Click(ui.ShortsTab);
                ui.UpdateLayout();
                Check(ui.ShortsTab.IsVisible && ui.ShortsTab.Focusable && ui.SearchBox.ActualWidth > 120 &&
                    ui.PlaylistsTab.TranslatePoint(new Point(ui.PlaylistsTab.ActualWidth, 0), ui).X < ui.SearchBox.TranslatePoint(new(), ui).X,
                    "Shorts tab and search fit the compact view in " + choice.Tag);
                if (choice == ui.DarkChoice) Snapshot(ui, root, "shorts-compact");
            }
            ui.Width = 1140;
            ui.Height = 830;
            var body = (FrameworkElement)ui.Content;
            body.LayoutTransform = new ScaleTransform(1.25, 1.25);
            ui.UpdateLayout();
            Check(ui.SearchBox.ActualWidth > 120 && ui.ShortsTab.IsVisible && ui.FollowButton.IsVisible,
                "Shorts tab, search and opt-in fit at 125 percent scale");
            body.LayoutTransform = Transform.Identity;
            ui.ChannelInput.Text = "https://www.youtube.com/shorts/Short_00001?si=discard";
            OpenCard(ui, ui.AddButton, card => Check(card.VideoId == "Short_00001" && card.Target.Text.Contains("Shorts") &&
                !card.FollowChannel.IsVisible && card.ChannelHint.Text.Contains("уже отслеживаются"), "Shorts cached card recognizes its subscription"));
            ui.ChannelInput.Text = YouTube.WatchUrl("Short_00001");
            OpenCard(ui, ui.AddButton, card => Click(card.Confirm));
            Check(db.Jobs().Single() is { VideoId: "Short_00001", Playlist: "Shorts" }, "Shorts watch URL queues the cached clip once");
            ui.ChannelInput.Text = "https://youtu.be/Short_00001";
            Click(ui.AddButton);
            Check(ui.Transfers.IsVisible && db.Jobs().Count == 1, "Shorts alternate URL goes to the same queue entry");
            ui.Close();
            ui = Open();
            ui.Show();
            await WaitForIdle(ui);
            Click(ui.ShortsTab);
            Check(ui.Videos.Items.Count == 2 && ui.FollowLabel.Text == "Отслеживается" && ui.Status.Text.Contains("локального"),
                "Shorts cached tab and explicit tracking survive WPF restart");
        }
        finally
        {
            foreach (Window child in ui.OwnedWindows.Cast<Window>().ToArray()) child.Close();
            ui.Close();
        }
    }
}
