using System.IO;

namespace YtDlpManager;

internal delegate Task<string> DownloadFile(DownloadJob job, IProgress<Transfer> progress, CancellationToken token);

// Owned by the window's dispatcher. Disk probes and the actual transfer run outside the UI thread.
internal sealed class DownloadQueue : IDisposable
{
    readonly CatalogStore store;
    readonly DownloadFile download;
    readonly Func<DateTimeOffset> localTime;
    readonly Func<string, long?> freeSpace;
    readonly FileStream lease;
    CancellationTokenSource? active;
    bool stopping, cancelled;

    public DownloadJob? Current { get; private set; }
    public Task Idle { get; private set; } = Task.CompletedTask;
    public bool Paused => store.Paused;
    public event Action? Changed;
    public event Action<Transfer>? Progress;
    public event Action<string>? Faulted;

    public DownloadQueue(CatalogStore store, string directory, DownloadFile download,
        Func<DateTimeOffset>? localTime = null, Func<string, long?>? freeSpace = null)
    {
        this.store = store;
        this.download = download;
        this.localTime = localTime ?? (() => DateTimeOffset.Now);
        this.freeSpace = freeSpace ?? DiskSpace.Available;
        // Only the owner may recover a Running job. A second window cannot reset a live download.
        lease = new FileStream(Path.Combine(directory, "queue.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    public void Start()
    {
        var interrupted = store.Jobs().SingleOrDefault(j => j.State == DownloadState.Running);
        if (interrupted != null)
        {
            store.Paused = true;
            store.Finish(interrupted, DownloadState.Queued);
        }
        Changed?.Invoke();
        Idle = RunAsync(interrupted);
    }

    public void Wake()
    {
        if (!stopping && Idle.IsCompleted) Idle = RunAsync();
    }

    public void SetPaused(bool paused)
    {
        store.Paused = paused;
        Changed?.Invoke();
        if (!paused) Wake();
    }

    public void Cancel(DownloadJob job)
    {
        if (Current?.Id == job.Id)
        {
            cancelled = true;
            active?.Cancel();
        }
        else
        {
            store.Finish(job, DownloadState.Cancelled);
            Changed?.Invoke();
        }
    }

    public async Task StopAsync()
    {
        stopping = true;
        if (Current != null)
        {
            store.Paused = true;
            active?.Cancel();
        }
        await Idle;
    }

    async Task RunAsync(DownloadJob? interrupted = null)
    {
        await Task.Yield();
        try
        {
            // A crash between after_move and the commit can leave a complete file on disk.
            if (interrupted != null)
            {
                var file = await Task.Run(() => DownloadPaths.FindExisting(interrupted));
                if (file != null && store.Jobs().Any(j => j.Id == interrupted.Id && j.State == DownloadState.Queued))
                {
                    store.Finish(interrupted with { State = DownloadState.Queued }, DownloadState.Completed, file);
                    Changed?.Invoke();
                }
            }
            while (!stopping && store.TakeNext(localTime()) is { } job)
            {
                Current = job;
                using var cts = new CancellationTokenSource();
                active = cts;
                cancelled = false;
                Changed?.Invoke();
                var progress = new Progress<Transfer>(value =>
                {
                    if (Current?.Id == job.Id && !cts.IsCancellationRequested)
                        Progress?.Invoke(value);
                });
                try
                {
                    var existing = await Task.Run(() => DownloadPaths.FindExisting(job), cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    var file = existing ?? await Task.Run(() => DiskSpace.GuardAsync(job,
                        token => job.Schedule?.Allows(localTime()) == false
                            ? throw new WindowClosedException() : download(job, progress, token),
                        freeSpace, TimeSpan.FromSeconds(2), cts.Token), cts.Token);
                    store.Finish(job, DownloadState.Completed, file, imported: existing != null);
                }
                catch (WindowClosedException)
                {
                    store.Finish(job, DownloadState.Queued);
                }
                catch (DiskWaitException ex)
                {
                    store.Finish(job, cancelled ? DownloadState.Cancelled : DownloadState.Queued,
                        error: cancelled ? null : ex.Message, retry: localTime().AddMinutes(5));
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    store.Finish(job, cancelled ? DownloadState.Cancelled : DownloadState.Queued);
                }
                catch (Exception ex)
                {
                    store.Finish(job, DownloadState.Failed, error: ex.Message);
                }
                finally
                {
                    Current = null;
                    active = null;
                    Changed?.Invoke();
                }
            }
        }
        catch (Exception ex) { Faulted?.Invoke(ex.Message); }
    }

    public void Dispose() => lease.Dispose();

    sealed class WindowClosedException : Exception;
}
