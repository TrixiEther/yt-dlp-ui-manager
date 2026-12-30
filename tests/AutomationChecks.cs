using System.IO;
using Microsoft.Data.Sqlite;
using YtDlpManager;

static class AutomationChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    static Video V(int number) => new(number.ToString("D11"), $"УРОК {number}", 600, null, null, null);

    public static async Task Run(string root)
    {
        string path = Path.Combine(root, "rules");
        var db = new CatalogStore(path);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Канал уроков");
        var playlist = new Playlist("Playlist123", "Лекции", null);
        db.Initialize([channel]);
        db.SavePlaylists(channel.Id, [playlist], default);
        DateTimeOffset friday = new(2026, 1, 2, 23, 0, 0, TimeSpan.FromHours(3));
        var night = new AutoSchedule(new(23, 0), new(7, 0), 16);
        Check(night.Allows(friday) && !night.Allows(friday.AddMinutes(-1)) && night.Allows(friday.AddHours(7.99))
            && !night.Allows(friday.AddHours(8)) && !night.Allows(friday.AddDays(1)), "Friday night includes early Saturday, end exclusive");
        Check(new AutoSchedule(Days: 16).Allows(friday) && !new AutoSchedule(Days: 16).Allows(friday.AddDays(-1))
            && new AutoSchedule(new(12, 0), new(13, 0)).Allows(friday.AddHours(-11)), "Selected weekdays and daytime windows");
        Check(AutoSchedule.ParseTime("7:05") == new TimeOnly(7, 5), "Parse 24-hour time");
        var rule = new DownloadRule(true, path, night, "всё, урок", "клип, трейлер", 5, 10);
        Check(rule.Matches(V(1)) && rule.Matches(V(2) with { Title = "Все о космосе", Seconds = 300 })
            && !rule.Matches(V(1) with { Seconds = 299 }) && !rule.Matches(V(1) with { Seconds = 601 })
            && !rule.Matches(V(1) with { Seconds = null }) && !rule.Matches(V(1) with { Title = "Трейлер урока" })
            && !rule.Matches(V(1) with { Title = "Разговор" }) && !rule.Matches(V(1) with { LiveStatus = "is_live" })
            && new DownloadRule(true, path, night).Matches(V(9) with { Seconds = null }), "Title inclusion, exclusions, duration boundaries, unknowns and live streams");
        long owner = db.Follow(channel.Id, null, friday);
        long list = db.Follow(channel.Id, playlist.Id, friday);
        // Recreate a pre-automation catalog, with existing subscriptions and a manual job.
        db.Enqueue([V(1)], path, channel, null);
        using (var sql = new SqliteConnection("Data Source=" + Path.Combine(path, "catalog.db")))
        {
            sql.Open();
            using var cmd = sql.CreateCommand();
            cmd.CommandText = Program.RestoreV6 + """
                DROP TABLE NetworkRetry;
                DROP INDEX QueuedDownloads;
                DROP INDEX FeedUnread;
                DROP TRIGGER StopAuto;
                DROP TABLE AutoPending;
                DROP TABLE AutoJobs;
                ALTER TABLE Watches DROP COLUMN RuleJson;
                PRAGMA user_version=4;
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools(); // Open the downgraded fixture with a fresh schema cache.
        db.Initialize([]);
        Check(db.Watches().All(w => !w.Automatic) && db.Jobs().Single() is { Schedule: null, Active: true }, "v4 migration preserves subscriptions and manual queue, defaults off");
        db.SaveRule(owner, rule);
        db.SaveRule(list, rule with { ProfileId = "hd" });
        db.ConfigureWatch(list, 60, false, friday);
        void Scan(long id, params Video[] videos) =>
            db.ApplyCheck(db.Watches().Single(w => w.Id == id), new ScanResult(videos, true), friday, default);
        int Admit() => db.Watches().Sum(db.QueueCandidates);
        Scan(owner, V(2));
        Scan(list, V(3));
        Check(Admit() == 0, "No automatic downloads for the baseline");
        Scan(owner, V(4), V(2), V(1), V(5) with { Seconds = 90 });
        Scan(list, V(3), V(4));
        db = new CatalogStore(path);
        db.Initialize([]);
        Check(Admit() == 1 && db.Jobs().First() is { Profile.Id: "hd", Playlist: "Лекции" } auto
            && auto.AutoWatchId == list && auto.Schedule == night && auto.Folder.EndsWith(playlist.Title)
            && Admit() == 0, "Persistent pending list, playlist priority, profile, manual duplicate suppression");
        Scan(list, V(4), V(3));
        Check(Admit() == 0 && db.Watches().All(w => w.Waiting == 0), "Reordered videos do not queue again");
        try { db.DeleteProfile("hd"); throw new Exception("Deleted a profile in use"); }
        catch (InvalidOperationException) { Check(true, "Active rule protects explicitly selected profile"); }
        Check(DiskSpace.Available(Path.Combine(path, "missing", "folder")) is > 0
            && DiskSpace.BlockReason(null, 5, true) != null && DiskSpace.BlockReason(5 * AutoSchedule.GiB, 5, false) != null,
            "Windows destination probe handles new folders and missing disks");
        long? space = 3 * AutoSchedule.GiB;
        DateTimeOffset now = friday.AddMinutes(-10);
        List<string> calls = [];
        async Task<string> Download(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
        {
            calls.Add(job.VideoId);
            Directory.CreateDirectory(job.Folder);
            var file = Path.Combine(job.Folder, $"Тест [{job.VideoId}].mp4");
            await File.WriteAllTextAsync(file, "fixture", token);
            return file;
        }
        using (var queue = new DownloadQueue(db, path, Download, () => now, _ => space))
        {
            queue.Start();
            await queue.Idle;
            Check(calls.SequenceEqual([V(1).Id]) && db.Jobs().First().Active, "Daytime manual transfer bypasses the night schedule");
            now = friday;
            queue.Wake();
            await queue.Idle;
            var waiting = db.Jobs().First();
            Check(waiting.State == DownloadState.Queued && waiting.RetryAt == now.AddMinutes(5) && calls.Count == 1,
                "Low space defers only the automatic job");
            db.Enqueue([V(6)], path, channel, null);
            queue.Wake();
            await queue.Idle;
            Check(calls.Count == 2 && calls.Last() == V(6).Id, "A waiting disk never blocks manual work");
            space = null;
            now = now.AddMinutes(6);
            queue.Wake();
            await queue.Idle;
            Check(db.Jobs().Single(j => j.Active).RetryAt == now.AddMinutes(5), "Unavailable disk preserves waiting job");
            space = 20 * AutoSchedule.GiB;
            now = now.AddHours(9);
            queue.Wake();
            await queue.Idle;
            Check(calls.Count == 2, "Wake after the deadline waits for the next window");
            now = friday.AddDays(7);
            queue.Wake();
            await queue.Idle;
            queue.Wake();
            await queue.Idle;
            Check(calls.Count == 3 && calls.Last() == V(4).Id && db.Jobs().All(j => j.CanOpen), "Runs once when both schedule and reserve allow");
            int probes = 0;
            try
            {
                await DiskSpace.GuardAsync(waiting, async token =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), token);
                    return "unexpected";
                }, _ => ++probes == 1 ? space : 0, TimeSpan.FromMilliseconds(20), default);
                throw new Exception("Transfer ran through low space");
            }
            catch (DiskWaitException) { Check(probes == 2, "Low disk space during transfer cancels the worker"); }
        }

        Scan(list, V(4), V(7));
        Check(Admit() == 1, "Next playlist item scheduled");
        db.SaveRule(list, rule with { Schedule = new AutoSchedule(ReserveGiB: 10) });
        Check(db.Jobs().First() is { Schedule.Start: null, Schedule.ReserveGiB: 10, Profile.Id: "hd" },
            "Editing a scheduled job preserves the profile snapshot and updates disk limits");
        db.Unfollow(list);
        Check(db.Jobs().First().State == DownloadState.Cancelled && db.Jobs().Count(j => j.CanOpen) == 3,
            "Unfollow cancels waiting automatic jobs without affecting history");
        Scan(owner, Enumerable.Range(10, CatalogStore.AutoLimit + 2).Select(V).ToArray());
        Check(Admit() == CatalogStore.AutoLimit && db.Watches().Single().Waiting == 2 && Admit() == 0,
            "Per-rule cap preserves overflow");
        db.Finish(db.Jobs().First(), DownloadState.Cancelled);
        Check(Admit() == 1 && db.Watches().Single().Waiting == 1, "Free slots refill without duplicating cancelled jobs");
        var running = db.TakeNext(friday)!;
        db.SaveRule(owner, rule with { Enabled = false });
        Check(db.Watches().Single().Waiting == 0 && db.Jobs().Single(j => j.Active).State == DownloadState.Running,
            "Disabling a rule clears queued work without interrupting an active transfer");
        db.Finish(running, DownloadState.Queued);
        Scan(owner, V(1000));
        db.SaveRule(owner, rule);
        Scan(owner, V(1000));
        Check(Admit() == 0 && !db.Jobs().Any(j => j.Active), "Re-enabling never backfills old or cancelled work");
    }
}
