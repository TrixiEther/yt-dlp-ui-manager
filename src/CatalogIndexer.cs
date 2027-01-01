using System.IO;

namespace YtDlpManager;

// Scheduling and notifications stay on the UI thread. YouTube and SQLite work does not.
internal sealed class CatalogIndexer(CatalogStore store, YtDlp engine)
{
    readonly SemaphoreSlim slot = new(1);
    readonly Dictionary<string, CancellationTokenSource> jobs = [];

    public event Action<string>? Progress;
    public event Action<string>? Changed;
    public event Action<string>? Indexed;
    public event Action<string>? Failed;
    internal DiagnosticLog? Log { get; init; }

    public bool Contains(string channelId) => jobs.ContainsKey(channelId);

    public void Cancel(string channelId)
    {
        if (jobs.Remove(channelId, out var job)) job.Cancel();
    }

    public void CancelAll()
    {
        foreach (var job in jobs.Values) job.Cancel();
        jobs.Clear();
    }

    public async Task EnqueueAsync(Channel channel, bool refreshPlaylists = false)
    {
        using var job = new CancellationTokenSource();
        if (!jobs.TryAdd(channel.Id, job)) return;
        var token = job.Token;
        try
        {
            await slot.WaitAsync(token);
            try
            {
                var state = store.State(channel.Id);
                if (state.Updated == null)
                {
                    Progress?.Invoke("Канал · " + channel.Name);
                    var page = await engine.ReadInitialPageAsync(channel.Url, token);
                    if (page.Channel.Id != channel.Id) throw new InvalidDataException("Сменился ID канала.");
                    await Task.Run(() => store.SavePage(page, token), token);
                    token.ThrowIfCancellationRequested();
                    channel = page.Channel;
                    state = store.State(channel.Id);
                    Changed?.Invoke(channel.Id);
                }
                if (!state.HasPlaylists || refreshPlaylists)
                {
                    Progress?.Invoke("Плейлисты · " + channel.Name);
                    try
                    {
                        var lists = await engine.ReadPlaylistsAsync(channel, token);
                        await Task.Run(() => store.SavePlaylists(channel.Id, lists, token), token);
                        token.ThrowIfCancellationRequested();
                        Changed?.Invoke(channel.Id);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        Log?.Error(Area.Catalog, ex);
                        Failed?.Invoke($"{channel.Name} · Плейлисты. {ex.Message}");
                    }
                }
                if (!state.Complete)
                {
                    Progress?.Invoke("Видео · " + channel.Name);
                    var progress = new Progress<int>(n =>
                    {
                        if (!token.IsCancellationRequested && jobs.GetValueOrDefault(channel.Id) == job)
                            Progress?.Invoke($"{channel.Name} · {n} видео");
                    });
                    var videos = await engine.ReadVideosAsync(channel, null, progress, token);
                    await Task.Run(() => store.ReplaceVideos(channel, null, videos, token), token);
                    Log?.Write(Area.Catalog, Activity.Complete);
                    token.ThrowIfCancellationRequested();
                    Changed?.Invoke(channel.Id);
                }
                Indexed?.Invoke(channel.Id);
            }
            finally { slot.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log?.Error(Area.Catalog, ex);
            if (!token.IsCancellationRequested) Failed?.Invoke($"{channel.Name} · {ex.Message}");
        }
        finally
        {
            if (jobs.GetValueOrDefault(channel.Id) == job) jobs.Remove(channel.Id);
            if (jobs.Count == 0) Progress?.Invoke("");
        }
    }
}
