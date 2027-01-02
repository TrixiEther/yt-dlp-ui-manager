using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace YtDlpManager;

internal sealed partial class CatalogStore
{
    internal const int AutoLimit = 20;

    static void CreateAutomation(SqliteTransaction tx) => Execute(tx, """
        ALTER TABLE Watches ADD COLUMN RuleJson TEXT;
        CREATE TABLE AutoPending(
            VideoId TEXT PRIMARY KEY REFERENCES News(VideoId) ON DELETE CASCADE,
            WatchId INTEGER NOT NULL REFERENCES Watches(Id) ON DELETE CASCADE,
            IsPlaylist INTEGER NOT NULL
        );
        CREATE INDEX AutoWaiting ON AutoPending(WatchId);
        CREATE TABLE AutoJobs(
            JobId INTEGER PRIMARY KEY REFERENCES Downloads(Id) ON DELETE CASCADE,
            WatchId INTEGER NOT NULL, ScheduleJson TEXT NOT NULL, RetryAt INTEGER
        );
        CREATE INDEX AutoOwner ON AutoJobs(WatchId);
        CREATE TRIGGER StopAuto BEFORE DELETE ON Watches BEGIN
            UPDATE Downloads SET State='Cancelled',Ended=unixepoch(),Error=NULL
            WHERE State='Queued' AND Id IN (SELECT JobId FROM AutoJobs WHERE WatchId=OLD.Id);
        END;
        PRAGMA user_version=5;
        """);

    // Save the decision with the feed. Until the sweep finishes, a playlist can win a tie.
    static void RememberCandidate(SqliteTransaction tx, Watch watch, string videoId) => Execute(tx, """
        INSERT INTO AutoPending(VideoId,WatchId,IsPlaylist)
        SELECT $v,$w,$p WHERE NOT EXISTS (SELECT 1 FROM Downloads WHERE VideoId=$v)
        ON CONFLICT(VideoId) DO UPDATE SET WatchId=$w,IsPlaylist=$p
        WHERE $p>IsPlaylist OR ($p=IsPlaylist AND $w<WatchId)
        """, ("$v", videoId), ("$w", watch.Id), ("$p", watch.Playlist != null && !watch.ChannelTab));

    public void SaveRule(long watchId, DownloadRule rule)
    {
        if (rule.Enabled) rule.Validate();
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (rule.Enabled && rule.ProfileId != null)
        {
            using var profile = Command(tx, "SELECT 1 FROM Profiles WHERE Id=$id", ("$id", rule.ProfileId));
            if (profile.ExecuteScalar() == null) throw new ArgumentException("Выберите доступный профиль.");
        }
        using var save = Command(tx, "UPDATE Watches SET RuleJson=$rule WHERE Id=$w",
            ("$rule", JsonSerializer.Serialize(rule)), ("$w", watchId));
        if (save.ExecuteNonQuery() != 1) throw new InvalidOperationException("Подписка уже отключена.");
        if (!rule.Enabled)
        {
            Execute(tx, """
                DELETE FROM AutoPending WHERE WatchId=$w;
                UPDATE Downloads SET State='Cancelled',Ended=unixepoch(),Error=NULL
                WHERE State='Queued' AND Id IN (SELECT JobId FROM AutoJobs WHERE WatchId=$w)
                """, ("$w", watchId));
        }
        else
        {
            // Profile and path are snapshots. The schedule and disk threshold apply to all waiting jobs.
            Execute(tx, """
                UPDATE AutoJobs SET ScheduleJson=$s,RetryAt=NULL WHERE WatchId=$w
                AND JobId IN (SELECT Id FROM Downloads WHERE State='Queued');
                UPDATE Downloads SET Error=NULL WHERE State='Queued'
                AND Id IN (SELECT JobId FROM AutoJobs WHERE WatchId=$w)
                """, ("$s", JsonSerializer.Serialize(rule.Schedule)), ("$w", watchId));
        }
        tx.Commit();
    }

    // One subscription with a closed window must never exhaust capacity for another.
    public int QueueCandidates(Watch watch)
    {
        if (watch.Waiting == 0 || watch.Rule is not { Enabled: true } rule) return 0;
        var profiles = Profiles(new(watch.Source.Id, watch.Playlist?.Id ?? ""));
        var profile = rule.ProfileId == null ? profiles.Effective :
            profiles.Items.Find(p => p.Id == rule.ProfileId) ?? throw new InvalidOperationException("Выберите профиль автозагрузки.");
        profile.Arguments();
        var snapshot = JsonSerializer.Serialize(profile);
        var schedule = JsonSerializer.Serialize(rule.Schedule);
        var root = DownloadPaths.Root(rule.Root);
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var current = Command(tx, "SELECT RuleJson FROM Watches WHERE Id=$id", ("$id", watch.Id));
        if (current.ExecuteScalar() is not string json || JsonSerializer.Deserialize<DownloadRule>(json) != rule) return 0;
        using var count = Command(tx, """
            SELECT COUNT(*) FROM AutoJobs a JOIN Downloads d ON d.Id=a.JobId
            WHERE a.WatchId=$id AND d.State IN ('Queued','Running')
            """, ("$id", watch.Id));
        int available = AutoLimit - Convert.ToInt32(count.ExecuteScalar());
        if (available <= 0) return 0;
        using var pending = Command(tx, """
            SELECT v.Id,v.Title,v.Seconds,v.Thumbnail,v.LiveStatus,v.Author,v.Published
            FROM AutoPending p JOIN Videos v ON v.Id=p.VideoId
            WHERE p.WatchId=$id ORDER BY p.rowid LIMIT $limit
            """, ("$id", watch.Id), ("$limit", available));
        List<Video> videos = [];
        using (var r = pending.ExecuteReader())
            while (r.Read()) videos.Add(new(r.GetString(0), r.GetString(1), r[2] as long?, r[3] as string, null,
                r[4] as string, r[5] as string) { Published = r.IsDBNull(6) ? null : DateOnly.FromDayNumber(r.GetInt32(6)) });
        int added = 0;
        foreach (var video in videos)
        {
            Execute(tx, "DELETE FROM AutoPending WHERE VideoId=$v", ("$v", video.Id));
            using var known = Command(tx, "SELECT 1 FROM Downloads WHERE VideoId=$v LIMIT 1", ("$v", video.Id));
            if (known.ExecuteScalar() != null || !rule.Matches(video)) continue;
            InsertJob(tx, video, root, watch.Source, watch.Playlist, snapshot);
            Execute(tx, "INSERT INTO AutoJobs(JobId,WatchId,ScheduleJson) VALUES(last_insert_rowid(),$w,$s)",
                ("$w", watch.Id), ("$s", schedule));
            added++;
        }
        tx.Commit();
        return added;
    }
}
