using System.IO;

namespace YtDlpManager;

internal sealed partial class CatalogStore
{
    internal Dictionary<string, string?> StreamStates(string channelId)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT v.Id,v.LiveStatus FROM VideoLinks l JOIN Videos v ON l.VideoId=v.Id
            WHERE l.ChannelId=$channel AND l.PlaylistId=$streams
            """, ("$channel", channelId), ("$streams", Playlist.StreamsId));
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, string?>();
        while (reader.Read()) result.Add(reader.GetString(0), reader[1] as string);
        return result;
    }

    internal Dictionary<string, string> PendingStreams()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT Id,LiveStatus FROM Videos WHERE LiveStatus IS NOT NULL AND LiveStatus NOT IN ('not_live','was_live')");
        using var reader = cmd.ExecuteReader();
        var pending = new Dictionary<string, string>();
        while (reader.Read()) pending.Add(reader.GetString(0), reader.GetString(1));
        return pending;
    }

    // Only update existing rows. The next subscription check still owns WatchSeen and notifications.
    internal void UpdateStreamStatus(Video video)
    {
        using var db = Open();
        using var cmd = Command(db, """
            UPDATE Videos SET LiveStatus=$status,Seconds=COALESCE($seconds,Seconds)
            WHERE Id=$id
            """, ("$status", video.LiveStatus), ("$seconds", video.Seconds), ("$id", video.Id));
        cmd.ExecuteNonQuery();
    }
}

internal static class StreamRecordings
{
    internal static async Task<List<Video>> ReadTabAsync(CatalogStore store, YtDlp engine, Channel channel,
        Playlist tab, CancellationToken token)
    {
        var items = await engine.ReadChannelTabAsync(channel, tab, token).ConfigureAwait(false);
        if (!tab.IsStreams) return items;
        var known = store.StreamStates(channel.Id);
        await VerifyAsync(items, channel.Id, known,
            (id, ct) => engine.ReadSingleAsync(id, ct, includePending: true, expectStream: true), token).ConfigureAwait(false);
        return items;
    }

    // The flat tab may say "was_live" while YouTube is still processing the recording.
    // Probe recent entries on first open, then only new or previously unfinished recordings.
    internal static async Task VerifyAsync(List<Video> items, string channelId, Dictionary<string, string?> known,
        Func<string, CancellationToken, Task<SingleVideo>> read, CancellationToken token)
    {
        int recent = 0;
        for (int i = 0; i < items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = items[i];
            if (entry.LiveStatus is not ("was_live" or Video.UnknownStream)) continue;
            // Do not turn a large archive with missing statuses into one network request per entry.
            var previous = known.GetValueOrDefault(entry.Id);
            if (++recent > 2 && (known.Count == 0 ||
                entry.LiveStatus == Video.UnknownStream && previous == Video.UnknownStream)) continue;
            if (previous == "was_live")
            {
                if (entry.LiveStatus == Video.UnknownStream) items[i] = entry with { LiveStatus = previous };
                continue;
            }

            try
            {
                var details = (await read(entry.Id, token).ConfigureAwait(false)).Video;
                if (details.Id != entry.Id || details.AuthorId != null && details.AuthorId != channelId)
                    throw new InvalidDataException("Сведения об эфире не соответствуют каналу.");
                items[i] = entry with
                {
                    LiveStatus = details.LiveStatus,
                    Seconds = details.Seconds ?? entry.Seconds,
                    Published = details.Published ?? entry.Published
                };
            }
            catch (EngineException ex) when (ex.Problem is Problem.Access or Problem.Format)
            {
                items[i] = entry with { LiveStatus = Video.UnknownStream };
            }
        }
    }
}
