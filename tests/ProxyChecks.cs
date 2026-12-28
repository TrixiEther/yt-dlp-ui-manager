using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using YtDlpManager;

static class ProxyChecks
{
    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    public static void Run(string root)
    {
        var path = Path.Combine(root, "proxy-settings");
        var store = new ProxyStore(path);
        Check(store.Current == ProxySettings.Off, "Existing installations keep their connection settings");
        var example = new ProxySettings(true, ProxyKind.Http, "LOCALHOST", 8080);
        foreach (var host in new[] { "", "127.1", "12.34.56.777", "proxy:80", "a@b", "a b", "a/b",
                                     "http://example.org", "-invalid", "host#fragment", "host\n--version", "[::1]:80" })
        {
            try { (example with { Host = host }).Validate(); throw new Exception("Invalid proxy accepted: " + host); }
            catch (ArgumentException) { }
        }
        foreach (int port in new[] { -1, 0, 65536 })
        {
            try { store.Save(example with { Port = port }); throw new Exception("Invalid port accepted"); }
            catch (ArgumentException) { }
        }
        Check((example with { Host = "[::1]", Port = 1 }).Validate().Host == "::1" &&
              (example with { Host = "пример.рф", Port = 65535 }).Validate().Host.StartsWith("xn--"),
              "Validated proxy hostnames, IPv6 and port limits");
        var user = Guid.NewGuid().ToString("N");
        var secret = Guid.NewGuid().ToString("N") + "@:/# %'";
        var config = example with { Username = user, Password = secret };
        store.Save(config);
        var file = Path.Combine(path, "proxy.dat");
        var bytes = File.ReadAllBytes(file);
        Check(new ProxyStore(path).Current == config.Validate() && !Encoding.UTF8.GetString(bytes).Contains(user) &&
              !Encoding.UTF8.GetString(bytes).Contains(secret[..16]) && !config.ToString().Contains(user),
              "DPAPI round trip without plaintext credentials");
        string input = store.Current.InputFor("https://example.org/");
        Check(input.Contains(Uri.EscapeDataString(secret)) && !input.Contains(secret) && input.Split('\n').Length == 3,
            "Proxy userinfo is escaped for the configuration pipe");
        store.Save(config with { Enabled = false });
        Check(new ProxyStore(path).Current is { Enabled: false, Host: "localhost" }, "Disable proxy across restart");
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
        var damaged = new ProxyStore(path);
        try { _ = damaged.Current; throw new Exception("Damaged configuration bypassed proxy"); }
        catch (EngineException ex) when (ex.Problem == Problem.ProxySettings) { }
        damaged.Save(ProxySettings.Off);
        Check(new ProxyStore(path).Current == ProxySettings.Off, "Unreadable settings block requests until explicit reset");
        Check(Failures.Classify("HTTP Error 407: Proxy Authentication Required", true) == Problem.ProxyAuth &&
              Failures.Classify("ProxyError: connection refused", true) == Problem.ProxyConnection &&
              Failures.Classify("Unknown error " + secret, true) == Problem.ProxyRequest &&
              Failures.Classify("Requested format is not available", true) == Problem.Format,
              "Proxied failures preserve known errors and suppress raw diagnostics");
    }

    // Only the installed yt-dlp and local, non-forwarding TCP fixtures are used here.
    // The target listens separately so a direct fallback is observable even after an error.
    public static async Task Loopback(string root)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var path = Path.Combine(root, "proxy-queue");
        var store = new ProxyStore(path);
        var engine = new YtDlp { Proxies = store };
        var db = new CatalogStore(path);
        var channel = new Channel("UC4QobU6STFB0P71PMvOGN5A", "Fixture");
        db.Initialize([channel]);
        var now = DateTimeOffset.UtcNow;
        long id = db.Follow(channel.Id, null, now);
        db.SaveRule(id, new DownloadRule(true, path, new AutoSchedule()));
        Video Video(int i) => new(i.ToString("D11"), "Test " + i, 12, null, null, null);
        void Scan(params Video[] videos) => db.ApplyCheck(db.Watches().Single(), new ScanResult(videos, true), now, default);
        Scan(Video(1));
        var log = new DiagnosticLog(Path.Combine(path, "logs"));
        await using var target = new LocalServer(null);
        string url = $"http://127.0.0.1:{target.Port}/sample.mp4";
        string user = Guid.NewGuid().ToString("N") + "%";
        string secret = Guid.NewGuid().ToString("N") + "@: #'";

