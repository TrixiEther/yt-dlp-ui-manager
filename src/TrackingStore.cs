using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;

namespace YtDlpManager;

internal sealed record Watch(long Id, CatalogSource Source, Playlist? Playlist, int Minutes, bool Notify,
    DateTimeOffset? LastSuccess, DateTimeOffset? LastFull, DateTimeOffset NextCheck, int Failures, string? Error)
{
    public static readonly int[] Intervals = [15, 30, 60, 180, 360, 720, 1440];
    public static readonly string[] Choices = ["15 минут", "30 минут", "1 час", "3 часа", "6 часов", "12 часов", "24 часа"];
    public int IntervalIndex => Array.IndexOf(Intervals, Minutes);
    public bool Shorts => Playlist is { IsShorts: true };
    public bool ChannelTab => Playlist is { IsChannelTab: true };
    public string Name => ChannelTab ? $"{Source.Name} · {Playlist!.Title}" : Playlist?.Title ?? Source.Name;
    public bool Checking { get; init; }
    public DownloadRule? Rule { get; init; }
    public int Waiting { get; init; }
    public bool Automatic => Rule?.Enabled == true;
    public string AutomationText => Automatic ? Rule!.Schedule.Summary + $"  ·  Резерв {Rule.Schedule.ReserveGiB} ГиБ"
        + (Waiting > 0 ? $"  ·  Ждут очереди — {Waiting}" : "") : "Автозагрузка выключена";
    public string Kind => Playlist == null || ChannelTab ? "Канал" : Source is PlaylistSource { Owner: null } ? "Плейлист" : "Плейлист  ·  " + Source.Name;
    public string Timing => Checking ? "Идёт проверка…" : (LastSuccess is { } time ? $"Проверено {time.ToLocalTime():dd.MM HH:mm}" : "Первая проверка ещё не завершена")
        + $"    ·    Следующая {NextCheck.ToLocalTime():dd.MM HH:mm}";
}

internal sealed record ScanResult(IReadOnlyList<Video> Videos, bool Complete, Channel? Channel = null, Playlist? DirectPlaylist = null);
internal sealed record CheckResult(int Added, int Alerts, string? Title, bool Baseline);

internal sealed partial class CatalogStore
{
    static void CreateTracking(SqliteTransaction tx) => Execute(tx, """
        CREATE TABLE Watches(
            Id INTEGER PRIMARY KEY AUTOINCREMENT, ChannelId TEXT NOT NULL REFERENCES Channels(Id) ON DELETE CASCADE,
            PlaylistId TEXT NOT NULL, Minutes INTEGER NOT NULL DEFAULT 60, Notify INTEGER NOT NULL DEFAULT 1,
            LastSuccess INTEGER, LastFull INTEGER, NextCheck INTEGER NOT NULL, Failures INTEGER DEFAULT 0, Error TEXT,
            UNIQUE(ChannelId, PlaylistId)
        );
        CREATE TABLE WatchSeen(
            WatchId INTEGER NOT NULL REFERENCES Watches(Id) ON DELETE CASCADE, VideoId TEXT NOT NULL,
            PRIMARY KEY(WatchId,VideoId)
        ) WITHOUT ROWID;
        CREATE TABLE News(
            VideoId TEXT PRIMARY KEY REFERENCES Videos(Id) ON DELETE CASCADE, Added INTEGER NOT NULL,
            Unread INTEGER NOT NULL DEFAULT 1, Alerted INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX Newest ON News(Added);
        CREATE TABLE NewsSources(
            VideoId TEXT NOT NULL REFERENCES News(VideoId) ON DELETE CASCADE,
            ChannelId TEXT NOT NULL REFERENCES Channels(Id) ON DELETE CASCADE, PlaylistId TEXT NOT NULL,
            Label TEXT NOT NULL, PRIMARY KEY(VideoId,ChannelId,PlaylistId)
        );
        PRAGMA user_version=4;
        """);

