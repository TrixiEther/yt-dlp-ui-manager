using System.Text.Json;

namespace YtDlpManager;

internal sealed record PreviewState(DownloadJob? Job, bool InCatalog, bool Followed);
internal sealed record PreviewResult(bool Added, Channel? AddedChannel = null, long? WatchId = null);

internal sealed partial class CatalogStore
{
    public PreviewState PreviewStateFor(SingleVideo item)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var job = Protected(tx, item.Video.Id) ??
            One(tx, "VideoId=$v ORDER BY Id DESC", ("$v", item.Video.Id));
        if (item.Author == null) return new(job, false, false);
        using var cmd = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM Watches WHERE ChannelId=$id AND PlaylistId=$tab)
            FROM Channels WHERE Id=$id
            """, ("$id", item.Author.Id), ("$tab", item.Playlist is { IsChannelTab: true } tab ? tab.Id : ""));
        var follows = cmd.ExecuteScalar();
        return new(job, follows != null, follows is 1L);
    }

    public DownloadJob PreviewVideo(SingleVideo item, string root, DownloadProfile profile)
    {
        profile.Arguments();
        return PreviewJob(item.Video, root, item.Source, item.Playlist) with { Profile = profile };
    }

    // Queue reservation, opt-in channel and watch succeed or roll back together.
    // A competing import or automatic download must not trigger the optional actions.
    public PreviewResult ConfirmVideo(SingleVideo item, string root, DownloadProfile profile,
        bool addChannel = false, bool follow = false)
    {
        root = DownloadPaths.Root(root);
        profile.Arguments();
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (Protected(tx, item.Video.Id) != null) return new(false);
        if (!ReadyForQueue(tx, item.Video, item.Playlist))
            throw new InvalidOperationException(item.Video.UnavailableReason ?? "Проверьте готовность записи ещё раз.");
        Channel? added = null;
        long? watch = null;
        if (addChannel || follow)
        {
            var author = item.Author ?? throw new InvalidOperationException("Не удалось определить канал автора.");
            using var exists = Command(tx, "SELECT 1 FROM Channels WHERE Id=$id", ("$id", author.Id));
            if (exists.ExecuteScalar() == null)
            {
                if (!addChannel) throw new InvalidOperationException("Сначала выберите добавление канала.");
                UpsertChannel(tx, author);
                added = author;
            }
            if (follow) watch = Follow(tx, author.Id, item.Playlist is { IsChannelTab: true } tab ? tab.Id : null, DateTimeOffset.UtcNow);
        }
        InsertJob(tx, item.Video, root, item.Source, item.Playlist, JsonSerializer.Serialize(profile));
        tx.Commit();
        return new(true, added, watch);
    }
}