        async Task<string> Download(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            Directory.CreateDirectory(job.Folder);
            var file = Path.Combine(job.Folder, $"Sample [{job.VideoId}].mp4");
            var options = YtDlp.DownloadOptions(job);
            var info = engine.StartInfo(options, store.Current, out var input);
            if (store.Current.Enabled)
            {
                if (input == null || !input.Contains("--proxy") || !input.Contains(job.VideoId) ||
                    info.ArgumentList.Contains("youtube:skip=hls") != (store.Current.Kind == ProxyKind.Socks5) ||
                    info.ArgumentList.Any(s => s.Contains(user[..12]) || s.Contains(secret[..12]) || s == options[^1]) ||
                    YtDlp.PreviewCommand(job).Contains(user[..12]))
                    throw new Exception("Check proxy argument isolation");
            }
            else if (input != null || info.RedirectStandardInput) throw new Exception("Unexpected proxy");
            // Keep the real download flags, substitute only the controlled source and output.
            options[^1] = url;
            options[Array.IndexOf(options, "-o") + 1] = Path.GetFileName(file);
            string output = await engine.RunAsync(["--no-cache-dir", "--no-plugin-dirs", "--socket-timeout", "2",
                "--retries", "0", "--extractor-retries", "0", .. options], progress, linked.Token);
            return YtDlp.CompletedFile(output, job.Folder);
        }

