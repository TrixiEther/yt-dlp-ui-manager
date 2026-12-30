using Microsoft.Data.Sqlite;
using System.IO;
using YtDlpManager;

static class ProfileChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception("Invalid profile was accepted");
    }

    public static void Run(string root)
    {
        var dir = Path.Combine(root, "profile-check");
        var db = new CatalogStore(dir);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Канал");
        var video = new Video("abcdefghijk", "Урок 'первый' & it’s 50%", 124, null, null, null);
        var other = video with { Id = "12345678901" };
        var list = new Playlist("Playlist123", "Курс", null);
        var global = ProfileScope.Global;
        var owner = new ProfileScope(channel.Id, "");
        var scope = new ProfileScope(channel.Id, list.Id);
        db.Initialize([channel]);
        var presets = db.Profiles(global);
        Check(presets.Items.Count == 3 && presets.Effective.Arguments().Length == 0, "Default matches previous download behavior");
        var profile = new DownloadProfile("id", "Лекции", 720, "mp4", true, "both", "ru,en-US", true, "2.5M",
            "-N 4 --write-thumbnail\n--retries=8 --no-mtime");
        db.SaveProfile(profile, owner);
        Check(db.Profiles(scope).Effective == profile && db.Profiles(global).Effective == DownloadProfile.Best,
            "Channel overrides global, playlist inherits channel");
        db.SetProfile(scope, "small");
        Check(db.Profiles(scope).Effective.MaxHeight == 480, "Playlist overrides channel");
        db.SetProfile(scope, null);
        var reopened = new CatalogStore(dir);
        reopened.Initialize([]);
        Check(reopened.Profiles(scope).Effective == profile, "Profile, flags and inheritance after restart");
        Reject(() => db.SaveProfile(profile with { Id = "copy", Name = "ЛЕКЦИИ" }, scope));
        foreach (var flags in new[] { "--exec task", "-o out", "--config-locations x", "--force-ipv4 -6", "-N --exec",
            "--retries=-1", "-N 0", "--retries 1 -R 2", "--write-thumbnail=1", "--check-formats --output file",
            "--cookies test.txt", "--limit-rate 5M", "--proxy url", "url", "--", "--socket-timeout 2 & run" })
            Reject(() => (profile with { Flags = flags }).Arguments());
        Reject(() => (profile with { Languages = "ru, --exec" }).Arguments());
        Reject(() => (profile with { Rate = "2M --exec" }).Arguments());
        Reject(() => (profile with { Container = "exe" }).Arguments());
        Reject(() => (profile with { Flags = "--buffer-size 128G" }).Arguments());
        Reject(() => (profile with { Container = "webm", Flags = "--embed-thumbnail" }).Arguments());
        Reject(() => (profile with { MaxHeight = -1 }).Arguments());
        Check(db.Jobs().Count == 0, "Reject unsafe or invalid flags, invalid values and duplicate names");
        var preview = db.PreviewJob(video, dir, channel, list) with { Profile = profile };
        var command = YtDlp.PreviewCommand(preview);
        Check(db.Jobs().Count == 0 && command.Contains("''первый''") && command.Contains("it’’s") && command.Contains("--retries '8'")
            && !command.Contains("--retries '3'") && command.Contains("--ignore-config"), "Preview preserves quoting and uses effective defaults");
        var args = YtDlp.DownloadOptions(preview);
        Check(args.Contains("bv*[height<=720][ext=mp4]+ba[ext=m4a]/b[height<=720][ext=mp4]") &&
            args.Contains("--merge-output-format") && args.Contains("--remux-video") && args.Contains("--write-subs")
            && args.Contains("--write-auto-subs") && args.Contains("--embed-subs") && args.Contains("ru,en-US")
            && args.Contains("--embed-metadata") && args.Contains("--no-embed-info-json") && args.Contains("2.5M")
            && args.Contains("--concurrent-fragments") && args.Contains("--write-thumbnail"), "MP4, strict height cap, subtitles, metadata, speed and flags");
        Check((profile with { Container = "webm" }).Arguments().Any(a => a.Contains("+ba[ext=webm]"))
            && (profile with { Container = "mkv" }).Arguments().Contains("bv*[height<=720]+ba/b[height<=720]")
            && (profile with { Container = "auto" }).Arguments().Contains("bv*[height<=720]+ba/b[height<=720]"),
            "WebM streams, MKV and automatic container");
        db.Enqueue([video, other], dir, channel, list);
        db.SaveProfile(profile with { Flags = "", MaxHeight = 2160 }, owner);
        db.DeleteProfile(profile.Id);
        var job = reopened.TakeNext()!;
        Check(job.Folder == preview.Folder && reopened.Jobs().All(j => j.Profile == profile)
            && reopened.Profiles(scope).Effective == DownloadProfile.Best, "Snapshot survives profile edits and removal");
        reopened.Finish(job, DownloadState.Failed, error: "fixture");
        reopened.Retry(reopened.Jobs().Single(j => j.Id == job.Id));
        Check(reopened.Jobs().First().Profile == profile && db.Enqueue([video], dir, channel, list, DownloadProfile.Best).Skipped == 1,
            "Retry preserves parameters and ID protection");
        var legacy = Path.Combine(root, "migration-04");
        Directory.CreateDirectory(legacy);
        using (var sql = new SqliteConnection("Data Source=" + Path.Combine(legacy, "catalog.db")))
        {
            sql.Open();
            using var create = sql.CreateCommand();
            create.CommandText = """
                CREATE TABLE Channels(Id TEXT PRIMARY KEY,Name TEXT,Avatar TEXT);
                CREATE TABLE Videos(Id TEXT PRIMARY KEY);
                CREATE TABLE Downloads(Id INTEGER,VideoId TEXT,Title TEXT,Thumbnail TEXT,Channel TEXT,Playlist TEXT,Root TEXT,
                    Folder TEXT,State TEXT,Created INTEGER,Ended INTEGER,FilePath TEXT,Bytes INTEGER,Error TEXT,Imported INTEGER);
                INSERT INTO Downloads VALUES(1,'abcdefghijk','Видео',NULL,'Канал',NULL,'root','dest','Queued',0,NULL,NULL,NULL,NULL,0);
                PRAGMA user_version=2;
                """;
            create.ExecuteNonQuery();
        }
        var migrated = new CatalogStore(legacy);
        migrated.Initialize([]);
        var old = migrated.Jobs().Single();
        Check(old.Profile == null && !YtDlp.DownloadOptions(old).Contains("-f") &&
            migrated.Profiles(global).Items.Count == 3, "Schema v2 → v3 leaves existing queued job unchanged");
    }
}
