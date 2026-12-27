using Stopwatch = System.Diagnostics.Stopwatch;
using System.IO;
using Microsoft.Data.Sqlite;
using YtDlpManager;

static class ReleaseChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    public static async Task Run(string root)
    {
        var path = Path.Combine(root, "failures");
        var logs = Path.Combine(path, "logs");
        var log = new DiagnosticLog(logs, 480);
        for (int i = 0; i < 20; i++) log.Write(Area.Catalog, Activity.Start);
        const string privateText = "sensitive-title-must-stay-local";
        log.Error(Area.Queue, new IOException(Path.Combine(path, privateText)), 5);
        var lines = log.Recent();
        Check(lines.First() is { Warning: true, Number: 5, Issue: Problem.Disk } && lines.Count < 21 &&
            Directory.GetFiles(logs).Length == 2 && Directory.GetFiles(logs).All(p => !File.ReadAllText(p).Contains(privateText)),
            "Bounded rotated log excludes paths and exception details");
        File.AppendAllText(Path.Combine(logs, "events.jsonl"), "{");
        Check(new DiagnosticLog(logs).Recent().Count == lines.Count, "Truncated log tail does not block reading");
        log = new DiagnosticLog(Path.Combine(path, "engine"));
        Check(Failures.Classify("ERROR: [youtube] Failed to resolve host") == Problem.Dns &&
              Failures.Classify("WinError 10054") == Problem.Connection &&
              Failures.Classify("HTTP Error 503") == Problem.Service &&
              Failures.Classify("HTTP Error 429: Too Many Requests") == Problem.RateLimit &&
              Failures.Classify("CERTIFICATE_VERIFY_FAILED") == Problem.Certificate &&
              Failures.Classify("The read operation timed out") == Problem.Timeout, "Recognize network failures");
        int tries = 0;
        List<double> delays = [];
        Task Wait(TimeSpan t, CancellationToken token) { delays.Add(t.TotalSeconds); return Task.CompletedTask; }
        var result = await Failures.ReadWithRetry(() => ++tries < 3
            ? throw new EngineException(Problem.Service) : Task.FromResult(42), default, log, Wait);
        Check(result == 42 && tries == 3 && delays.SequenceEqual([2d, 6d]), "Metadata retries have bounded backoff");
        foreach (var problem in new[] { Problem.Access, Problem.Certificate, Problem.Format, Problem.RateLimit })
        {
            try { await Failures.ReadWithRetry<int>(() => throw new EngineException(problem), default, log, Wait); }
            catch (EngineException ex) when (ex.Problem == problem) { }
        }
        Check(delays.Count == 2, "No immediate retries on denied access, format errors, TLS or throttling");
        using var cts = new CancellationTokenSource();
        var pending = Failures.ReadWithRetry<int>(() => throw new EngineException(Problem.Timeout), cts.Token, log);
        cts.Cancel();
        try { await pending; throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { Check(true, "Cancel pending metadata retry"); }

        var db = new CatalogStore(path);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Лекции");
        db.Initialize([channel]);
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        Video V(int i) => new(i.ToString("D11"), $"Занятие {i}", 45, null, null, null);
        db.Enqueue([V(1), V(2), V(3), V(4)], path, channel, null);
        var calls = new List<string>();
        async Task<string> Download(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
        {
            calls.Add(job.VideoId);
            if (job.VideoId == V(1).Id && job.NetworkAttempts < 1) throw new EngineException(Problem.Connection);
            if (job.VideoId == V(2).Id) throw new EngineException(Problem.RateLimit);
            if (job.VideoId == V(3).Id) throw new EngineException(Problem.Access);
            string file = Path.Combine(path, $"Выпуск [{job.VideoId}].mp4");
            await File.WriteAllTextAsync(file, "fixture", token);
            return file;
        }
        using (var queue = new DownloadQueue(db, path, Download, () => now) { Log = log })
        {
            queue.Start();
            await queue.Idle.WaitAsync(TimeSpan.FromSeconds(10));
            var jobs = db.Jobs().OrderBy(j => j.Id).ToArray();
            Check(jobs[0].NetworkDue == now.AddMinutes(1) && jobs[1].NetworkDue == now.AddMinutes(30)
                && jobs[2].State == DownloadState.Failed && jobs[3].CanOpen, "Network delays keep the queue moving, 403 fails without retries");
        }
        db = new CatalogStore(path);
        db.Initialize([]);
        using var retry = new DownloadQueue(db, path, Download, () => now);
        retry.Start();
        await retry.Idle;
        Check(calls.Count == 4 && db.Enqueue([V(1)], path, channel, null).Skipped == 1, "Pending retry survives restart and protects ID");
        now = now.AddMinutes(1);
        retry.Wake();
        await retry.Idle;
        Check(db.Jobs().Count(j => j.CanOpen) == 2 && db.Jobs().Count == 4, "Retry completes in original history entry");
        foreach (var wait in new[] { 29, 60, 120 })
        {
            now = now.AddMinutes(wait);
            retry.Wake();
            await retry.Idle;
        }
        Check(calls.Count(id => id == V(2).Id) == 4 && db.Jobs().Count(j => j.State == DownloadState.Failed) == 2 &&
            db.Jobs().All(j => !j.Active), "Throttling has a three-retry ceiling");
    }

    public static void Large(string root)
    {
        var folder = Path.Combine(root, "large");
        var db = new CatalogStore(folder);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Канал");
        db.Initialize([channel]);
        var timer = Stopwatch.StartNew();
        var videos = Enumerable.Range(1, 100000).Select(i =>
            new Video(i.ToString("D11"), $"Выпуск о звёздах {i}", 90, null, null, null, "Астрономия")).ToList();
        db.ReplaceVideos(channel, null, videos, default);
        Console.WriteLine($"100000 import {timer.ElapsedMilliseconds} ms");
        using var sql = new SqliteConnection("Data Source=" + Path.Combine(folder, "catalog.db"));
        sql.Open();
        using var cmd = sql.CreateCommand();
        cmd.CommandText = """
            SELECT v.Id,Title,Seconds,Thumbnail,Views,LiveStatus,Author,COUNT(*) OVER()
            FROM Videos v JOIN VideoLinks l ON l.VideoId=v.Id WHERE l.ChannelId=$channel AND l.PlaylistId IS NULL
            ORDER BY l.Position LIMIT 30
            """;
        cmd.Parameters.AddWithValue("$channel", channel.Id);
        long Baseline()
        {
            timer.Restart();
            using var r = cmd.ExecuteReader();
            while (r.Read()) _ = r.GetInt32(7);
            return timer.ElapsedTicks;
        }
        long Page()
        {
            timer.Restart();
            var page = db.Search(channel.Id, null, "", 30);
            if (page.Rows.Count != 30 || page.Total != videos.Count) throw new Exception("Large page");
            return timer.ElapsedTicks;
        }
        double Median(Func<long> run) => Enumerable.Range(0, 5).Select(_ => run()).Order().ElementAt(2) * 1000d / Stopwatch.Frequency;
        _ = Page();
        _ = Baseline();
        Console.WriteLine($"Median 5 first pages, previous SQL {Median(Baseline):0.00} ms, new {Median(Page):0.00} ms");
        timer.Restart();
        var last = db.Search(null, null, "звезд 100000", 30);
        Console.WriteLine($"100000 substring search {timer.ElapsedMilliseconds} ms");
        Check(last.Rows.Single().Id == videos.Last().Id &&
            db.Search(channel.Id, null, "", 30, offset: 99990).Rows.SequenceEqual(videos.TakeLast(10)),
            "100k catalog search and final page");
        timer.Restart();
        Check(db.CollectionStats()[channel.Id] == new ChannelStats(100000, 0)
            && db.Search(channel.Id, null, "", 30, hideSaved: true, offset: 99990) is { Total: 100000, Rows.Count: 10 },
            "100k channel collection summary and unsaved final page");
        Console.WriteLine($"100000 collection stats and filter {timer.ElapsedMilliseconds} ms");
        db.SavePage(new Page(channel, [videos[31], videos[1]], true), default);
        var first = db.Search(channel.Id, null, "", 3);
        Check(first.Total == 100000 && first.Rows.SequenceEqual([videos[31],videos[1],videos[0]]),
            "Partial refresh moves only the supplied rows and preserves older items");
    }
}
