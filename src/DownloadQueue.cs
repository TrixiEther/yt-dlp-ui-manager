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
    internal DiagnosticLog? Log { get; init; }
    readonly FileStream lease;
    CancellationTokenSource? active;
    bool stopping, cancelled;

    public DownloadJob? Current { get; private set; }
    public Task Idle { get; private set; } = Task.CompletedTask;
    public bool Paused => store.Paused;
    // Transient update barrier. Never persist this as the user's pause setting.
    internal bool HoldForUpdate { get; set; }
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
            Log?.Write(Area.Queue, Activity.Recover, number: interrupted.Id);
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
            Log?.Write(Area.Queue, Activity.Cancel, number: job.Id);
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
                    var queued = interrupted with { State = DownloadState.Queued };
                    try { store.Finish(queued, DownloadState.Completed, file); }
                    catch (InvalidDataException ex) { store.Finish(queued, DownloadState.Failed, error: ex.Message); }
                    Changed?.Invoke();
                }
            }
            while (!stopping && !HoldForUpdate && store.TakeNext(localTime()) is { } job)
            {
                Current = job;
                Log?.Write(Area.Queue, Activity.Start, number: job.Id);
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
                    Log?.Write(Area.Queue, Activity.Complete, number: job.Id);
                }
                catch (WindowClosedException)
                {
                    store.Finish(job, DownloadState.Queued);
                }
                catch (DiskWaitException ex)
                {
                    Log?.Write(Area.Queue, Activity.Retry, Problem.Disk, job.Id);
                    store.Finish(job, cancelled ? DownloadState.Cancelled : DownloadState.Queued,
                        error: cancelled ? null : ex.Message, retry: localTime().AddMinutes(5));
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    Log?.Write(Area.Queue, Activity.Cancel, number: job.Id);
                    store.Finish(job, cancelled ? DownloadState.Cancelled : DownloadState.Queued);
                }
                catch (Exception ex) when (job.NetworkAttempts < 3 && !cts.IsCancellationRequested &&
                    (Failures.Temporary(Failures.From(ex)) || Failures.From(ex) == Problem.RateLimit))
                {
                    var issue = Failures.From(ex);
                    int minutes = issue == Problem.RateLimit ? 30 << job.NetworkAttempts :
                        job.NetworkAttempts switch { 0 => 1, 1 => 5, _ => 15 };
                    store.Finish(job, DownloadState.Queued, error: Failures.Describe(issue),
                        networkDue: localTime().AddMinutes(minutes));
                    Log?.Write(Area.Queue, Activity.Retry, issue, job.Id);
                }
                catch (Exception ex)
                {
                    Log?.Error(Area.Queue, ex, job.Id);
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
        catch (Exception ex) { Log?.Error(Area.Queue, ex); Faulted?.Invoke(ex.Message); }
    }

    public void Dispose() => lease.Dispose();

    sealed class WindowClosedException : Exception;
}
