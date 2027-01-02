using System.IO;

namespace YtDlpManager;

internal delegate Task<ScanResult> ScanSource(Watch watch, bool full, CancellationToken token);

// The dispatcher owns the queue. Network requests run one at a time, even after sleep.
internal sealed class UpdateMonitor(CatalogStore store, ScanSource scan, Func<DateTimeOffset> clock)
{
    readonly Dictionary<long, bool> pending = [];
    CancellationTokenSource? active;
    bool stopped;
    public long? Current { get; private set; }
    public Task Idle { get; private set; } = Task.CompletedTask;
    public event Action? Changed;
    public event Action<Watch, CheckResult>? Completed;
    public event Action<string>? Failed;
    public event Action<int, string>? Alert;
    public event Action? SweepFinished;
    internal DiagnosticLog? Log { get; init; }

    public static ScanSource YouTubeScan(CatalogStore store, YtDlp engine) => async (watch, full, token) =>
    {
        if (watch.Source is PlaylistSource direct)
            return await engine.ReadPlaylistAsync(direct.PlaylistId, token);
        var channel = (Channel)watch.Source;
        if (watch.Playlist is { IsChannelTab: true } tab)
            return new(await StreamRecordings.ReadTabAsync(store, engine, channel, tab, token), true);
        if (watch.Playlist == null)
        {
            var page = await engine.ReadPageAsync(channel.Url, token);
            if (page.Channel.Id != channel.Id) throw new InvalidDataException("Сменился ID канала.");
            channel = page.Channel;
            if (!page.HasMore) return new(page.Videos, true, channel);
            if (!full && store.Overlaps(watch.Id, page.Videos)) return new(page.Videos, false, channel);
        }
        var videos = await engine.ReadVideosAsync(channel, watch.Playlist, new Progress<int>(), token);
        return new(videos, true, watch.Playlist == null ? channel : null);
    };

    public void Schedule(bool force = false, long? only = null)
    {
        if (stopped) return;
        var now = clock();
        foreach (var watch in store.Watches().OrderBy(w => w.NextCheck))
        {
            if (only != null && watch.Id != only || Current == watch.Id || (!force && watch.NextCheck > now)) continue;
            pending[watch.Id] = force || pending.GetValueOrDefault(watch.Id);
        }
        if (pending.Count != 0 && Idle.IsCompleted) Idle = RunAsync();
    }

    public void Cancel(long id)
    {
        pending.Remove(id);
        if (id == Current) active?.Cancel();
    }

    public Task StopAsync()
    {
        stopped = true;
        pending.Clear();
        active?.Cancel();
        return Idle;
    }

    async Task RunAsync()
    {
        await Task.Yield();
        int alerts = 0;
        string first = "";
        try
        {
            while (!stopped && pending.Count > 0)
            {
                var (id, force) = pending.First();
                pending.Remove(id);
                var watch = store.Watches().Find(w => w.Id == id);
                if (watch == null || (!force && watch.NextCheck > clock())) continue;
                Current = id;
                using var cts = new CancellationTokenSource();
                active = cts;
                Changed?.Invoke();
                try
                {
                    bool full = force || watch.LastFull == null || clock() - watch.LastFull >= TimeSpan.FromDays(1);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(15));
                    ScanResult response;
                    try { response = await scan(watch, full, timeout.Token); }
                    catch (OperationCanceledException) when (!cts.IsCancellationRequested && timeout.IsCancellationRequested)
                    {
                        throw new TimeoutException("Время проверки истекло. Предыдущий каталог сохранён.");
                    }
                    var time = clock();
                    var result = await Task.Run(() => store.ApplyCheck(watch, response, time, cts.Token), cts.Token);
                    Log?.Write(Area.Monitor, Activity.Complete, number: watch.Id);
                    if (result.Alerts != 0)
                    {
                        if (alerts == 0) first = $"{watch.Name} · {result.Title}";
                        alerts += result.Alerts;
                    }
                    Completed?.Invoke(watch, result);
                }
                catch (Exception) when (cts.IsCancellationRequested) { }
                catch (OperationCanceledException) when (!store.Watches().Any(w => w.Id == id)) { }
                catch (Exception ex)
                {
                    store.CheckFailed(id, ex.Message, clock());
                    Log?.Write(Area.Monitor, Activity.Retry, Failures.From(ex), id);
                    Failed?.Invoke($"{watch.Name} · {ex.Message}");
                }
                finally
                {
                    Current = null;
                    active = null;
                    Changed?.Invoke();
                }
            }
        }
        catch (Exception ex) { if (!stopped) Failed?.Invoke(ex.Message); }
        if (!stopped && alerts > 0) Alert?.Invoke(alerts, first);
        if (!stopped) SweepFinished?.Invoke();
    }
}
