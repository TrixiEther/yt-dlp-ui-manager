using System.IO;
using Microsoft.Data.Sqlite;
using YtDlpManager;

static class CollectionChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    internal static Video Video(int i) => new($"Ab_{i:00000000}", $"Лекция {i}", 90, null, null, null);

    internal static string FileFor(string folder, int i)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"Другое название [{Video(i).Id}].mp4");
        File.WriteAllText(path, "fixture");
        return path;
    }

    internal static void Run(string root)
    {
        string path = Path.Combine(root, "collections"), media = Path.Combine(path, "Архив");
        var db = new CatalogStore(path);
        var channel = new Channel("UC0000000000000000000001", "Лекции");
        var second = new Channel("UC0000000000000000000002", "Подборки");
        var playlist = new Playlist("PL123", "Курс", null);
        db.Initialize([channel, second]);
        db.SavePlaylists(channel.Id, [playlist], default);
        var videos = Enumerable.Range(1, 227).Select(Video).ToList();
        db.ReplaceVideos(channel, null, videos, default);
        db.ReplaceVideos(second, null, [Video(228)], default);
        db.ReplaceVideos(channel, playlist, [Video(2), Video(221), Video(228)], default);
        using (var c = new SqliteConnection("Data Source=" + Path.Combine(path, "catalog.db")))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = Program.RestoreV6 + "DROP TABLE ChannelFolders;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        db.Initialize([]);
        Check(db.ChannelFolders().Count == 0 && db.CollectionStats()[channel.Id] == new ChannelStats(227, 0),
            "Existing catalog migration, unique channel totals without playlist guests");
        var link = new ChannelFolder(media, true);
        db.SetChannelFolder(channel.Id, link);
        var reopened = new CatalogStore(path);
        reopened.Initialize([]);
        Check(reopened.ChannelFolders().Single().Value == link, "Per-channel folder and auto-scan survive restart");
        for (int i = 1; i <= 220; i++) FileFor(i % 2 == 0 ? media : Path.Combine(media, "Курс"), i);
        FileFor(media, 228);
        FileFor(media, 229);
        File.WriteAllText(Path.Combine(media, $"Поток [{Video(1).Id}].f625.mp4"), "stream");
        var preview = db.PreviewFolder(media, channel.Id, default);
        Check(preview.Files.Count == 223 && preview.NewCount == 220
            && preview.Files.Count(x => x.Kind == MatchKind.Outside) == 2
            && preview.Files.Count(x => x.Kind == MatchKind.Skipped) == 1
            && db.Jobs().Count == 0, "Recursive channel preview excludes guests and streams without touching history");
        var chosen = preview.Files.Where(x => x.CanImport).Select(x => x.VideoId!).ToHashSet();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { db.PreviewFolder(media, channel.Id, cancel.Token); throw new Exception("Expected scan cancellation"); }
        catch (OperationCanceledException) { }
        try { db.Import(preview, chosen, cancel.Token); throw new Exception("Expected import cancellation"); }
        catch (OperationCanceledException) { }
        Check(db.Jobs().Count == 0, "Cancelled preview and import do not write history");
        Check(db.Import(preview, new HashSet<string> { Video(1).Id, Video(228).Id }, default) == 1 &&
            db.Jobs().Single() is { Imported: true, CanOpen: true } && db.Import(preview, chosen, default) == 219 &&
            db.Import(preview, chosen, default) == 0, "Import only selected eligible IDs and protect repeated previews");
        var stats = db.CollectionStats();
        Check(stats[channel.Id] is { Saved: 220, Total: 227, Remaining: 7 } && Math.Round(stats[channel.Id].Percent, 1) == 96.9 &&
            stats[second.Id] is { Saved: 0, Remaining: 1 }, "Collection progress matches confirmed history per channel");
        Check(db.Search(channel.Id, null, "", 3, hideSaved:true) is { Total: 7, Rows.Count: 3 } &&
            db.Search(channel.Id, null, "ЛЕКЦИЯ", 5, hideSaved:true, offset:3).Rows.Select(x => x.Id).SequenceEqual(videos.Skip(223).Select(x => x.Id))
            && db.Search(null, null, "", 10, hideSaved:true).Total == 8
            && db.Search(channel.Id, playlist.Id, "", 10, hideSaved:true).Total == 2,
            "Unsaved filter applies before search, counts and pagination across all views");
        Check(db.Enqueue([Video(1),Video(2)], path, channel, null).Skipped == 2 &&
            db.PreviewFolder(media, null, default).NewCount == 2, "Confirmed matches suppress repeat downloads, global scan includes outside IDs");

        var changed = FileFor(media, 221);
        var missing = FileFor(media, 222);
        FileFor(media, 223);
        FileFor(media, 224);
        FileFor(Path.Combine(media, "Второй"), 224);
        File.WriteAllText(Path.Combine(media, $"Регистр [{Video(225).Id.ToUpperInvariant()}].webm"), "case");
        File.WriteAllText(Path.Combine(media, $"Пустой [{Video(226).Id}].mkv"), "");
        File.WriteAllText(Path.Combine(media, $"Часть [{Video(227).Id}].mp4.part"), "part");
        File.WriteAllText(Path.Combine(media, "Лекция 227.mp4"), "no id");
        var stale = db.PreviewFolder(media, channel.Id, default);
        Check(stale.NewCount == 4 && stale.Files.Count(x => x.Kind == MatchKind.Protected) == 220,
            "Case-sensitive IDs, duplicate files, empty files, partial downloads and title-only matches");
        File.AppendAllText(changed, "new bytes");
        File.Move(missing, missing + ".moved");
        db.Enqueue([Video(223)], path, channel, null);
        db.ReplaceVideos(channel, null, videos.Where(v => v.Id != Video(224).Id).ToList(), default);
        var all = videos.Select(v => v.Id).ToHashSet();
        Check(db.Import(stale, all, default) == 0, "Preview rechecks replacements, missing files, queued IDs and channel membership");
        db.SetChannelFolder(channel.Id, null);
        Check(!db.ChannelFolders().ContainsKey(channel.Id) && db.CollectionStats()[channel.Id].Saved == 220 &&
            Directory.Exists(media), "Unlink preserves downloads and files");
        db.SetChannelFolder(channel.Id, link);
        db.Remove(channel.Id);
        Check(db.ChannelFolders().Count == 0 && db.Jobs().Count(j => j.Imported) == 220,
            "Removing a channel clears its binding but keeps download history");
    }
}
