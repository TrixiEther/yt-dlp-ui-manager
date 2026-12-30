using System.IO;
using Microsoft.Data.Sqlite;
using YtDlpManager;

static class TrackingChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    static Video V(int id) => new(id.ToString("D11"), $"Выпуск {id}", 90, null, null, null);

    public static async Task Run(string root)
    {
        string path = Path.Combine(root, "tracking");
        var db = new CatalogStore(path);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Образование");
        var playlist = new Playlist("Playlist123", "Лекции", null);
        db.Initialize([channel]);
        db.SavePlaylists(channel.Id, [playlist], default);
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        long owner = db.Follow(channel.Id, null, now);
        long list = db.Follow(channel.Id, playlist.Id, now);
        Check(list == db.Follow(channel.Id, playlist.Id, now) && db.Watches().Count == 2, "Unique channel and playlist subscriptions");
        List<Video> publications = [V(1), V(2), V(3)];
        List<Video> contents = [V(1), V(4)];
        int calls = 0, announced = 0, balloons = 0;
        bool failure = false;
        bool lastFull = false;
        var runner = new UpdateMonitor(db, (watch, full, token) =>
        {
            calls++;
            if (watch.Playlist == null)
            {
                lastFull = full;
                return Task.FromResult(new ScanResult(publications, full, channel));
            }
            if (failure) throw new IOException("Сбой сети");
            return Task.FromResult(new ScanResult(contents, true));
        }, () => now);
        runner.Alert += (n, _) => { announced += n; balloons++; };
        async Task Tick(bool force = false, long? only = null)
        {
            runner.Schedule(force, only);
            await runner.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await Tick();
        Check(calls == 2 && db.UnreadCount() == 0 && lastFull && announced == 0 &&
            db.Watches().All(w => w.LastSuccess == now && w.NextCheck == now.AddHours(1)), "Silent full baseline and persistent hourly schedule");
        var restart = new CatalogStore(path);
        restart.Initialize([]);
        Check(restart.Watches().All(w => w.LastFull == now), "Last successful checks survive restart");
        await Tick();
        Check(calls == 2, "Do not repeat checks before due time");
        now = now.AddHours(4);
        publications = [V(5), V(1)];
        contents = [V(4), V(1) with { Title = "Новое название" }, V(5), V(6)];
        await Tick();
        await Tick();
        var feed = restart.Search(null, null, "", 30, true);
        Check(calls == 4 && !lastFull && feed.Total == 2 && balloons == 1 && announced == 2 &&
            feed.Rows.Single(v => v.Id == V(5).Id).NewsSource!.Contains(playlist.Title), "After sleep: playlist tail, one card per ID and one grouped notification");
        Check(restart.State(channel.Id).Complete && restart.Search(channel.Id, null, "", 20).Total == 4 &&
            restart.Overlaps(owner, [V(2)]) && !restart.Overlaps(owner, [V(9)]), "Incremental check retains older catalog entries");
        restart.MarkRead(V(5).Id);
        Check(restart.UnreadCount() == 1 && restart.Search(null, null, "выпуск", 10, true, true).Rows.Single().Id == V(6).Id,
            "Unread filter and search");
        string file = Path.Combine(path, $"Выпуск [{V(6).Id}].mp4");
        File.WriteAllText(file, "fixture");
        restart.Import(restart.PreviewFolder(path, null, default), new HashSet<string> { V(6).Id }, default);
        Check(restart.Search(null, null, "", 20, true, false, true).Total == 1, "Saved items hidden from feed");
        restart.MarkRead();
        contents = [V(1)];
        await Tick(true, list);
        contents = [V(6), V(5), V(4), V(1)];
        await Tick(true, list);
        Check(db.UnreadCount() == 0 && announced == 2, "Reorders, renames and reappearing IDs are silent");
        now = now.AddMinutes(2);
        failure = true;
        await Tick(true, list);
        var failed = db.Watches().Single(w => w.Id == list);
        Check(failed.LastSuccess == now.AddMinutes(-2) && failed.Failures == 1 && failed.Error != null &&
            failed.NextCheck == now.AddHours(2) && db.Search(channel.Id, playlist.Id, "", 20).Total == 4,
            "Network failure preserves catalog and backs off");
        failure = false;
        contents = [];
        await Tick(true, list);
        Check(db.Watches().Single(w => w.Id == list).Failures == 2 && db.Search(channel.Id, playlist.Id, "", 20).Total == 4,
            "Suspicious empty result does not erase playlist");
        db.ConfigureWatch(list, 15, false, now);
        contents = [V(1), V(7)];
        await Tick(true, list);
        Check(db.UnreadCount() == 1 && announced == 2 && db.Watches().Single(w => w.Id == list) is { Failures: 0, Error: null } ok
            && ok.NextCheck == now.AddMinutes(15), "Muted source still updates feed, clears error and uses custom interval");
        db.SavePlaylists(channel.Id, [], default);
        Check(db.Watches().Count == 2 && db.Playlists(channel.Id).Count == 1, "Incomplete playlist directory preserves subscription");
        var stale = db.Watches().Single(w => w.Id == list);
        db.Unfollow(list);
        long again = db.Follow(channel.Id, playlist.Id, now);
        try { db.ApplyCheck(stale, new([V(8)], true), now, default); throw new Exception("Stale response accepted"); }
        catch (OperationCanceledException) { }
        await Tick(false, again);
        Check(db.UnreadCount() == 1 && announced == 2, "Old requests cannot affect a new subscription");
        publications = [V(7), V(1)];
        await Tick(true, owner);
        Check(announced == 3 && db.UnreadCount() == 1, "Muted source cannot suppress another source's alert");
        now = now.AddDays(2);
        await Tick();
        Check(lastFull && db.Watches().All(w => w.LastFull == now), "Periodic full reconciliation");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new UpdateMonitor(db, async (watch, full, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new ScanResult([], false);
        }, () => now);
        slow.Schedule(true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await slow.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(db.Watches().All(w => w.Failures == 0), "Clean shutdown cancels running and pending checks");
        db.Remove(channel.Id);
        Check(db.Watches().Count == 0 && db.Search(null, null, "", 30, true).Total == 0 && db.UnreadCount() == 0,
            "Channel removal clears subscriptions and their feed entries");

        var old = Path.Combine(root, "previous-catalog");
        Directory.CreateDirectory(old);
        using (var sql = new SqliteConnection("Data Source=" + Path.Combine(old, "catalog.db")))
        {
            sql.Open();
            using var cmd = sql.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Channels(Id TEXT PRIMARY KEY,Name TEXT,Avatar TEXT);
                CREATE TABLE Videos(Id TEXT PRIMARY KEY);
                CREATE TABLE Downloads(Id INTEGER PRIMARY KEY,State TEXT);
                CREATE TABLE Playlists(Id TEXT,ChannelId TEXT,Title TEXT,Thumbnail TEXT);
                INSERT INTO Channels VALUES ('1','Сохранённый канал',NULL);
                PRAGMA user_version=3;
                """;
            cmd.ExecuteNonQuery();
        }
        var migrated = new CatalogStore(old);
        migrated.Initialize([]);
        Check(migrated.Channels().Single().Id == "1" && migrated.Watches().Count == 0 && migrated.UnreadCount() == 0,
            "Upgrade v3 to v4 keeps saved channels manual");
    }
}