    public List<Watch> Watches()
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT w.Id,c.Id,NULLIF(c.Name,''),c.Avatar,p.Id,p.Title,p.Thumbnail,
                w.Minutes,w.Notify,w.LastSuccess,w.LastFull,w.NextCheck,w.Failures,w.Error,w.RuleJson,
                (SELECT COUNT(*) FROM AutoPending WHERE WatchId=w.Id),c.DirectId,c.OwnerId
            FROM Watches w JOIN Sources c ON c.Id=w.ChannelId
            LEFT JOIN Playlists p ON p.ChannelId=c.Id AND p.Id=w.PlaylistId
            WHERE w.PlaylistId='' OR p.Id IS NOT NULL ORDER BY w.Id
            """);
        using var r = cmd.ExecuteReader();
        List<Watch> result = [];
        while (r.Read())
        {
            var direct = r.IsDBNull(16) ? null : new PlaylistSource(r.GetString(16), r[2] as string, r[17] as string);
            CatalogSource source = direct is null ? new Channel(r.GetString(1), r.GetString(2), r[3] as string) : direct;
            result.Add(new Watch(r.GetInt64(0), source,
                r.IsDBNull(4) ? null : Playlist.ChannelTab(source.Id, r.GetString(4))
                    ?? new(r.GetString(4), r.GetString(5), r[6] as string) { Source = direct },
                r.GetInt32(7), r.GetBoolean(8), r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(9)),
                r.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(10)),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(11)), r.GetInt32(12), r[13] as string)
            {
                Rule = r.IsDBNull(14) ? null : JsonSerializer.Deserialize<DownloadRule>(r.GetString(14)),
                Waiting = r.GetInt32(15)
            });
        }
        return result;
    }

    public long Follow(string channelId, string? playlistId, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        long id = Follow(tx, channelId, playlistId, now);
        tx.Commit();
        return id;
    }

    static long Follow(SqliteTransaction tx, string channelId, string? playlistId, DateTimeOffset now)
    {
        if (Playlist.ChannelTab(channelId, playlistId) is { } tab) EnsureTab(tx, channelId, tab);
        using var cmd = Command(tx, """
            INSERT INTO Watches(ChannelId,PlaylistId,NextCheck)
            SELECT $c,$p,$now WHERE ($p='' AND EXISTS(SELECT 1 FROM Channels WHERE Id=$c))
                OR EXISTS(SELECT 1 FROM Playlists WHERE ChannelId=$c AND Id=$p)
            ON CONFLICT(ChannelId,PlaylistId) DO UPDATE SET PlaylistId=excluded.PlaylistId RETURNING Id
            """, ("$c", channelId), ("$p", playlistId ?? ""), ("$now", now.ToUnixTimeSeconds()));
        return cmd.ExecuteScalar() is long id ? id : throw new InvalidOperationException("Плейлист отсутствует в каталоге.");
    }

    public void Unfollow(long id)
    {
        using var db = Open();
        using var cmd = Command(db, "DELETE FROM Watches WHERE Id=$id", ("$id", id));
        cmd.ExecuteNonQuery();
    }

    public void ConfigureWatch(long id, int minutes, bool notify, DateTimeOffset now)
    {
        if (!Watch.Intervals.Contains(minutes)) throw new ArgumentOutOfRangeException(nameof(minutes));
        using var db = Open();
        using var cmd = Command(db, """
            UPDATE Watches SET Notify=$notify,Minutes=$minutes,
            NextCheck=CASE WHEN Minutes=$minutes OR LastSuccess IS NULL THEN NextCheck
                ELSE MAX($now,LastSuccess+60*$minutes) END WHERE Id=$id
            """, ("$id", id), ("$notify", notify), ("$minutes", minutes), ("$now", now.ToUnixTimeSeconds()));
        cmd.ExecuteNonQuery();
    }

    public void CheckFailed(long id, string error, DateTimeOffset now)
    {
        using var db = Open();
        using var cmd = Command(db, """
            UPDATE Watches SET Failures=Failures+1,Error=$error,
                NextCheck=$now+MIN(86400,(Minutes*60) << MIN(Failures+1,7)) WHERE Id=$id
            """, ("$id", id), ("$error", error.Length > 500 ? error[..500] : error), ("$now", now.ToUnixTimeSeconds()));
        cmd.ExecuteNonQuery();
    }

    public bool Overlaps(long watchId, IReadOnlyList<Video> page)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT 1 FROM WatchSeen WHERE WatchId=$id AND VideoId=$v",
            ("$id", watchId), ("$v", ""));
        foreach (var video in page)
        {
            cmd.Parameters["$v"].Value = video.Id;
            if (cmd.ExecuteScalar() != null) return true;
        }
        return false;
    }

    public CheckResult ApplyCheck(Watch watch, ScanResult scan, DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction();
        // Re-read options inside the same transaction. An old request cannot update a new subscription.
        using var settings = Command(tx, "SELECT LastSuccess,Notify,RuleJson FROM Watches WHERE Id=$id", ("$id", watch.Id));
        bool baseline, notify;
        DownloadRule? rule;
        using (var row = settings.ExecuteReader())
        {
            if (!row.Read()) throw new OperationCanceledException("Подписка отключена.");
            baseline = row.IsDBNull(0);
            notify = row.GetBoolean(1);
            rule = row.IsDBNull(2) ? null : JsonSerializer.Deserialize<DownloadRule>(row.GetString(2));
        }
        var channel = scan.Channel ?? watch.Source;
        if (channel.Id != watch.Source.Id || !scan.Complete && (baseline || watch.Playlist != null))
            throw new InvalidDataException("Проверка источника не завершена.");
        // An empty response cannot establish the initial baseline for a channel tab.
        if (scan.Videos.Count == 0 && (watch.Playlist == null || watch.ChannelTab))
            throw new InvalidDataException("Получен пустой ответ. Предыдущий список сохранён.");
        var playlist = watch.Playlist;
        if (watch.Source is PlaylistSource direct)
        {
            if (scan.DirectPlaylist?.Id != direct.PlaylistId)
                throw new InvalidDataException("Сменился ID плейлиста.");
            playlist = WriteDirectPlaylist(tx, scan);
        }
        if (scan.Channel != null) UpsertChannel(tx, scan.Channel);
        WriteVideos(tx, channel, playlist, scan.Videos, scan.Complete, token);
        if (!scan.Complete)
            Execute(tx, "UPDATE Sources SET Complete=1 WHERE Id=$id", ("$id", channel.Id));

        var timestamp = now.ToUnixTimeSeconds();
        string label = playlist == null ? channel.Name : channel.Name + " / " + playlist.Title;
        int added = 0, alerts = 0;
        string? title = null;
        // Use the effective status after merging overlapping lists. A flat playlist can omit live_status.
        using var seen = Command(tx, """
            INSERT OR IGNORE INTO WatchSeen SELECT $watch,Id FROM Videos
            WHERE Id=$video AND (LiveStatus IS NULL OR LiveStatus IN ('not_live','was_live'))
            """,
            ("$watch", watch.Id), ("$video", ""));
        // Reverse channel order so the newest publication has the highest rowid for this check.
        IEnumerable<Video> ordered = watch.Playlist == null || watch.ChannelTab ? scan.Videos.Reverse() : scan.Videos;
        foreach (var video in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (!video.CanDownload) continue;
            seen.Parameters["$video"].Value = video.Id;
            if (seen.ExecuteNonQuery() == 0 || baseline) continue;
            using var insert = Command(tx, "INSERT OR IGNORE INTO News(VideoId,Added) VALUES($v,$t)",
                ("$v", video.Id), ("$t", timestamp));
            if (insert.ExecuteNonQuery() == 1) added++;
            if (notify)
            {
                // A muted playlist may have added the same item before a notifying channel.
                using var alert = Command(tx, "UPDATE News SET Alerted=1 WHERE VideoId=$v AND Unread=1 AND Alerted=0",
                    ("$v", video.Id));
                if (alert.ExecuteNonQuery() == 1) { alerts++; title = video.Title; }
            }
            Execute(tx, "INSERT OR IGNORE INTO NewsSources VALUES($v,$c,$p,$label)",
                ("$v", video.Id), ("$c", channel.Id), ("$p", watch.Playlist?.Id ?? ""), ("$label", label));
            if (rule is { Enabled: true } && rule.Matches(video)) RememberCandidate(tx, watch, video.Id);
        }
        Execute(tx, """
            UPDATE Watches SET LastSuccess=$now,LastFull=CASE WHEN $full THEN $now ELSE LastFull END,
                NextCheck=$now+60*Minutes,Failures=0,Error=NULL WHERE Id=$id
            """, ("$id", watch.Id), ("$now", timestamp), ("$full", scan.Complete));
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(added, alerts, title, baseline);
    }

    public int UnreadCount()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT COUNT(*) FROM News WHERE Unread=1");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public void MarkRead(string? videoId = null)
    {
        using var db = Open();
        using var cmd = Command(db, "UPDATE News SET Unread=0 WHERE $v IS NULL OR VideoId=$v", ("$v", videoId));
        cmd.ExecuteNonQuery();
    }
}
