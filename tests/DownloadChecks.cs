using Microsoft.Data.Sqlite;
using System.IO;
using YtDlpManager;

static class DownloadChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    static Video V(int number) => new(number.ToString("D11"), $"Выпуск {number}", 50, null, null, null);

    public static async Task Run(string root)
    {
        var dir = Path.Combine(root, "queue");
        var target = Path.Combine(dir, "Мои видео");
        Directory.CreateDirectory(target);
        var store = new CatalogStore(dir);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Канал: тест");
        var playlist = new Playlist("Playlist123", "Курс/уроки", null);
        store.Initialize([channel]);
        Check(DownloadPaths.Segment("NUL.txt") == "_NUL.txt" && DownloadPaths.Segment("..") == "Без названия"
              && DownloadPaths.Segment("Курс/уроки") == "Курс_уроки", "Safe directory names");
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            Task.Run(() => store.Enqueue([V(1)], target, channel, i % 2 == 0 ? playlist : null))));
        Check(results.Sum(r => r.Added) == 1 && store.Jobs().Count == 1, "Concurrent reservation from multiple lists");
        var other = channel with { Id = "UCLA_DiR1FfKNvjuUpBHmylQ" };
        store.Enqueue([V(2)], target, channel, playlist);
        store.Enqueue([V(3), V(4)], target, channel, null);
        store.Enqueue([V(5)], target, other, null);
        var tasks = store.Jobs().OrderBy(j => j.Id).ToArray();
        Check(tasks[1].Folder == Path.Combine(target, "Канал_ тест", "Курс_уроки")
            && tasks[2].Folder.EndsWith("Без плейлиста") && tasks[4].Folder != tasks[2].Folder, "Playlist, fallback and colliding channel names");
        var prior = Path.Combine(target, $"Прошлая версия [{V(5).Id}].webm");
        File.WriteAllText(prior, "fixture");
        File.WriteAllText(Path.Combine(target, $"old [{V(4).Id}].f137.mp4"), "fragment");
        File.WriteAllText(Path.Combine(target, $"old [{V(4).Id}].webm.part"), "part");
        var calls = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Fake(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
        {
            calls.Add(job.VideoId);
            if (job.VideoId == V(1).Id)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            if (job.VideoId == V(2).Id && calls.Count < 4) throw new IOException("Сбой тестовой загрузки");
            Directory.CreateDirectory(job.Folder);
            var file = Path.Combine(job.Folder, $"Тест [{job.VideoId}].webm");
            await File.WriteAllTextAsync(file, "fixture", token);
            progress.Report(new Transfer("100%", 100));
            return file;
        }

        using (var worker = new DownloadQueue(store, dir, Fake))
        {
            store.Paused = true;
            worker.Start();
            await worker.Idle;
            Check(calls.Count == 0, "Persisted pause");
            worker.Cancel(tasks[2]);
            worker.SetPaused(false);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            worker.Cancel(worker.Current!);
            await worker.Idle.WaitAsync(TimeSpan.FromSeconds(10));
            var jobs = store.Jobs();
            Check(calls.SequenceEqual(new[] { V(1).Id, V(2).Id, V(4).Id }) && jobs.Count(j => j.State == DownloadState.Cancelled) == 2,
                "FIFO, queued and active cancellation, skip existing, ignore partial files");
            Check(jobs.Count(j => j.CanOpen) == 2 && jobs.Count(j => j.Imported) == 1, "Later jobs survive a failure");
            store.Retry(jobs.Single(j => j.State == DownloadState.Failed));
            worker.Wake();
            await worker.Idle;
            Check(store.Jobs().First().CanOpen && store.Jobs().Count == 6, "Retry preserves earlier history");
            store.Remove(channel.Id);
            Check(store.Enqueue([V(2), V(4), V(5)], target + "2", other, playlist).Skipped == 3, "Stable ID after removal or destination change");
            string missing = store.Jobs().First().FilePath!;
            File.Move(missing, missing + ".mkv");
            Check(DownloadPaths.Inspect(missing) == FileState.Missing && store.Enqueue([V(2)], target, channel, null).Skipped == 1,
                "Missing file still protected");
            store.Relink(store.Jobs().First(), missing + ".mkv");
            Check(store.Jobs().First().FilePath == missing + ".mkv", "Relink moved file");
            var folder = Path.Combine(target, "nested");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"Видео [{V(8).Id}].mp4"), "fixture");
            var preview = store.PreviewFolder(target, null, default);
            var chosen = new HashSet<string> { V(8).Id };
            Check(preview.NewCount == 1 && store.Import(preview, chosen, default) == 1
                && store.Import(preview, chosen, default) == 0, "Idempotent recursive import");
            var imported = store.Jobs().First();
            File.Move(imported.FilePath!, imported.FilePath + ".moved");
            store.Retry(imported, replaceMissing: true);
            Check(store.Jobs().First().Folder == Path.Combine(target, "Локальный файл", "Без плейлиста")
                && store.Enqueue([V(8)], target, other, null).Skipped == 1, "Explicit replacement still reserves ID and uses subfolders");
            worker.Wake();
            await worker.Idle;
            Check(store.Jobs().First().CanOpen && calls.Count(id => id == V(8).Id) == 1, "Replacement completed once");
        }

        store.Enqueue([V(6)], target, channel, null);
        var running = store.TakeNext()!;
        Directory.CreateDirectory(running.Folder);
        File.WriteAllText(Path.Combine(running.Folder, $"Готово [{V(6).Id}].mp4"), "fixture");
        var restart = new CatalogStore(dir);
        restart.Initialize([]);
        using (var recovery = new DownloadQueue(restart, dir, Fake))
        {
            recovery.Start();
            await recovery.Idle;
            Check(restart.Jobs().First().CanOpen && !calls.Contains(V(6).Id), "Recover already moved file before resume");
        }
        restart.Paused = false;
        restart.Enqueue([V(7)], target, channel, null);
        var partial = restart.TakeNext()!;
        File.WriteAllText(Path.Combine(partial.Folder, $"Остаток [{V(7).Id}].mp4.part"), "part");
        using (var recovery = new DownloadQueue(restart, dir, Fake))
        {
            recovery.Start();
            await recovery.Idle;
            Check(recovery.Paused && restart.Jobs().First().State == DownloadState.Queued && !calls.Contains(V(7).Id),
                "Interrupted transfer does not start on its own");
            recovery.SetPaused(false);
            await recovery.Idle;
            Check(restart.Jobs().First().CanOpen && calls.Count(id => id == V(7).Id) == 1, "Resume after interrupted transfer");
        }
        var legacy = Path.Combine(root, "legacy-03");
        Directory.CreateDirectory(legacy);
        using (var db = new SqliteConnection("Data Source=" + Path.Combine(legacy, "catalog.db")))
        {
            db.Open();
            using var script = db.CreateCommand();
            script.CommandText = "CREATE TABLE Channels (Id TEXT,Name TEXT,Avatar TEXT); CREATE TABLE Videos(Id TEXT PRIMARY KEY); INSERT INTO Channels VALUES ('1','Старый',NULL); PRAGMA user_version=1;";
            script.ExecuteNonQuery();
        }
        var migrated = new CatalogStore(legacy);
        migrated.Initialize([]);
        Check(migrated.Channels().Single().Name == "Старый" && migrated.Jobs().Count == 0, "Migration v1 → v3 preserves catalog");
    }
}
