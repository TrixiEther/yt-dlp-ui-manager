using System.IO;
using System.Runtime.InteropServices;

namespace YtDlpManager;

internal sealed class DiskWaitException(string reason) : IOException(reason);

internal static class DiskSpace
{
    // Use the nearest existing directory so that mounted volumes and network shares work too.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDiskFreeSpaceExW", ExactSpelling = true)]
    static extern bool GetFreeSpace(string directory, out ulong available, out ulong total, out ulong free);

    public static long? Available(string folder)
    {
        try
        {
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            {
                if (!dir.Exists) continue;
                string path = Path.TrimEndingDirectorySeparator(dir.FullName);
                if (!Path.EndsInDirectorySeparator(path)) path += Path.DirectorySeparatorChar;
                return GetFreeSpace(path, out var bytes, out _, out _) ? (long)bytes : null;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return null;
    }

    public static string? BlockReason(long? bytes, int reserve, bool starting)
    {
        if (bytes == null) return "Не удалось проверить место на диске. Проверьте подключение и доступ к папке.";
        // Avoid a stop/start loop when space fluctuates near the threshold.
        long margin = starting ? AutoSchedule.GiB / 4 : 0;
        return bytes <= reserve * AutoSchedule.GiB + margin
            ? $"Свободно {bytes.Value / (double)AutoSchedule.GiB:0.##} ГиБ. Для запуска нужно больше {reserve + .25:0.##} ГиБ."
            : null;
    }

    public static async Task<string> GuardAsync(DownloadJob job, Func<CancellationToken, Task<string>> transfer,
        Func<string, long?> probe, TimeSpan interval, CancellationToken token)
    {
        if (job.Schedule == null) return await transfer(token);
        string? Check(bool starting) => BlockReason(probe(job.Folder), job.Schedule.ReserveGiB, starting);
        if (Check(true) is string initial) throw new DiskWaitException(initial);
        token.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var task = transfer(stop.Token);
        using var timer = new PeriodicTimer(interval);
        while (!task.IsCompleted)
        {
            var tick = timer.WaitForNextTickAsync().AsTask();
            if (await Task.WhenAny(task, tick) == task) break;
            if (Check(false) is not string reason || task.IsCompleted) continue;
            stop.Cancel();
            // Always join yt-dlp before allowing the queue to move on to another file.
            try { return await task; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new DiskWaitException(reason); }
        }
        return await task;
    }
}
