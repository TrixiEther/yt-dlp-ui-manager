using Microsoft.Data.Sqlite;
using System.IO;
using System.Text;

namespace YtDlpManager;

internal record VideoResults(List<Video> Rows, int Total);
internal record ChannelState(bool Complete, bool HasPlaylists, DateTimeOffset? Updated);

internal sealed partial class CatalogStore
{
    readonly string connectionString;

    public CatalogStore(string directory)
    {
        Directory.CreateDirectory(directory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "catalog.db"),
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString();
    }

    SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] values)
    {
        var command = Command(tx.Connection!, sql, values);
        command.Transaction = tx;
        return command;
    }

    static void Execute(SqliteTransaction db, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(db, sql, values);
        command.ExecuteNonQuery();
    }

    // Only the first transaction imports the JSON list. Removed channels must not reappear.
    public void Initialize(IEnumerable<Channel> legacy)
    {
        using var db = Open();
        using (var wal = Command(db, "PRAGMA journal_mode=WAL;")) wal.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        using var version = Command(tx, "PRAGMA user_version;");
        var current = (long)version.ExecuteScalar()!;
        if (current > 8) throw new InvalidDataException("Каталог создан более новой версией приложения.");
        if (current == 0)
        {
            Execute(tx, """
                CREATE TABLE Channels (
                    Id TEXT PRIMARY KEY, Name TEXT NOT NULL, Avatar TEXT,
                    Complete INTEGER NOT NULL DEFAULT 0, Updated INTEGER, PlaylistsUpdated INTEGER
                );
                CREATE TABLE Playlists (
                    ChannelId TEXT NOT NULL REFERENCES Channels(Id) ON DELETE CASCADE,
                    Id TEXT NOT NULL, Title TEXT NOT NULL, Thumbnail TEXT, Position INTEGER NOT NULL,
                    Updated INTEGER, PRIMARY KEY(ChannelId, Id)
                );
                CREATE TABLE Videos (
                    Id TEXT PRIMARY KEY, Title TEXT NOT NULL, Seconds INTEGER, Thumbnail TEXT, Views INTEGER,
                    LiveStatus TEXT, Author TEXT, SearchText TEXT NOT NULL
                );
                CREATE TABLE VideoLinks (
                    ChannelId TEXT NOT NULL REFERENCES Channels(Id) ON DELETE CASCADE,
                    PlaylistId TEXT, VideoId TEXT NOT NULL REFERENCES Videos(Id) ON DELETE CASCADE,
                    Position INTEGER NOT NULL,
                    FOREIGN KEY(ChannelId, PlaylistId) REFERENCES Playlists(ChannelId, Id) ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX UniqueVideo ON VideoLinks(ChannelId, IFNULL(PlaylistId,''), VideoId);
                CREATE INDEX SourceOrder ON VideoLinks(ChannelId, PlaylistId, Position);
                CREATE INDEX LinkedVideos ON VideoLinks(VideoId);
                PRAGMA user_version=1;
                """);
        }
        if (current < 2) CreateDownloads(tx);
        if (current < 3) CreateProfiles(tx);
        if (current < 4) CreateTracking(tx);
        if (current < 5) CreateAutomation(tx);
        if (current < 6) Execute(tx, """
            CREATE TABLE NetworkRetry(
                DownloadId INTEGER PRIMARY KEY REFERENCES Downloads(Id) ON DELETE CASCADE,
                Attempts INTEGER NOT NULL, Due INTEGER
            );
            CREATE INDEX QueuedDownloads ON Downloads(Id) WHERE State='Queued';
            CREATE INDEX FeedUnread ON News(Unread,Added);
            PRAGMA user_version=6;
            """);
        // SQLite retargets the existing foreign keys (including ChannelFolders) on rename.
        // Legacy ChannelId columns identify a source, never the author of a playlist video.
        if (current < 7) Execute(tx, """
            ALTER TABLE Channels RENAME TO Sources;
            ALTER TABLE Sources ADD COLUMN DirectId TEXT;
            ALTER TABLE Sources ADD COLUMN OwnerId TEXT;
            CREATE UNIQUE INDEX DirectIdIndex ON Sources(DirectId) WHERE DirectId IS NOT NULL;
            CREATE VIEW Channels AS SELECT rowid AS rowid,* FROM Sources WHERE DirectId IS NULL;
            PRAGMA user_version=7;
            """);
        // History outlives the source. Keep its display data with the download snapshot.
        if (current < 8) Execute(tx, """
            ALTER TABLE Videos ADD COLUMN Published INTEGER;
            ALTER TABLE Videos ADD COLUMN AuthorId TEXT;
            ALTER TABLE Downloads ADD COLUMN Published INTEGER;
            ALTER TABLE Downloads ADD COLUMN Author TEXT;
            ALTER TABLE Downloads ADD COLUMN Seconds INTEGER;
            PRAGMA user_version=8;
            """);
        if (current == 0)
            foreach (var channel in legacy) UpsertChannel(tx, channel);
        Execute(tx, """
            CREATE TABLE IF NOT EXISTS ChannelFolders(
                ChannelId TEXT PRIMARY KEY REFERENCES Sources(Id) ON DELETE CASCADE,
                Directory TEXT NOT NULL, AutoScan INTEGER NOT NULL CHECK(AutoScan IN (0,1))
            )
            """);
        tx.Commit();
    }

    public List<Channel> Channels()
    {
        using var db = Open();
        using var command = Command(db, "SELECT Id,Name,Avatar FROM Channels ORDER BY rowid");
        using var reader = command.ExecuteReader();
        var result = new List<Channel>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetString(1), reader[2] as string));
        return result;
    }

    public ChannelState State(string channelId)
    {
        using var db = Open();
        using var command = Command(db, "SELECT Complete,PlaylistsUpdated,Updated FROM Channels WHERE Id=$id", ("$id", channelId));
        using var r = command.ExecuteReader();
        if (!r.Read()) throw new InvalidDataException("Канал отсутствует в каталоге.");
        return new(r.GetBoolean(0), !r.IsDBNull(1), r.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)));
    }

    public HashSet<string> IncompleteChannels()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT Id FROM Channels WHERE Complete=0 OR PlaylistsUpdated IS NULL");
        using var r = cmd.ExecuteReader();
        var result = new HashSet<string>();
        while (r.Read()) result.Add(r.GetString(0));
        return result;
    }

    static void UpsertChannel(SqliteTransaction db, Channel channel) =>
        Execute(db, """
            INSERT INTO Sources(Id,Name,Avatar) VALUES($id,$name,$avatar)
            ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name, Avatar=COALESCE(excluded.Avatar,Sources.Avatar)
            """, ("$id", channel.Id), ("$name", channel.Name), ("$avatar", channel.Avatar));

    public void Remove(string channelId)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Execute(tx, "DELETE FROM ProfileSelections WHERE ChannelId=$id", ("$id", channelId));
        Execute(tx, "DELETE FROM Sources WHERE Id=$id", ("$id", channelId));
        Execute(tx, "DELETE FROM News WHERE NOT EXISTS (SELECT 1 FROM NewsSources WHERE VideoId=News.VideoId)");
        RemoveOrphans(tx);
        tx.Commit();
    }

    static void RemoveOrphans(SqliteTransaction db) =>
        Execute(db, """
            DELETE FROM Videos WHERE NOT EXISTS (SELECT 1 FROM VideoLinks WHERE VideoId=Videos.Id)
            AND NOT EXISTS (SELECT 1 FROM News WHERE VideoId=Videos.Id)
            """);

    public bool ContainsVideo(string id)
    {
        using var db = Open();
        using var command = Command(db, "SELECT 1 FROM VideoLinks WHERE VideoId=$id LIMIT 1", ("$id", id));
        return command.ExecuteScalar() != null;
    }

    const string PlaylistQuery = """
        SELECT p.Id, p.Title, p.Thumbnail,
            CASE WHEN p.Updated IS NOT NULL THEN
                (SELECT COUNT(*) FROM VideoLinks WHERE ChannelId=p.ChannelId AND PlaylistId=p.Id) END,
            p.ChannelId,s.DirectId,NULLIF(s.Name,''),s.OwnerId
        FROM Playlists p JOIN Sources s ON s.Id=p.ChannelId
        """;

    static Playlist ReadPlaylist(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r[2] as string, r.IsDBNull(3) ? null : r.GetInt32(3))
        {
            Source = r.IsDBNull(5) ? null : new(r.GetString(5), r[6] as string, r[7] as string)
        };

    public (string ChannelId, Playlist Playlist)? FindPlaylist(string id)
    {
        if (id is Playlist.ShortsId or Playlist.StreamsId) return null;
        using var db = Open();
        using var command = Command(db, PlaylistQuery +
            " WHERE p.Id=$id ORDER BY s.DirectId IS NULL, p.Updated DESC, p.ChannelId LIMIT 1", ("$id", id));
        using var r = command.ExecuteReader();
        return r.Read() ? (r.GetString(4), ReadPlaylist(r)) : null;
    }

    public List<Playlist> Playlists(string? channelId)
    {
        using var db = Open();
        using var command = channelId == null
            ? Command(db, PlaylistQuery + " WHERE s.DirectId=p.Id ORDER BY s.rowid DESC")
            : Command(db, PlaylistQuery + " WHERE p.ChannelId=$id AND p.Id NOT IN ($shorts,$streams) ORDER BY p.Position",
                ("$id", channelId), ("$shorts", Playlist.ShortsId), ("$streams", Playlist.StreamsId));
        using var r = command.ExecuteReader();
        var result = new List<Playlist>();
        while (r.Read()) result.Add(ReadPlaylist(r));
        return result;
    }

    public void SaveDirectPlaylist(ScanResult scan, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var playlist = WriteDirectPlaylist(tx, scan);
        WriteVideos(tx, playlist.Source!, playlist, scan.Videos, true, token);
        tx.Commit();
    }

    static Playlist WriteDirectPlaylist(SqliteTransaction tx, ScanResult scan)
    {
        if (!scan.Complete || scan.DirectPlaylist is not { Source: { } source } playlist || source.PlaylistId != playlist.Id)
            throw new InvalidDataException("Проверка плейлиста не завершена.");
        Execute(tx, """
            INSERT INTO Sources(Id,Name,DirectId,OwnerId) VALUES($source,$owner,$id,$ownerId)
            ON CONFLICT(Id) DO UPDATE SET Name=COALESCE(NULLIF(excluded.Name,''),Sources.Name),
                OwnerId=COALESCE(excluded.OwnerId,Sources.OwnerId);
            INSERT INTO Playlists(ChannelId,Id,Title,Thumbnail,Position) VALUES($source,$id,$title,$image,0)
            ON CONFLICT(ChannelId,Id) DO UPDATE SET Title=excluded.Title,
                Thumbnail=COALESCE(excluded.Thumbnail,Playlists.Thumbnail)
            """, ("$source", source.Id), ("$owner", source.Owner ?? ""), ("$ownerId", source.OwnerId),
            ("$id", playlist.Id), ("$title", playlist.Title), ("$image", playlist.Thumbnail));
        return playlist;
    }

    public void SavePlaylists(string channelId, IReadOnlyList<Playlist> playlists, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Execute(tx, "UPDATE Playlists SET Position=-1 WHERE ChannelId=$id AND Id NOT IN ($shorts,$streams)",
            ("$id", channelId), ("$shorts", Playlist.ShortsId), ("$streams", Playlist.StreamsId));
        for (int i = 0; i < playlists.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var p = playlists[i];
            if (p.IsChannelTab) throw new InvalidDataException("Вкладки канала обновляются отдельно.");
            Execute(tx, """
                INSERT INTO Playlists(ChannelId,Id,Title,Thumbnail,Position) VALUES($channel,$id,$title,$image,$position)
                ON CONFLICT(ChannelId,Id) DO UPDATE SET Title=excluded.Title, Position=excluded.Position,
                    Thumbnail=COALESCE(excluded.Thumbnail,Playlists.Thumbnail)
                """, ("$channel", channelId), ("$id", p.Id), ("$title", p.Title), ("$image", p.Thumbnail), ("$position", i));
        }
        // A missing entry in the public directory must not erase a monitored playlist.
        using var removed = Command(tx, """
            DELETE FROM Playlists WHERE ChannelId=$id AND Position=-1 AND NOT EXISTS
            (SELECT 1 FROM Watches w WHERE w.ChannelId=$id AND w.PlaylistId=Playlists.Id)
            """, ("$id", channelId));
        if (removed.ExecuteNonQuery() > 0) RemoveOrphans(tx);
        Execute(tx, "UPDATE Sources SET PlaylistsUpdated=unixepoch() WHERE Id=$id", ("$id", channelId));
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public bool TabLoaded(string channelId, string tabId)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT 1 FROM Playlists WHERE ChannelId=$c AND Id=$s AND Updated IS NOT NULL",
            ("$c", channelId), ("$s", tabId));
        return cmd.ExecuteScalar() != null;
    }

    internal Channel? ShortsChannel(string videoId)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT c.Id,c.Name,c.Avatar FROM VideoLinks l JOIN Channels c ON c.Id=l.ChannelId
            WHERE l.VideoId=$id AND l.PlaylistId=$shorts LIMIT 1
            """, ("$id", videoId), ("$shorts", Playlist.ShortsId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader[2] as string) : null;
    }

    // Keep an independent list, profile and watch under the channel's existing foreign keys.
    static void EnsureTab(SqliteTransaction tx, string channelId, Playlist tab) =>
        Execute(tx, """
            INSERT OR IGNORE INTO Playlists(ChannelId,Id,Title,Position)
            SELECT Id,$id,$title,0 FROM Channels WHERE Id=$channel
            """, ("$channel", channelId), ("$id", tab.Id), ("$title", tab.Title));

    public void SavePage(Page page, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        UpsertChannel(tx, page.Channel);
        WriteVideos(tx, page.Channel, null, page.Videos, !page.HasMore, token);
        tx.Commit();
    }

    public void ReplaceVideos(Channel channel, Playlist? playlist, IReadOnlyList<Video> videos, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        WriteVideos(tx, channel, playlist, videos, true, token);
        tx.Commit();
    }

    static void WriteVideos(SqliteTransaction db, CatalogSource channel, Playlist? playlist,
        IReadOnlyList<Video> videos, bool complete, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (playlist is { IsChannelTab: true })
        {
            if (!complete || channel is not Channel || playlist.TabChannelId != channel.Id)
                throw new InvalidDataException("Вкладка не соответствует каналу.");
            EnsureTab(db, channel.Id, playlist);
        }
        if (videos.Count == 0 && complete)
        {
            using var previous = Command(db, "SELECT 1 FROM VideoLinks WHERE ChannelId=$c AND PlaylistId IS $p LIMIT 1",
                ("$c", channel.Id), ("$p", playlist?.Id));
            if (previous.ExecuteScalar() != null)
                throw new InvalidDataException("Получен пустой ответ. Предыдущий список сохранён.");
        }
        // A partial page only writes new positions before the current head of the list.
        long position = 0;
        if (complete)
            Execute(db, """
                CREATE TEMP TABLE IF NOT EXISTS OldLinks(VideoId TEXT PRIMARY KEY) WITHOUT ROWID;
                DELETE FROM OldLinks;
                INSERT INTO OldLinks SELECT VideoId FROM VideoLinks WHERE ChannelId=$channel AND PlaylistId IS $playlist;
                DELETE FROM VideoLinks WHERE ChannelId=$channel AND PlaylistId IS $playlist
                """,
                ("$channel", channel.Id), ("$playlist", playlist?.Id));
        else
        {
            using var head = Command(db, "SELECT MIN(Position) FROM VideoLinks WHERE ChannelId=$channel AND PlaylistId IS NULL",
                ("$channel", channel.Id));
            position = (head.ExecuteScalar() as long? ?? 0) - videos.Count;
        }

        using var upsert = Command(db, """
            INSERT INTO Videos(Id,Title,Seconds,Thumbnail,Views,LiveStatus,Author,SearchText,Published,AuthorId)
            VALUES($id,$title,$seconds,$image,$views,$live,$author,$search,$published,$authorId)
            ON CONFLICT(Id) DO UPDATE SET Title=excluded.Title, Seconds=COALESCE(excluded.Seconds,Videos.Seconds),
                Thumbnail=COALESCE(excluded.Thumbnail,Videos.Thumbnail), Views=COALESCE(excluded.Views,Videos.Views),
                LiveStatus=CASE
                    WHEN Videos.LiveStatus='was_live' AND excluded.LiveStatus IS NULL THEN Videos.LiveStatus
                    WHEN NOT $streamTab AND Videos.LiveStatus IS NOT NULL AND
                        (excluded.LiveStatus IS NULL OR excluded.LiveStatus IN ('not_live','was_live')) AND
                        EXISTS(SELECT 1 FROM VideoLinks WHERE VideoId=Videos.Id AND PlaylistId=$streams)
                        THEN Videos.LiveStatus
                    ELSE excluded.LiveStatus END,
                Author=COALESCE(excluded.Author,Videos.Author),
                Published=COALESCE(excluded.Published,Videos.Published), AuthorId=COALESCE(excluded.AuthorId,Videos.AuthorId),
                SearchText=CASE WHEN excluded.Author IS NULL AND Videos.Author IS NOT NULL
                    THEN excluded.SearchText || ' ' || normalize_author(Videos.Author) ELSE excluded.SearchText END
            """);
        upsert.Parameters.AddWithValue("$streams", Playlist.StreamsId);
        upsert.Parameters.AddWithValue("$streamTab", playlist is { IsStreams: true });
        db.Connection!.CreateFunction<string, string>("normalize_author", Normalize);
        foreach (var name in new[] { "$id", "$title", "$seconds", "$image", "$views", "$live", "$author", "$search", "$published", "$authorId" })
            upsert.Parameters.AddWithValue(name, DBNull.Value);
        using var link = Command(db, """
            INSERT OR REPLACE INTO VideoLinks(ChannelId,PlaylistId,VideoId,Position) VALUES($channel,$playlist,$id,$pos)
            """, ("$channel", channel.Id), ("$playlist", playlist?.Id), ("$id", ""), ("$pos", 0));
        foreach (var v in videos.DistinctBy(v => v.Id))
        {
            token.ThrowIfCancellationRequested();
            var author = v.Author ?? (playlist is null or { IsChannelTab: true } ? channel.Name : null);
            upsert.Parameters["$id"].Value = v.Id;
            upsert.Parameters["$title"].Value = v.Title;
            upsert.Parameters["$seconds"].Value = (object?)v.Seconds ?? DBNull.Value;
            upsert.Parameters["$image"].Value = (object?)v.Thumbnail ?? DBNull.Value;
            upsert.Parameters["$views"].Value = (object?)v.Views ?? DBNull.Value;
            var status = playlist is { IsStreams: true } && v.LiveStatus is null or "not_live"
                ? Video.UnknownStream : v.LiveStatus;
            upsert.Parameters["$live"].Value = (object?)status ?? DBNull.Value;
            upsert.Parameters["$author"].Value = (object?)author ?? DBNull.Value;
            upsert.Parameters["$published"].Value = (object?)v.Published?.DayNumber ?? DBNull.Value;
            upsert.Parameters["$authorId"].Value = (object?)v.AuthorId ?? DBNull.Value;
            upsert.Parameters["$search"].Value = Normalize($"{v.Title} {author} {v.Id}");
            upsert.ExecuteNonQuery();
            link.Parameters["$id"].Value = v.Id;
            link.Parameters["$pos"].Value = position++;
            link.ExecuteNonQuery();
        }

        if (playlist == null)
            Execute(db, "UPDATE Sources SET Updated=unixepoch(),Complete=$complete WHERE Id=$channel",
                ("$complete", complete), ("$channel", channel.Id));
        else
            Execute(db, "UPDATE Playlists SET Updated=unixepoch() WHERE ChannelId=$channel AND Id=$playlist",
                ("$channel", channel.Id), ("$playlist", playlist.Id));
        if (complete)
            Execute(db, """
                DELETE FROM Videos WHERE Id IN (SELECT VideoId FROM OldLinks)
                AND NOT EXISTS(SELECT 1 FROM VideoLinks WHERE VideoId=Videos.Id)
                AND NOT EXISTS(SELECT 1 FROM News WHERE VideoId=Videos.Id);
                DELETE FROM OldLinks
                """);
        token.ThrowIfCancellationRequested();
    }

    static string Normalize(string text) => text.Normalize(NormalizationForm.FormKC).ToUpperInvariant().Replace('Ё', 'Е');

    public VideoResults Search(string? channelId, string? playlistId, string query, int limit,
        bool feed = false, bool unreadOnly = false, bool hideSaved = false, int offset = 0,
        int? knownTotal = null, CancellationToken token = default, bool exactId = false)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
        using var command = Command(tx, "");
        string columns = "v.Id,Title,Seconds,Thumbnail,Views,LiveStatus,Author,Published,AuthorId";
        var from = new StringBuilder();
        string count;
        if (feed)
        {
            columns += ",n.Added,n.Unread,(SELECT group_concat(s.Label,'  ·  ') FROM NewsSources s WHERE s.VideoId=v.Id)";
            from.Append(" FROM News n JOIN Videos v ON n.VideoId=v.Id WHERE 1");
            if (unreadOnly) from.Append(" AND n.Unread=1");
            count = "SELECT COUNT(*) FROM News" + (unreadOnly ? " WHERE Unread=1" : "");
        }
        else if (channelId != null)
        {
            from.Append(" FROM VideoLinks l JOIN Videos v ON l.VideoId=v.Id WHERE l.ChannelId=$channel AND l.PlaylistId IS $playlist");
            command.Parameters.AddWithValue("$channel", channelId);
            command.Parameters.AddWithValue("$playlist", (object?)playlistId ?? DBNull.Value);
            count = "SELECT COUNT(*) FROM VideoLinks WHERE ChannelId=$channel AND PlaylistId IS $playlist";
        }
        else
        {
            from.Append(" FROM Videos v WHERE EXISTS(SELECT 1 FROM VideoLinks l WHERE l.VideoId=v.Id)");
            // Only feed entries survive the removal of their last catalog link.
            count = """
                SELECT (SELECT COUNT(*) FROM Videos) - COUNT(*) FROM News n
                WHERE NOT EXISTS(SELECT 1 FROM VideoLinks l WHERE l.VideoId=n.VideoId)
                """;
        }

        if (hideSaved) from.Append(" AND NOT EXISTS(SELECT 1 FROM Downloads d WHERE d.VideoId=v.Id AND d.State='Completed')");
        if (exactId)
        {
            from.Append(" AND v.Id=$videoId");
            command.Parameters.AddWithValue("$videoId", query);
        }
        else
        {
            int i = 0;
            foreach (var word in Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct())
            {
                var parameter = "$word" + i++;
                from.Append(" AND instr(v.SearchText,").Append(parameter).Append(")>0");
                command.Parameters.AddWithValue(parameter, word);
            }
        }
        // Count and return the page from one consistent snapshot, without sorting the entire catalog.
        command.CommandText = query.Length > 0 || exactId || hideSaved ? "SELECT COUNT(*)" + from : count;
        int total = knownTotal ?? Convert.ToInt32(command.ExecuteScalar());
        token.ThrowIfCancellationRequested();
        var order = feed ? "n.Added DESC,n.rowid DESC" : channelId == null ? "v.rowid" : "l.Position";
        command.CommandText = $"SELECT {columns}{from} ORDER BY {order} LIMIT $limit OFFSET $offset";
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var r = command.ExecuteReader();
        var videos = new List<Video>();
        while (r.Read())
        {
            token.ThrowIfCancellationRequested();
            videos.Add(new Video(r.GetString(0), r.GetString(1), r[2] as long?, r[3] as string,
                r[4] as long?, r[5] as string, r[6] as string)
            {
                Published = r.IsDBNull(7) ? null : DateOnly.FromDayNumber(r.GetInt32(7)),
                AuthorId = r[8] as string,
                NewsSource = feed ? r[11] as string : null,
                Unread = feed && r.GetBoolean(10),
                Discovered = feed ? DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(9)) : null
            });
        }
        return new VideoResults(videos, total);
    }
}