        using var queue = new DownloadQueue(db, path, Download, () => now, _ => 99 * AutoSchedule.GiB) { Log = log };
        queue.Start();
        await queue.Idle;
        async Task Drain()
        {
            queue.Wake();
            await queue.Idle.WaitAsync(timeout.Token);
        }
        int number = 1;
        foreach (var kind in new[] { ProxyKind.Http, ProxyKind.Socks5 })
        {
            await using var proxy = new LocalServer(kind);
            var config = new ProxySettings(true, kind, "127.0.0.1", proxy.Port);
            store.Save(config);
            db.Enqueue([Video(++number)], path, channel, null);
            await Drain();
            Check(db.Jobs().First().CanOpen && proxy.Successes >= 2 && target.Connections == 0,
                $"{kind} metadata and manual transfer via loopback");
            proxy.Expected = (user, secret);
            store.Save(config with { Username = user, Password = secret + "!" });
            db.Enqueue([Video(++number)], path, channel, null);
            await Drain();
            var failed = db.Jobs().First();
            Check(failed.Retryable && failed.Error!.Contains("рокси") && proxy.Rejections > 0 && target.Connections == 0,
                $"{kind} rejects wrong credentials without direct fallback");
            store.Save(config with { Username = user, Password = secret });
            db.Retry(failed);
            await Drain();
            Check(db.Jobs().First().CanOpen && proxy.Authenticated >= 2 && target.Connections == 0,
                $"{kind} repeat uses updated credentials, including reserved characters");
            Scan(Video(++number), Video(1));
            Check(db.QueueCandidates(db.Watches().Single()) == 1, "Proxy test scheduled one new video");
            await Drain();
            Check(db.Jobs().First() is { CanOpen: true, AutoWatchId: not null } && proxy.Authenticated >= 4 &&
                target.Connections == 0, $"{kind} scheduled download uses the same proxy");
            proxy.Drop = true;
            db.Enqueue([Video(++number)], path, channel, null);
            await Drain();
            Check(db.Jobs().First().Retryable && target.Connections == 0, $"{kind} dropped connection never goes direct");
            proxy.Drop = false;
            using var client = store.Current.CreateClient();
            int before = proxy.Authenticated;
            var image = await client.GetByteArrayAsync(url, timeout.Token);
            Check(image.Length == 4096 && proxy.Authenticated > before && target.Connections == 0,
                $"{kind} image client uses the authenticated route");
        }
        store.Save(ProxySettings.Off);
        db.Enqueue([Video(++number)], path, channel, null);
        await Drain();
        Check(db.Jobs().First().CanOpen && target.Connections > 0, "Disabled proxy restores the ordinary route");
        var diagnostic = string.Join("\n", log.Recent().Select(entry => entry.Line()));
        Check(!diagnostic.Contains(secret[..12]) && !diagnostic.Contains(user[..12]) && db.Jobs().All(j =>
            !j.ToString().Contains(user[..12]) && !j.ToString().Contains(secret[..12])),
            "No credentials in jobs, history or diagnostic export");
    }

    sealed class LocalServer : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stop = new();
        readonly ProxyKind? kind;
        readonly Task server;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public (string User, string Secret)? Expected;
        public bool Drop;
        public int Successes, Connections, Rejections, Authenticated;

        public LocalServer(ProxyKind? kind)
        {
            this.kind = kind;
            listener.Start();
            server = Serve(stop.Token);
        }

        async Task Serve(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                Connections++;
                if (Drop) continue;
                try
                {
                    using var stream = socket.GetStream();
                    if (kind == ProxyKind.Socks5 && !await Handshake(stream, token)) continue;
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    if (await reader.ReadLineAsync(token) is not { } first) continue;
                    if (kind == ProxyKind.Http && !first.Contains("http://127.0.0.1:")) throw new Exception("Unexpected request");
                    string? auth = null;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                        if (line.StartsWith("Proxy-Authorization: Basic ", StringComparison.OrdinalIgnoreCase))
                            auth = Encoding.UTF8.GetString(Convert.FromBase64String(line.Split(' ')[^1]));
                    if (kind == ProxyKind.Http && Expected is { } pair && auth != pair.User + ":" + pair.Secret)
                    {
                        Rejections++;
                        await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"fixture\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                        continue;
                    }
                    if (Expected != null) Authenticated++;
                    Successes++;
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nContent-Length: 4096\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                    await stream.WriteAsync(new byte[4096], token);
                }
                catch (IOException) { /* A client may close the metadata probe early. */ }
            }
        }

        async Task<bool> Handshake(NetworkStream stream, CancellationToken token)
        {
            async Task<byte[]> Read(int count)
            {
                var bytes = new byte[count];
                await stream.ReadExactlyAsync(bytes, token);
                return bytes;
            }
            async Task<string> Field() => Encoding.UTF8.GetString(await Read((await Read(1))[0]));
            var hello = await Read(2);
            if (hello[0] != 5) throw new Exception("Expected SOCKS5 handshake");
            await Read(hello[1]);
            if (Expected is { } pair)
            {
                await stream.WriteAsync(new byte[] { 5, 2 }, token);
                bool ok = (await Read(1))[0] == 1 && await Field() == pair.User && await Field() == pair.Secret;
                await stream.WriteAsync(new byte[] { 1, ok ? (byte)0 : (byte)1 }, token);
                if (!ok) { Rejections++; return false; }
            }
            else await stream.WriteAsync(new byte[] { 5, 0 }, token);
            var connect = await Read(4);
            await Read(connect[3] switch { 1 => 4, 3 => (await Read(1))[0], 4 => 16, _ => throw new InvalidDataException() });
            await Read(2);
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 }, token);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
            finally { listener.Stop(); stop.Dispose(); }
        }
    }
}
