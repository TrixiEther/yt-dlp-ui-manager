using System.IO;
using Microsoft.Data.Sqlite;

namespace YtDlpManager;

internal sealed record ChannelFolder(string Directory, bool AutoScan);
internal sealed record ChannelStats(int Total, int Saved)
{
    public int Remaining => Total - Saved;
    public double Percent => Total == 0 ? 0 : 100d * Saved / Total;
    public string Summary => $"Скачано {Saved} из {Total}   ·   Осталось {Remaining}   ·   {Percent:0.#}%";
}

internal enum MatchKind { New, Protected, Outside, Skipped }

internal sealed record MediaMatch(string FilePath, string Title, string? VideoId, MatchKind Kind,
    string Reason, long Bytes = 0, long Modified = 0)
{
    public string FileName => Path.GetFileName(FilePath);
    public bool CanImport => Kind == MatchKind.New;
}

internal sealed record FolderPreview(string Directory, string? ChannelId, List<MediaMatch> Files)
{
    public int NewCount { get; } = Files.Count(m => m.CanImport);
}

internal sealed partial class CatalogStore
{
    internal Dictionary<string, ChannelFolder> ChannelFolders()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT ChannelId, Directory, AutoScan FROM ChannelFolders");
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<string, ChannelFolder>();
        while (r.Read()) result.Add(r.GetString(0), new(r.GetString(1), r.GetBoolean(2)));
        return result;
    }

    internal void SetChannelFolder(string channelId, ChannelFolder? folder)
    {
        using var db = Open();
        using var cmd = folder == null
            ? Command(db, "DELETE FROM ChannelFolders WHERE ChannelId=$id", ("$id", channelId))
            : Command(db, """
                INSERT INTO ChannelFolders(ChannelId,Directory,AutoScan) VALUES($id,$path,$auto)
                ON CONFLICT(ChannelId) DO UPDATE SET Directory=excluded.Directory, AutoScan=excluded.AutoScan
                """, ("$id", channelId), ("$path", DownloadPaths.Root(folder.Directory)), ("$auto", folder.AutoScan));
        cmd.ExecuteNonQuery();
    }

    // Only the channel's own video list contributes to its totals, never playlist duplicates or guests.
    internal Dictionary<string, ChannelStats> CollectionStats()
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT c.Id,COUNT(l.VideoId),SUM(EXISTS(
               SELECT 1 FROM Downloads d WHERE d.VideoId=l.VideoId AND d.State='Completed'
            ))
            FROM Channels c LEFT JOIN VideoLinks l ON l.ChannelId=c.Id AND l.PlaylistId IS NULL
            GROUP BY c.Id
            """);
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<string, ChannelStats>();
        while (r.Read()) result.Add(r.GetString(0), new(r.GetInt32(1), r.GetInt32(2)));
        return result;
    }

    internal FolderPreview PreviewFolder(string directory, string? channelId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        directory = DownloadPaths.Root(directory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Папка недоступна. Проверьте путь и подключение диска.");
        var files = new List<MediaMatch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var db = Open();
        using var lookup = Command(db, """
            SELECT (SELECT Title FROM Videos WHERE Id=$id),
                   $channel IS NULL OR EXISTS (SELECT 1 FROM VideoLinks
                       WHERE ChannelId=$channel AND (PlaylistId IS NULL OR PlaylistId IN ($shorts,$streams)) AND VideoId=$id),
                   (SELECT State FROM Downloads WHERE VideoId=$id AND State IN ('Completed','Queued','Running')
                       ORDER BY State='Completed', Id DESC LIMIT 1)
            """, ("$channel", channelId), ("$shorts", Playlist.ShortsId), ("$streams", Playlist.StreamsId));
        var videoId = lookup.Parameters.Add("$id", SqliteType.Text);
        foreach (var path in DownloadPaths.MediaFiles(directory, token))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (DownloadPaths.IdFromPath(path) is not string id)
            {
                files.Add(new(path, name, null, MatchKind.Skipped, "Нет [ID] перед расширением"));
                continue;
            }

            var file = new FileInfo(path);
            try
            {
                if (!file.Exists || file.Length == 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    files.Add(new(path, name, id, MatchKind.Skipped, "Пустой или недоступный файл"));
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                files.Add(new(path, name, id, MatchKind.Skipped, "Не удалось прочитать файл"));
                continue;
            }
            if (!seen.Add(id))
            {
                files.Add(new(path, name, id, MatchKind.Skipped, "Повтор ID в папке"));
                continue;
            }

            videoId.Value = id;
            using var r = lookup.ExecuteReader();
            r.Read();
            var title = r[0] as string ?? Path.GetFileNameWithoutExtension(path)[..^13].Trim();
            if (!r.GetBoolean(1))
                files.Add(new(path, name, id, MatchKind.Outside, "Нет в списке видео канала"));
            else if (r[2] is string state)
                files.Add(new(path, title, id, MatchKind.Protected, state == "Completed" ? "Уже в истории" : "В очереди"));
            else
                files.Add(new(path, title.Length == 0 ? id : title, id, MatchKind.New, "К импорту",
                    file.Length, file.LastWriteTimeUtc.Ticks));
        }
        token.ThrowIfCancellationRequested();
        return new(directory, channelId, files);
    }

    internal int Import(FolderPreview preview, IReadOnlySet<string> selected, CancellationToken token)
    {
        // The user can leave a preview open. Recheck files before acquiring a writer lock.
        List<MediaMatch> ready = [];
        foreach (var match in preview.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!match.CanImport || !selected.Contains(match.VideoId!)) continue;
            try
            {
                var file = new FileInfo(match.FilePath);
                if (file.Exists && file.Length == match.Bytes && file.LastWriteTimeUtc.Ticks == match.Modified
                    && (file.Attributes & FileAttributes.ReparsePoint) == 0 && DownloadPaths.IdFromPath(file.Name) == match.VideoId)
                    ready.Add(match);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        token.ThrowIfCancellationRequested();
        if (ready.Count == 0) return 0;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var add = Command(tx, """
            INSERT INTO Downloads(VideoId,Title,Thumbnail,Channel,Root,Folder,State,Ended,FilePath,Bytes,Imported,Author,Seconds,Published)
            SELECT $id,COALESCE((SELECT Title FROM Videos WHERE Id=$id),$title),
                (SELECT Thumbnail FROM Videos WHERE Id=$id),
                COALESCE((SELECT Name FROM Channels WHERE Id=$channel),
                         (SELECT Author FROM Videos WHERE Id=$id),'Локальный файл'),
                $folder,$folder,'Completed',unixepoch(),$path,$size,1,
                (SELECT Author FROM Videos WHERE Id=$id),(SELECT Seconds FROM Videos WHERE Id=$id),
                (SELECT Published FROM Videos WHERE Id=$id)
            WHERE ($channel IS NULL OR EXISTS(SELECT 1 FROM VideoLinks
                WHERE ChannelId=$channel AND VideoId=$id AND (PlaylistId IS NULL OR PlaylistId IN ($shorts,$streams))))
              AND NOT EXISTS(SELECT 1 FROM Downloads WHERE VideoId=$id AND State IN ('Completed','Running','Queued'))
            """, ("$channel", preview.ChannelId), ("$folder", preview.Directory), ("$shorts", Playlist.ShortsId), ("$streams", Playlist.StreamsId));
        var id = add.Parameters.Add("$id", SqliteType.Text);
        var title = add.Parameters.Add("$title", SqliteType.Text);
        var path = add.Parameters.Add("$path", SqliteType.Text);
        var size = add.Parameters.Add("$size", SqliteType.Integer);
        int imported = 0;
        foreach (var match in ready)
        {
            token.ThrowIfCancellationRequested();
            id.Value = match.VideoId!;
            title.Value = match.Title;
            path.Value = match.FilePath;
            size.Value = match.Bytes;
            imported += add.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return imported;
    }
}
