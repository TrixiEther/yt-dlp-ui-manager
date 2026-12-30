using Microsoft.Data.Sqlite;
using System.IO;
using System.Windows;
using System.Windows.Input;
using YtDlpManager;

static partial class Program
{
    internal const string RestoreV7 = """
        ALTER TABLE Videos DROP COLUMN Published;
        ALTER TABLE Videos DROP COLUMN AuthorId;
        ALTER TABLE Downloads DROP COLUMN Published;
        ALTER TABLE Downloads DROP COLUMN Author;
        ALTER TABLE Downloads DROP COLUMN Seconds;
        PRAGMA user_version=7;
        """;
    internal const string RestoreV6 = RestoreV7 + """
        DROP VIEW Channels;
        DROP INDEX DirectIdIndex;
        ALTER TABLE Sources DROP COLUMN DirectId;
        ALTER TABLE Sources DROP COLUMN OwnerId;
        ALTER TABLE Sources RENAME TO Channels;
        PRAGMA user_version=6;
        """;

    static async Task CheckPlaylistWindow(string root)
    {
        var fixture = Path.GetFullPath(Path.Combine(".work", "offline-engine", "yt-dlp.exe"));
        Check(string.Equals(YtDlp.Locate("yt-dlp.exe"), fixture, StringComparison.OrdinalIgnoreCase),
            "Direct playlist uses only the offline test executable");
        var directory = Path.Combine(root, "direct-ui");
        var settings = Path.Combine(directory, "settings.json");
        var db = new CatalogStore(directory);
        db.Initialize([]);
        db.Paused = true;
        new Preferences(null, null, Path.Combine(Path.GetPathRoot(root)!, "Видео"), Appearance.Original, false).Save(settings);
        MainWindow Open() => new(settings) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        var ui = Open();
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            ui.ChannelInput.Text = "youtu.be/Video_00001?list=PLmissing&index=22";
            Click(ui.WholePlaylist);
            await WaitForIdle(ui);
            Check(ui.ChannelInput.Text == YouTube.PlaylistUrl("PLmissing") && ui.Status.Text.Contains("Проверьте ссылку")
                && !ui.Status.Text.Contains("PLmissing") && db.Playlists(null).Count == 0,
                "Direct playlist failure leaves the canonical URL for retry");
            ui.ChannelInput.Text = "m.youtube.com/playlist?list=PLdirect&si=ignore";
            Check(!ui.DirectButton.IsVisible && ui.AddLabel.Text == "Открыть плейлист" && db.Channels().Count == 0,
                "Direct playlist input waits for confirmation");
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(ui.ChannelInput), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            ui.ChannelInput.RaiseEvent(enter);
            await WaitForIdle(ui);
            Snapshot(ui, root, "playlist-direct");
            Check(enter.Handled && ui.ChannelInput.Text == "" && ui.ChannelTitle.Text == "Путешествие к звёздам",
                "Direct playlist opens with Enter in an empty library");
            Check(ui.DirectOwner.Text.Contains("Мир науки") && ui.Videos.Items.Count == 2,
                "Direct playlist shows owner and available videos");
            Check(ui.DirectButton.IsVisible && !ui.ChannelTabs.IsVisible && !ui.CollectionButton.IsVisible &&
                ui.RemoveDirect.IsVisible && ui.AllVideosButton.IsEnabled && ui.FollowButton.IsVisible,
                "Direct playlist navigation and controls without channel actions");
            Check(db.Jobs().Count == 0 && db.Watches().Count == 0 && db.Channels().Count == 0,
                "Direct playlist opens without jobs, watches or channels");
            ui.Close();
            ui = Open();
            ui.Show();
            await WaitForIdle(ui);
            Check(ui.ChannelTitle.Text == "Путешествие к звёздам" && ui.Videos.Items.Count == 2 &&
                ui.Channels.Items.Count == 0, "Direct playlist selection and videos survive restart");
            ui.Width = ui.MinWidth;
            ui.Height = ui.MinHeight;
            ui.DarkChoice.IsChecked = true;
            Click(ui.PlaylistBack);
            await WaitForIdle(ui);
            Check(ui.PlaylistList.Items.Count == 1 && !ui.FollowButton.IsVisible && !ui.RefreshButton.IsVisible,
                "Direct playlist shelf and back navigation");
            Snapshot(ui, root, "playlist-list-small");
            ui.SearchBox.Text = "отсутствует";
            await Task.Delay(350);
            Check(ui.PlaylistList.Items.Count == 0, "Direct playlist search hides unrelated entries");
            ui.SearchBox.Text = "науки";
            await Task.Delay(350);
            Check(ui.PlaylistList.Items.Count == 1, "Direct playlist search includes the owner");
            ui.UpdateLayout();
            Click(FindButton(ui.PlaylistList)!);
            ui.LightChoice.IsChecked = true;
            await WaitForIdle(ui);
            Snapshot(ui, root, "playlist-direct-small");
            Check(ui.DirectOwner.ActualWidth > 80 && ui.RemoveDirect.ActualWidth > 90 && ui.Channels.ActualHeight > 50 &&
                ui.ChannelTitle.ActualWidth > 100 && ui.DownloadButton.IsEnabled && ui.VideoCount.ActualWidth > 30 &&
                ui.VideoCount.TranslatePoint(new Point(ui.VideoCount.ActualWidth, 0), ui.FollowButton).X < 0,
                "Direct playlist actions fit the smallest window");
            Click(ui.RefreshButton);
            await WaitForIdle(ui);
            Check(ui.Status.Text.Contains("сохранён") && ui.Videos.Items.Count == 2 && db.Playlists(null).Count == 1,
                "Direct playlist explicit refresh reuses the saved entry");
            Click(ui.AllVideosButton);
            ui.SystemChoice.IsChecked = true;
            ui.ChannelInput.Text = "youtu.be/Video_00001?list=PLdirect&index=2";
            Click(ui.WholePlaylist);
            Check(ui.Status.Text.Contains("локального") && ui.Videos.Items.Count == 2 &&
                db.Playlists(null).Count == 1 && ui.ChannelInput.Text == "", "Direct playlist mixed link reopens locally by ID");
            ui.Folder.Text = Path.Combine(directory, "output");
            ui.Videos.SelectAll();
            Click(ui.DownloadButton);
            Check(db.Jobs().Count == 2 && db.Jobs().All(j => j.Playlist == ui.ChannelTitle.Text &&
                j.Folder == Path.Combine(ui.Folder.Text, "Мир науки", ui.ChannelTitle.Text)) && db.Channels().Count == 0,
                "Direct playlist multi-select queues both authors under the playlist owner");
            Click(ui.FollowButton);
            await ui.ChecksIdle.WaitAsync(TimeSpan.FromSeconds(15));
            Check(db.Watches().Single() is { Source: PlaylistSource, LastSuccess: not null } &&
                db.UnreadCount() == 0 && db.Jobs().Count == 2 && db.Channels().Count == 0,
                "Direct playlist opt-in watch checks only the playlist");
            var partial = YouTube.ParseDirectPlaylist("""
                {"id":"PLpartial","title":"Полный список","entries":[{"id":"Video_00009","title":"До обрыва"}]}
                """, "PLpartial");
            ui.Close();
            db.SaveDirectPlaylist(partial, default);
            ui = Open();
            ui.Show();
            await WaitForIdle(ui);
            ui.ChannelInput.Text = YouTube.PlaylistUrl("PLpartial");
            Click(ui.AddButton);
            Click(ui.RefreshButton);
            await WaitForIdle(ui);
            Check(ui.Status.Text.Contains("неполный ответ") && ui.ChannelTitle.Text == "Полный список" &&
                ui.Videos.SelectedItem is Video { Id: "Video_00009" } && db.FindPlaylist("PLpartial")?.Playlist == partial.DirectPlaylist,
                "Direct playlist ignores truncated results even on successful process exit");
        }
        finally { ui.Close(); }
    }

    static void CheckDirectPlaylists(string root)
    {
        const string id = "PLdirect";
        const string json = """
            {"id":"PLdirect","_type":"playlist","title":"Океаны","channel":"Подборки","channel_id":"UC0000000000000000000002",
             "entries":[null,{"id":"Video_00002","title":"Волны","channel":"География"},
             {"id":"Video_00003","title":"[Private video]"},{"id":"Video_00004","title":"[Deleted video]"},
             {"id":"Video_00005","availability":"subscriber_only"},{"id":"Video_00006","availability":"private"},
             {"id":"Video_00001","title":"Приливы","uploader":"Физика"},{"id":"Video_00002","title":"Повтор"}]}
            """;
        var scan = YouTube.ParseDirectPlaylist(json, id);
        var list = scan.DirectPlaylist!;
        var source = list.Source!;
        Check(list is { Title: "Океаны", Count: 2 } && source is { Owner: "Подборки", OwnerId: "UC0000000000000000000002" }
            && scan.Videos is [{ Id: "Video_00002", Author: "География" }, { Id: "Video_00001", Author: "Физика" }],
            "Direct playlist preserves owner, author and order across gaps and duplicates");
        Reject<ArgumentException>(() => YouTube.PlaylistUrl("PLtest&index=1"), "Direct playlist accepts only an ID");
        foreach (var bad in new[] { "{", "null", "[]", "{}", json.Replace(id, "PLother"),
                     json.Replace("entries", "missing"), json.Replace("playlist", "video"),
                     """{"id":"PLdirect","title":"Список","entries":[null]}""" })
            Reject<InvalidDataException>(() => YouTube.ParseDirectPlaylist(bad, id), "Direct playlist rejects unusable metadata");
        Reject<EngineException>(() => YouTube.ParseDirectPlaylist("""{"id":"PLdirect","availability":"private"}""", id),
            "Direct playlist refuses private lists");

        var directory = Path.Combine(root, "direct-migration");
        var db = new CatalogStore(directory);
        var channel = new Channel("UC0000000000000000000001", "Физика");
        var known = scan.Videos[1];
        var other = known with { Id = "Video_00007", Title = "Свет" };
        var now = DateTimeOffset.UtcNow;
        var folder = new ChannelFolder(directory, true);
        var old = new Playlist("PLold", "Лекции", null);
        db.Initialize([channel]);
        db.ReplaceVideos(channel, null, [known, other], default);
        db.SavePlaylists(channel.Id, [old], default);
        db.ReplaceVideos(channel, old, [known], default);
        db.SetChannelFolder(channel.Id, folder);
        db.SetProfile(new(channel.Id, old.Id), "hd");
        var previous = db.Follow(channel.Id, old.Id, now);
        db.ApplyCheck(db.Watches().Single(), new([known], true), now, default);
        db.Enqueue([known, other], directory, channel, null);
        var file = Path.Combine(directory, $"Тест [{known.Id}].mp4");
        File.WriteAllText(file, "fixture");
        db.Finish(db.TakeNext()!, DownloadState.Completed, file);
        db.Paused = true;
        // These display fields did not exist in 0.9.0. Compare every original field.
        var history = db.Jobs().Select(j => j with { Author = null, Seconds = null, Published = null }).ToList();

        void Sql(string sql)
        {
            using var connection = new SqliteConnection("Data Source=" + Path.Combine(directory, "catalog.db"));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            if (command.ExecuteScalar() != null) throw new Exception("Unexpected foreign key error");
        }
        Sql(RestoreV6);
        SqliteConnection.ClearAllPools();
        db = new CatalogStore(directory);
        db.Initialize([]);
        Sql("PRAGMA foreign_key_check;");
        Check(db.Channels().Single() == channel && db.Playlists(channel.Id).Single().Count == 1
            && db.Search(channel.Id, old.Id, "", 10).Rows.Single().Id == known.Id
            && db.Jobs().SequenceEqual(history) && db.Paused && db.Watches().Single().Id == previous
            && db.Overlaps(previous, [known]) && db.Profiles(new(channel.Id, old.Id)).Effective.Id == "hd"
            && db.ChannelFolders()[channel.Id] == folder, "Direct playlist migration from 0.9.0 preserves catalog, queue, history, profile, folder and watch");
        db.SaveDirectPlaylist(scan, default);
        db.SaveDirectPlaylist(scan, default);
        db = new CatalogStore(directory);
        db.Initialize([]);
        Check(db.Playlists(null).Single() == list && db.FindPlaylist(id)?.Playlist == list &&
            db.Search(source.Id, id, "", 10).Rows.SequenceEqual(scan.Videos) &&
            db.Search(null, null, "", 10).Total == 3 && db.Channels().Count == 1 &&
            db.IncompleteChannels().Count == 0 && db.Watches().Count == 1 && db.CollectionStats().Count == 1,
            "Direct playlist reopens offline once without adding channels or subscriptions");
        Check(db.Search(source.Id, id, "", 10, hideSaved: true).Rows.Single().Id == scan.Videos[0].Id &&
            db.Enqueue(scan.Videos, directory, source, list) == (1, 1) &&
            db.Jobs().First().Folder == Path.Combine(directory, source.Name, list.Title) &&
            db.Enqueue(scan.Videos, directory, null, null) == (0, 2),
            "Direct playlist shares ID protection, history, filter and queue with known videos");
        var empty = YouTube.ParseDirectPlaylist("""{"id":"PLdirect","title":"Пустой","entries":[]}""", id);
        Reject<InvalidDataException>(() => db.SaveDirectPlaylist(empty, default), "Direct playlist rejects an empty refresh");
        Reject<InvalidDataException>(() => db.SaveDirectPlaylist(scan with { Complete = false }, default), "Direct playlist rejects a partial refresh");
        var changed = YouTube.ParseDirectPlaylist(json.Replace("Океаны", "Море").Replace("Video_00001", "Video_00008"), id);
        Reject<OperationCanceledException>(() => db.SaveDirectPlaylist(changed, new(true)), "Direct playlist cancellation rolls back metadata");
        Check(db.FindPlaylist(id)?.Playlist == list && db.Search(source.Id, id, "", 10).Rows.SequenceEqual(scan.Videos),
            "Direct playlist retains last successful title and videos on failure");
        var follow = db.Follow(source.Id, id, now);
        db.SetProfile(new(source.Id, id), "hd");
        db.SaveRule(follow, new DownloadRule(true, directory, new AutoSchedule()));
        Watch Current() => db.Watches().Single(w => w.Id == follow);
        var first = db.ApplyCheck(Current(), scan, now, default);
        Check(first.Baseline && first.Added == 0 && Current().Waiting == 0 && db.QueueCandidates(Current()) == 0 &&
            db.UnreadCount() == 0, "Direct playlist first check never queues or announces old videos");
        Reject<InvalidDataException>(() => db.ApplyCheck(Current(), empty, now, default), "Direct playlist subscription preserves old list on empty response");
        var delta = db.ApplyCheck(Current(), changed, now.AddHours(1), default);
        Check(delta is { Added: 1, Alerts: 1 } && db.QueueCandidates(Current()) == 1 &&
            db.Jobs().First() is { VideoId: "Video_00008", Playlist: "Море", Profile.Id: "hd" } &&
            db.Search(null, null, "", 10, feed: true).Rows.Single().Id == "Video_00008",
            "Direct playlist update refreshes metadata and queues only new IDs with its profile");
        db.SavePlaylists(channel.Id, [old, new Playlist(id, "Другая запись", null)], default);
        Check(db.FindPlaylist(id)?.Playlist.Source == source, "Direct playlist lookup stays stable when a channel lists it too");
        db.Remove(source.Id);
        Sql("PRAGMA foreign_key_check;");
        Check(db.Playlists(null).Count == 0 && db.Watches().Single().Id == previous && db.ContainsVideo(known.Id)
            && db.Jobs().Any(j => j.VideoId == known.Id && j.State == DownloadState.Completed) && File.Exists(file)
            && db.UnreadCount() == 0 && !db.ContainsVideo("Video_00008"), "Direct playlist removal keeps channel, history and files");
        db.SaveDirectPlaylist(empty, default);
        Check(db.Playlists(null).Single() is { Count: 0, Source.Owner: null } &&
            db.PreviewJob(known, directory, empty.DirectPlaylist!.Source, empty.DirectPlaylist).Folder ==
                Path.Combine(directory, "Плейлисты", "Пустой"), "Direct playlist without an owner has a separate folder");
    }
}
