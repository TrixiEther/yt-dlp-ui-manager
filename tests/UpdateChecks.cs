using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using YtDlpManager;

static partial class Program
{
    static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    sealed class Feed : HttpMessageHandler
    {
        public readonly Version Version = new(8, 10, 0);
        public readonly byte[] Exe = "portable fixture"u8.ToArray();
        public readonly byte[] Msi = "installer fixture"u8.ToArray();
        public readonly Dictionary<string, byte[]> Files = [];
        public readonly List<Uri> Requests = [];
        public readonly string Key;
        public bool Offline, Truncate, Redirect;
        public bool Missing;
        public Feed()
        {
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
            Files[AppRelease.Exe] = Exe;
            Files[AppRelease.Msi(Version)] = Msi;
            var sums = Encoding.ASCII.GetBytes($"{Digest(Msi)}  {AppRelease.Msi(Version)}\n{Digest(Exe)}  {AppRelease.Exe}\n");
            Files[AppRelease.Sums] = sums;
            Files[AppRelease.Signature] = signer.SignData(sums, HashAlgorithmName.SHA256);
        }

        public ReleaseClient Client => new(() => new HttpClient(this, false), Key);

        public MemoryStream Releases(Version stable)
        {
            object Entry(string tag, bool draft = false, bool prerelease = false) => new
            {
                tag_name = tag, draft, prerelease, body = "Исправления очереди",
                assets = Files.Where(p => !Missing || p.Key != AppRelease.Signature)
                    .Select(p => new { name = p.Key, state = "uploaded", size = p.Value.Length })
            };
            return new(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                Entry("v99.0.0", draft: true), Entry("v98.0.0", prerelease: true),
                Entry("v97.0.0-beta.1"), Entry("v999.0.0.0"), Entry("v" + stable), Entry("v0.8.0")
            }));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            Requests.Add(url);
            if (Offline) throw new HttpRequestException("raw server data");
            if (Redirect) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://example.org/untrusted") }
            });
            byte[] data = url.Host == "api.github.com" ? Releases(Version).ToArray() : Files[Path.GetFileName(url.AbsolutePath)];
            var content = new ByteArrayContent(data);
            if (Truncate && url.AbsolutePath.EndsWith(".exe")) content.Headers.ContentLength = data.Length + 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    static async Task CheckAppUpdates(string root)
    {
        var dir = Path.Combine(root, "updates");
        Directory.CreateDirectory(dir);
        using var feed = new Feed();
        var current = new Version(0, 9, 0);
        Check(AppRelease.Latest(feed.Releases(new(0, 10, 0)), current, PackageKind.Portable)?.Version == new Version(0, 10, 0) &&
            AppRelease.Latest(feed.Releases(current), current, PackageKind.Msi) == null &&
            AppRelease.Latest(feed.Releases(new(0, 8, 0)), current, PackageKind.Msi) == null,
            "Updates compare 0.9 and 0.10 numerically, skip drafts, betas, current and older tags");
        Check(!Publisher.Verify(Publisher.PublicKey, feed.Files[AppRelease.Sums], feed.Files[AppRelease.Signature]),
            "Updates reject an unrelated publisher even with correct SHA-256");
        var now = DateTimeOffset.UtcNow;
        var state = new AppUpdates(feed.Client, PackageKind.Portable, new(false), dir);
        await state.CheckIfDue(now);
        Check(feed.Requests.Count == 0, "Updates background off includes startup");
        await state.CheckAsync(true);
        var release = state.Available!;
        Check(release.Version == feed.Version && release.Notes.Contains("очереди") && !state.Busy &&
              state.Pending == null && feed.Requests.Count == 1, "Updates manual check reports release without installing");
        state.Configure(new());
        await state.CheckIfDue(now);
        await state.CheckIfDue(now.AddHours(11));
        Check(feed.Requests.Count == 2, "Updates do not poll on every tick");
        feed.Offline = true;
        await state.CheckIfDue(now.AddHours(12));
        Check(feed.Requests.Count == 3 && state.Error && !state.Status.Contains("raw") && state.Pending == null,
            "Updates GitHub unavailable and no raw network errors");
        feed.Offline = false;
        feed.Redirect = true;
        await state.CheckAsync(true);
        Check(state.Error && feed.Requests.Count == 4, "Updates prevent unexpected redirect hosts");
        feed.Redirect = false;
        feed.Missing = true;
        state.Configure(new(true, true));
        await state.CheckIfDue(now.AddDays(2));
        Check(state.Available is { Signed: false } && state.Error && state.Pending == null && feed.Requests.Count == 5,
            "Updates never install unsigned releases");
        feed.Missing = false;
        feed.Files[AppRelease.Signature][0] ^= 1;
        await state.CheckIfDue(now.AddDays(3));
        Check(state.Error && state.Pending == null && feed.Requests.Last().AbsolutePath.EndsWith(".sig") &&
            !Directory.EnumerateFileSystemEntries(dir).Any(), "Updates stop before package on forged signature");
        feed.Files[AppRelease.Signature][0] ^= 1;
        feed.Truncate = true;
        await state.DownloadAsync();
        Check(state.Error && state.Pending == null && !Directory.EnumerateFileSystemEntries(dir).Any(),
            "Updates interrupted package is discarded");
        feed.Truncate = false;
        feed.Exe[0] ^= 1;
        await state.DownloadAsync();
        Check(state.Error && state.Pending == null && state.Status.Contains("SHA-256"), "Updates reject damaged EXE");
        feed.Exe[0] ^= 1;
        await state.CheckIfDue(now.AddDays(4));
        var proof = state.Pending!;
        Check(!state.Error && File.ReadAllBytes(proof.PathToPackage).SequenceEqual(feed.Exe) &&
            feed.Requests.Last().AbsolutePath == $"/TrixiEther/yt-dlp-ui-manager/releases/download/v{feed.Version}/{AppRelease.Exe}",
            "Updates opt-in automatic check downloads the matching portable asset");
        Reject<UpdateException>(() => PackageProof.Read(proof.Directory, new(9, 0, 0), PackageKind.Portable, feed.Key),
            "Updates signed list cannot be reused under another version");
        var exe = Path.Combine(dir, "Моя копия.exe");
        byte[] old = "previous version"u8.ToArray();
        // Only the portable copy can be renamed. WScript.Shell uses the system code page.
        var installedExe = Path.Combine(dir, AppRelease.Exe);
        StartupShortcut ShortcutFor(string target) => new(Path.Combine(dir, "startup"), target);
        File.WriteAllBytes(exe, old);
        ProcessStartInfo? launched = null;
        bool Apply(PackageProof file, bool tray, Func<string, int> install, Action<ProcessStartInfo> launch)
        {
            using var stream = File.OpenRead(file.PathToPackage);
            var target = file.Kind == PackageKind.Msi ? installedExe : exe;
            return UpdateInstall.ApplyAndRestart(file, stream, target, Digest(old), tray, ShortcutFor(target), install, launch);
        }
        Check(!Apply(proof, true, _ => throw new Exception(), args =>
            {
                if (args.ArgumentList.Contains(UpdateInstall.Updated)) throw new IOException();
                launched = args;
            }) && File.ReadAllBytes(exe).SequenceEqual(old) && launched!.ArgumentList.Contains(UpdateInstall.Failed),
            "Updates portable rollback after restart failure");
        Check(Apply(proof, true, _ => throw new Exception(), args => launched = args) &&
            File.ReadAllBytes(exe).SequenceEqual(feed.Exe) && launched!.FileName == exe &&
            launched.ArgumentList.SequenceEqual(new[] { "--tray", UpdateInstall.Updated }),
            "Updates preserve renamed EXE, original directory and tray mode");
        state.Later();
        Check(state.Pending == null && !Directory.Exists(proof.Directory), "Updates later removes staged files");
        var installed = new AppUpdates(feed.Client, PackageKind.Msi, new(true, true), dir);
        await installed.CheckIfDue(now);
        var msi = installed.Pending!;
        Check(msi.PathToPackage.EndsWith(AppRelease.Msi(feed.Version)) &&
            UpdateInstall.MsiCommand(msi.PathToPackage).ArgumentList.Take(4).SequenceEqual(
                new[] { "/i", msi.PathToPackage, "/quiet", "/norestart" }), "Updates MSI path and unattended Windows Installer arguments");
        File.WriteAllBytes(installedExe, old);
        var shortcut = ShortcutFor(installedExe);
        shortcut.Set(true);
        Check(!Apply(msi, false, _ => { shortcut.Set(false); return 1603; }, args => launched = args) &&
            shortcut.Enabled && launched!.ArgumentList.SequenceEqual(new[] { UpdateInstall.Failed }) &&
            File.ReadAllBytes(installedExe).SequenceEqual(old), "Updates simulated MSI failure retains old app and startup shortcut");
        Check(Apply(msi, false, _ => { shortcut.Set(false); File.WriteAllBytes(installedExe, feed.Exe); return 0; }, args => launched = args)
            && shortcut.Enabled && launched!.FileName == installedExe && launched.ArgumentList.SequenceEqual(new[] { UpdateInstall.Updated }),
            "Updates simulated MSI upgrade restores startup and window mode");
        shortcut.Set(false);
        installed.Stop(false);
        state.RestartResult(false);
        var requests = feed.Requests.Count;
        await state.CheckIfDue(DateTimeOffset.UtcNow);
        Check(state.Error && feed.Requests.Count == requests, "Updates failed restart offers retry without an immediate restart loop");
        await CheckUpdateQueue(dir);
        foreach (var protocol in Enum.GetValues<ProxyKind>()) await CheckUpdateProxy(dir, protocol);
    }

    // Terminate at the proxy handshake. Neither fixture forwards connections to GitHub.
    static async Task CheckUpdateProxy(string root, ProxyKind kind)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new ProxyStore(Path.Combine(root, "proxy"));
        proxy.Save(new(true, kind, "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port));
        var client = new ReleaseClient(() => proxy.Current.CreateClient(), Publisher.PublicKey);
        var check = client.CheckAsync(PackageKind.Portable, limit.Token);
        using (var socket = await listener.AcceptTcpClientAsync(limit.Token))
        {
            using var stream = socket.GetStream();
            if (kind == ProxyKind.Http)
            {
                using var input = new StreamReader(stream, leaveOpen: true);
                var heading = await input.ReadLineAsync(limit.Token);
                Check(heading?.StartsWith("CONNECT api.github.com:443 ") == true, "Updates use the configured HTTP proxy");
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), limit.Token);
            }
            else
            {
                var hello = new byte[2];
                await stream.ReadExactlyAsync(hello, limit.Token);
                await stream.ReadExactlyAsync(new byte[hello[1]], limit.Token);
                await stream.WriteAsync(new byte[] { 5, 0 }, limit.Token);
                var head = new byte[5];
                await stream.ReadExactlyAsync(head, limit.Token);
                var host = new byte[head[4]];
                await stream.ReadExactlyAsync(host, limit.Token);
                Check(head[3] == 3 && Encoding.ASCII.GetString(host) == "api.github.com",
                    "Updates use SOCKS5 with proxy DNS");
                await stream.WriteAsync(new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }, limit.Token);
            }
        }
        listener.Stop();
        try { await check; throw new Exception("Unexpected proxy fallback"); }
        catch (HttpRequestException) { Check(true, "Updates stop on proxy refusal " + kind); }
    }

    static async Task CheckUpdateQueue(string root)
    {
        var dir = Path.Combine(root, "queue");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        var first = new Video("Single_0001", "Лёд", null, null, null, null);
        db.Enqueue([first, first with { Id = "Single_0002" }], dir, null, null);
        var merging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Download(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
        {
            progress.Report(new Transfer("Обработка файла…", null));
            merging.TrySetResult();
            await finish.Task.WaitAsync(token);
            Directory.CreateDirectory(job.Folder);
            var file = Path.Combine(job.Folder, $"Лёд [{job.VideoId}].mp4");
            await File.WriteAllTextAsync(file, "fixture", token);
            return file;
        }
        using (var queue = new DownloadQueue(db, dir, Download))
        {
            queue.Start();
            await merging.Task.WaitAsync(TimeSpan.FromSeconds(10));
            queue.HoldForUpdate = true;
            finish.SetResult();
            await queue.Idle.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!db.Paused && db.Jobs().Count(j => j.Active) == 1 && db.Jobs().Count(j => j.CanOpen) == 1,
                "Updates finish the active merge and keep the next download queued");
        }
        var reopened = new CatalogStore(dir);
        reopened.Initialize([]);
        using var restarted = new DownloadQueue(reopened, dir, Download);
        restarted.Start();
        await restarted.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        Check(reopened.Jobs().Count(j => j.CanOpen) == 2, "Updates queue resumes on restart and keeps completed files");
    }

    static async Task CheckReleaseWindow(string root)
    {
        using var feed = new Feed();
        string file = Path.Combine(root, "release-window", "prefs.json");
        var settings = new Preferences(null, "*", Path.Combine(root, "media"), Appearance.Original);
        settings.Save(file);
        // An exclusive lock prevents both loading settings and backing them up on startup.
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = new MainWindow(file, releaseClient: feed.Client);
            try
            {
                Click(blocked.ReleaseButton);
                Check(blocked.Status.Text.Contains("Обновления недоступны") && feed.Requests.Count == 0,
                    "Updates report unavailable storage without a crash or network request");
            }
            finally { blocked.Close(); }
        }
        Check(Preferences.Load(file) == settings, "Updates keep inaccessible settings intact");
        var updates = new AppUpdates(feed.Client, PackageKind.Portable, new(), root);
        await updates.CheckAsync(true);
        foreach (var choice in Enum.GetValues<Appearance>())
        {
            var dialog = new ReleaseWindow(updates, () =>
            {
                (settings with { Updates = updates.Options }).Save(file);
                return true;
            }, choice, false) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                Check(dialog.Versions.Text.Contains(feed.Version.ToString()) && dialog.Notes.Text == "Исправления очереди" &&
                    dialog.Install.IsEnabled && dialog.Automatic.IsChecked == false, "Updates window and opt-in " + choice);
                dialog.Automatic.IsChecked = true;
                Click(dialog.Automatic);
                Check(Preferences.Load(file).Updates is { Automatic: true }, "Updates persist automatic install opt-in");
                dialog.BackgroundCheck.IsChecked = false;
                Click(dialog.BackgroundCheck);
                Check(!dialog.Automatic.IsEnabled && Preferences.Load(file).Updates is { Background: false, Automatic: false },
                    "Updates disabling background checks disables unattended installation");
                if (choice == Appearance.Original)
                {
                    Snapshot(dialog, root, "release");
                    ((FrameworkElement)dialog.Content).LayoutTransform = new ScaleTransform(1.25, 1.25);
                    Snapshot(dialog, root, "release-scaled");
                    Check(dialog.Notes.ActualHeight > 0 && dialog.Check.ActualWidth > 130, "Updates scaled dialog");
                }
                dialog.BackgroundCheck.IsChecked = true;
                Click(dialog.BackgroundCheck);
                Click(dialog.Later);
                Check(updates.Pending == null && !dialog.IsVisible, "Updates defer without installation");
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }
        int count = feed.Requests.Count;
        var ui = new MainWindow(file, enableTray: true, startInTray: true, checkReleases: true, releaseClient: feed.Client,
            shortcut: new StartupShortcut(Path.Combine(root, "startup-test"), Environment.ProcessPath!))
            { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (ui.ReleaseButton.Visibility != Visibility.Visible) await Task.Delay(20, deadline.Token);
            Check(!ui.IsVisible && feed.Requests.Count == count + 1, "Updates check on startup in the tray");
            ui.RestoreWindow();
            Check(ui.ReleaseButton.IsVisible, "Updates announcement survives restoring the main window");
            var open = ui.Dispatcher.InvokeAsync(() => Click(ui.DiagnosticsButton));
            while (!ui.OwnedWindows.OfType<DiagnosticsWindow>().Any()) await Task.Delay(20, deadline.Token);
            Click(ui.OwnedWindows.OfType<DiagnosticsWindow>().Single().CheckReleases);
            while (!ui.OwnedWindows.OfType<ReleaseWindow>().Any(w => w.Install.IsEnabled))
                await Task.Delay(20, deadline.Token);
            var dialog = ui.OwnedWindows.OfType<ReleaseWindow>().Single();
            Check(feed.Requests.Count == count + 2 && dialog.Versions.Text.Contains(feed.Version.ToString()),
                "Updates manual check from settings uses the same service");
            Click(dialog.Later);
            await open;
        }
        finally { ui.ExitFromTray(); }
    }
}
