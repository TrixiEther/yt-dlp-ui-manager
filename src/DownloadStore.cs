using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;

namespace YtDlpManager;

internal sealed partial class CatalogStore
{
    // Snapshots have no FK to Videos: removing a subscription must not erase a saved file or a queued job.
    static void CreateDownloads(SqliteTransaction tx) => Execute(tx, """
        CREATE TABLE Downloads(
            Id INTEGER PRIMARY KEY AUTOINCREMENT, VideoId TEXT NOT NULL, Title TEXT NOT NULL, Thumbnail TEXT,
            Channel TEXT NOT NULL, Playlist TEXT, Root TEXT NOT NULL, Folder TEXT NOT NULL,
            State TEXT NOT NULL CHECK(State IN ('Queued','Running','Completed','Cancelled','Failed')),
            Created INTEGER NOT NULL DEFAULT (unixepoch()), Started INTEGER, Ended INTEGER, FilePath TEXT,
            Bytes INTEGER, Error TEXT, Imported INTEGER NOT NULL DEFAULT 0
        );
        CREATE UNIQUE INDEX ActiveDownload ON Downloads(VideoId) WHERE State IN ('Queued','Running');
        CREATE UNIQUE INDEX RunningDownload ON Downloads(State) WHERE State='Running';
        CREATE INDEX DownloadHistory ON Downloads(VideoId,State,Id);
        CREATE TABLE QueueSettings(Id INTEGER PRIMARY KEY CHECK(Id=1), Paused INTEGER NOT NULL);
        INSERT INTO QueueSettings VALUES(1,0);
        CREATE TABLE FolderNames(Parent TEXT NOT NULL, Owner TEXT NOT NULL, Name TEXT NOT NULL, NameKey TEXT NOT NULL,
            PRIMARY KEY(Parent,Owner), UNIQUE(Parent,NameKey));
        PRAGMA user_version=2;
        """);

    const string JobsSql = """
        SELECT Id,VideoId,Title,Thumbnail,Channel,Playlist,Root,Folder,State,Created,Ended,FilePath,Bytes,Error,Imported,
            ProfileJson,a.WatchId,a.ScheduleJson,a.RetryAt,n.Attempts,n.Due,Published,Author,Seconds
        FROM Downloads LEFT JOIN AutoJobs a ON a.JobId=Downloads.Id
        LEFT JOIN NetworkRetry n ON n.DownloadId=Downloads.Id
        """;

    static DownloadJob ReadJob(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2),
        r[3] as string, r.GetString(4), r[5] as string, r.GetString(6), r.GetString(7),
        Enum.Parse<DownloadState>(r.GetString(8)), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(9)),
        r.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(10)), r[11] as string,
        r[12] as long?, r[13] as string, r.GetBoolean(14),
        r.IsDBNull(15) ? null : JsonSerializer.Deserialize<DownloadProfile>(r.GetString(15)))
    {
        AutoWatchId = r[16] as long?,
        Schedule = r.IsDBNull(17) ? null : JsonSerializer.Deserialize<AutoSchedule>(r.GetString(17)),
        RetryAt = r.IsDBNull(18) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(18)),
        NetworkAttempts = r.IsDBNull(19) ? 0 : r.GetInt32(19),
        NetworkDue = r.IsDBNull(20) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(20)),
        Published = r.IsDBNull(21) ? null : DateOnly.FromDayNumber(r.GetInt32(21)),
        Author = r[22] as string,
        Seconds = r[23] as long?
    };

    static DownloadJob? One(SqliteTransaction tx, string condition, params (string, object?)[] args)
    {
        using var cmd = Command(tx, JobsSql + " WHERE " + condition + " LIMIT 1", args);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadJob(reader) : null;
    }

    public List<DownloadJob> Jobs()
    {
        using var db = Open();
        using var cmd = Command(db, JobsSql + " ORDER BY Id DESC");
        using var r = cmd.ExecuteReader();
        var result = new List<DownloadJob>();
        while (r.Read()) result.Add(ReadJob(r));
        return result;
    }

    public bool Paused
    {
        get
        {
            using var db = Open();
            using var cmd = Command(db, "SELECT Paused FROM QueueSettings WHERE Id=1");
            return (long)cmd.ExecuteScalar()! != 0;
        }
        set
        {
            using var db = Open();
            using var cmd = Command(db, "UPDATE QueueSettings SET Paused=$paused WHERE Id=1", ("$paused", value));
            cmd.ExecuteNonQuery();
        }
    }

    static string DirectoryName(SqliteTransaction tx, string parent, string owner, string title)
    {
        using var saved = Command(tx, "SELECT Name FROM FolderNames WHERE Parent=$p AND Owner=$id",
            ("$p", parent), ("$id", owner));
        if (saved.ExecuteScalar() is string previous) return previous;

        var name = DownloadPaths.Segment(title);
        for (int i = 0; ; i++)
        {
            var suffix = owner.Length > 8 ? owner[^8..] : owner;
            var candidate = i == 0 ? name : DownloadPaths.Segment(name, 37) + $" [{DownloadPaths.Segment(suffix)}{(i == 1 ? "" : "-" + i)}]";
            if (parent.Length > 0 && candidate.Equals("Без плейлиста", StringComparison.OrdinalIgnoreCase)) continue;
            using var add = Command(tx, "INSERT OR IGNORE INTO FolderNames VALUES($p,$id,$name,$key)",
                ("$p", parent), ("$id", owner), ("$name", candidate), ("$key", candidate.ToUpperInvariant()));
            if (add.ExecuteNonQuery() == 1) return candidate;
        }
    }

    static (string Id, string Name) ResolveChannel(SqliteTransaction tx, string videoId, string? author)
    {
        using var cmd = Command(tx, """
            SELECT c.Id,c.Name FROM Channels c JOIN VideoLinks l ON c.Id=l.ChannelId
            WHERE l.VideoId=$id ORDER BY l.PlaylistId IS NULL DESC, c.Name=$author DESC LIMIT 1
            """, ("$id", videoId), ("$author", author));
        using var reader = cmd.ExecuteReader();
        if (reader.Read() && (author == null || reader.GetString(1) == author))
            return (reader.GetString(0), reader.GetString(1));
        author ??= "Неизвестный канал";
        return ("author:" + author, author);
    }

    // A flat playlist or a previously opened dialog may have older information than the catalog.
    static bool ReadyForQueue(SqliteTransaction tx, Video video, Playlist? playlist)
    {
        if (!video.CanDownload || playlist is { IsStreams: true } && video.LiveStatus != "was_live") return false;
        using var cmd = Command(tx, "SELECT LiveStatus FROM Videos WHERE Id=$v", ("$v", video.Id));
        return Video.Available(cmd.ExecuteScalar() as string);
    }

    static DownloadJob? Protected(SqliteTransaction tx, string id) => One(tx, """
        VideoId=$id AND State IN ('Queued','Running','Completed')
        ORDER BY State='Completed', Id DESC
        """, ("$id", id));

    static (string Name, string Folder) Destination(SqliteTransaction tx, Video video, string root, CatalogSource? channel, Playlist? playlist)
    {
        var (ownerId, ownerName) = channel switch
        {
            null => ResolveChannel(tx, video.Id, video.Author),
            PlaylistSource { Owner: null } list => ("playlists", list.Name),
            PlaylistSource list => (list.OwnerId ?? "author:" + list.Owner, list.Name),
            _ => (channel.Id, channel.Name)
        };
        var channelDir = DirectoryName(tx, "", ownerId, ownerName);
        var playlistDir = playlist == null ? null : DirectoryName(tx, ownerId, playlist.Id, playlist.Title);
        return (ownerName, DownloadPaths.Folder(root, channelDir, playlistDir));
    }

    public DownloadJob PreviewJob(Video video, string root, CatalogSource? channel, Playlist? playlist)
    {
        root = DownloadPaths.Root(root);
        using var db = Open();
        using var tx = db.BeginTransaction();
        var (name, folder) = Destination(tx, video, root, channel, playlist);
        // A preview must not reserve a directory name or a video ID.
        tx.Rollback();
        return new(0, video.Id, video.Title, video.Thumbnail, name, playlist?.Title, root, folder,
            DownloadState.Queued, DateTimeOffset.UtcNow, null, null, null, null, false);
    }

    public (int Added, int Skipped) Enqueue(IEnumerable<Video> videos, string root, CatalogSource? channel, Playlist? playlist,
        DownloadProfile? profile = null)
    {
        root = DownloadPaths.Root(root);
        profile ??= Profiles(new(channel?.Id ?? "", playlist?.Id ?? "")).Effective;
        profile.Arguments();
        var snapshot = JsonSerializer.Serialize(profile);
        using var db = Open();
        using var tx = db.BeginTransaction();
        int added = 0, skipped = 0;
        foreach (var video in videos)
        {
            if (!ReadyForQueue(tx, video, playlist) || Protected(tx, video.Id) != null) { skipped++; continue; }
            InsertJob(tx, video, root, channel, playlist, snapshot);
            added++;
        }
        tx.Commit();
        return (added, skipped);
    }

    // A batch never retries a previous attempt implicitly. Retrying is an explicit history action.
    public Dictionary<string, string> BatchHistory()
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT VideoId, MAX(CASE WHEN State IN ('Queued','Running') THEN 2
                                      WHEN State='Completed' THEN 1 ELSE 0 END)
            FROM Downloads GROUP BY VideoId
            """);
        using var rows = cmd.ExecuteReader();
        var known = new Dictionary<string, string>();
        while (rows.Read())
            known.Add(rows.GetString(0), rows.GetInt32(1) switch
            {
                2 => "В очереди", 1 => "Скачано", _ => "В истории · повторите вручную"
            });
        return known;
    }

    public int EnqueueBatch(IEnumerable<SingleVideo> selected, string root, DownloadProfile profile)
    {
        root = DownloadPaths.Root(root);
        profile.Arguments();
        string snapshot = JsonSerializer.Serialize(profile);
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var exists = Command(tx, "SELECT 1 FROM Downloads WHERE VideoId=$v LIMIT 1", ("$v", ""));
        int added = 0;
        foreach (var item in selected)
        {
            if (!ReadyForQueue(tx, item.Video, item.Playlist)) continue;
            exists.Parameters["$v"].Value = item.Video.Id;
            if (exists.ExecuteScalar() != null) continue;
            InsertJob(tx, item.Video, root, item.Source, item.Playlist, snapshot);
            added++;
        }
        tx.Commit();
        return added;
    }

    static void InsertJob(SqliteTransaction tx, Video video, string root, CatalogSource? channel, Playlist? playlist, string snapshot)
    {
        var (ownerName, folder) = Destination(tx, video, root, channel, playlist);
        Execute(tx, """
            INSERT INTO Downloads(VideoId,Title,Thumbnail,Channel,Playlist,Root,Folder,State,ProfileJson,Published,Author,Seconds)
            VALUES($id,$title,$image,$channel,$playlist,$root,$folder,'Queued',$profile,$published,$author,$seconds)
            """, ("$id", video.Id), ("$title", video.Title), ("$image", video.Thumbnail),
            ("$channel", ownerName), ("$playlist", playlist?.Title), ("$root", root), ("$folder", folder),
            ("$profile", snapshot), ("$published", video.Published?.DayNumber), ("$author", video.Author),
            ("$seconds", video.Seconds));
    }

    public DownloadJob? TakeNext(DateTimeOffset? localTime = null)
    {
        var now = localTime ?? DateTimeOffset.Now;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var select = Command(tx, JobsSql + " WHERE " + """
            State='Queued' AND (SELECT Paused FROM QueueSettings)=0
            AND NOT EXISTS(SELECT 1 FROM Downloads WHERE State='Running')
            AND (a.RetryAt IS NULL OR a.RetryAt <= $now)
            AND (n.Due IS NULL OR n.Due <= $now)
            ORDER BY a.JobId IS NOT NULL,Id
            """, ("$now", now.ToUnixTimeSeconds()));
        DownloadJob? next = null;
        using (var r = select.ExecuteReader())
            while (r.Read())
            {
                var job = ReadJob(r);
                if (job.Schedule?.Allows(now) == false) continue;
                next = job;
                break;
            }
        if (next == null) return null;
        Execute(tx, """
            UPDATE Downloads SET State='Running',Started=unixepoch(),Error=NULL WHERE Id=$id;
            UPDATE AutoJobs SET RetryAt=NULL WHERE JobId=$id;
            UPDATE NetworkRetry SET Due=NULL WHERE DownloadId=$id
            """, ("$id", next.Id));
        tx.Commit();
        return next with { State = DownloadState.Running, RetryAt = null, NetworkDue = null, Error = null };
    }

    public void Finish(DownloadJob job, DownloadState state, string? file = null, string? error = null, bool imported = false,
        DateTimeOffset? retry = null, DateTimeOffset? networkDue = null)
    {
        if (state == DownloadState.Completed)
        {
            if (file == null) throw new InvalidDataException("Путь к файлу не получен.");
            DownloadPaths.CheckMedia(file, job);
        }
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (state == DownloadState.Queued && job.AutoWatchId is { } watch)
        {
            using var rule = Command(tx, "SELECT 1 FROM Watches WHERE Id=$id AND json_extract(RuleJson,'$.Enabled')=1",
                ("$id", watch));
            if (rule.ExecuteScalar() == null)
            {
                state = DownloadState.Cancelled;
                error = null;
            }
            else
                Execute(tx, """
                    UPDATE AutoJobs SET RetryAt=$time,
                    ScheduleJson=(SELECT json_extract(RuleJson,'$.Schedule') FROM Watches WHERE Id=$w)
                    WHERE JobId=$id
                    """, ("$w", watch), ("$time", retry?.ToUnixTimeSeconds()), ("$id", job.Id));
        }
        if (state == DownloadState.Queued && networkDue.HasValue)
            Execute(tx, "INSERT OR REPLACE INTO NetworkRetry VALUES($id,$attempts,$due)",
                ("$id", job.Id), ("$attempts", job.NetworkAttempts + 1), ("$due", networkDue.Value.ToUnixTimeSeconds()));
        else if (state != DownloadState.Queued)
            Execute(tx, "DELETE FROM NetworkRetry WHERE DownloadId=$id", ("$id", job.Id));
        using var cmd = Command(tx, """
            UPDATE Downloads SET State=$state, Ended=CASE WHEN $state='Queued' THEN NULL ELSE unixepoch() END,
                FilePath=$file, Bytes=$size, Error=$error, Imported=$imported
            WHERE Id=$id AND State=$previous AND State IN ('Queued','Running')
            """, ("$state", state.ToString()), ("$file", file), ("$size", file == null ? null : new FileInfo(file).Length),
            ("$error", error), ("$id", job.Id), ("$previous", job.State.ToString()), ("$imported", imported));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Состояние задания изменилось.");
        tx.Commit();
    }

    public void Retry(DownloadJob job, bool replaceMissing = false, DownloadProfile? overrideProfile = null)
    {
        if (job.Profile == null && job.AudioFormat is { } audio)
            overrideProfile ??= DownloadProfile.Best with { AudioFormat = audio };
        overrideProfile?.Arguments();
        using var db = Open();
        using var tx = db.BeginTransaction();
        var found = Protected(tx, job.VideoId);
        if (found != null && !(replaceMissing && found.Id == job.Id && found.FilePath != null
            && DownloadPaths.Inspect(found.FilePath) == FileState.Missing))
            throw new InvalidOperationException("Запись уже в очереди или истории. " + DownloadJob.SharedId);
        if (!job.Retryable && !replaceMissing) throw new InvalidOperationException("Повтор недоступен.");
        var folder = job.Folder;
        if (job.Imported && job.Folder == job.Root)
        {
            var (ownerId, name) = ResolveChannel(tx, job.VideoId, job.Channel);
            folder = DownloadPaths.Folder(job.Root, DirectoryName(tx, "", ownerId, name), null);
        }
        Execute(tx, """
            INSERT INTO Downloads(VideoId,Title,Thumbnail,Channel,Playlist,Root,Folder,State,ProfileJson,Published,Author,Seconds)
            SELECT VideoId,Title,Thumbnail,Channel,Playlist,Root,$folder,'Queued',COALESCE($profile,ProfileJson),Published,Author,Seconds
            FROM Downloads WHERE Id=$id
            """, ("$id", job.Id), ("$folder", folder),
            ("$profile", overrideProfile == null ? null : JsonSerializer.Serialize(overrideProfile)));
        tx.Commit();
    }

    public void Relink(DownloadJob job, string path)
    {
        DownloadPaths.CheckMedia(path, job);
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (Protected(tx, job.VideoId)?.Id != job.Id)
            throw new InvalidOperationException("Откройте последнюю запись этого видео в истории.");
        Execute(tx, "UPDATE Downloads SET FilePath=$path,Bytes=$size WHERE Id=$id AND State='Completed'",
            ("$path", path), ("$size", new FileInfo(path).Length), ("$id", job.Id));
        tx.Commit();
    }
}
