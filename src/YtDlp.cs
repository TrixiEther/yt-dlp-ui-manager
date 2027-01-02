using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtDlpManager;

public record Transfer(string Message, double? Percent);

public sealed class YtDlp
{
    const string ProgressPrefix = "DL_PROGRESS:";
    const string FilePrefix = "DL_FILE:";
    const string Processing = "DL_PROCESSING";
    readonly string executable;
    internal DiagnosticLog? Log { get; init; }
    internal ProxyStore? Proxies { get; init; }

    internal static string? Locate(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')))
            .Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);

    public YtDlp()
    {
        executable = Locate("yt-dlp.exe")
            ?? throw new FileNotFoundException("yt-dlp.exe не найден в PATH. Установите yt-dlp и перезапустите приложение.");
    }

    public async Task<string> VersionAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { return (await RunAsync(["--version"], null, timeout.Token)).Trim(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("yt-dlp не ответил за 15 секунд. Проверьте установку утилиты.");
        }
    }

    Task<string> MetadataAsync(string[] args, CancellationToken token) =>
        Failures.ReadWithRetry(() => RunAsync(args, null, token), token, Log);

    internal async Task<SingleVideo> ReadSingleAsync(string videoId, CancellationToken token,
        bool includePending = false, bool expectStream = false)
    {
        string json;
        try
        {
            json = await MetadataAsync(["--no-playlist", "--simulate", "--no-check-formats", "--dump-single-json",
                .. (includePending ? new[] { "--ignore-no-formats-error" } : []), "--",
                YouTube.WatchUrl(videoId)], token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not EngineException)
        {
            // Unclassified stderr may contain a URL or local paths.
            throw new InvalidOperationException("Не удалось получить видео. Проверьте ссылку и доступность ролика.");
        }
        token.ThrowIfCancellationRequested();
        return YouTube.ParseSingleVideo(json, videoId, includePending, expectStream);
    }

    internal async Task<ScanResult> ReadPlaylistAsync(string id, CancellationToken token)
    {
        string json;
        try
        {
            json = await MetadataAsync(["--flat-playlist", "--abort-on-error", "--simulate", "-J", "--",
                YouTube.PlaylistUrl(id)], token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not EngineException)
        {
            throw new InvalidOperationException("Не удалось получить плейлист. Проверьте ссылку и доступность плейлиста.");
        }
        token.ThrowIfCancellationRequested();
        return YouTube.ParseDirectPlaylist(json, id);
    }

    public async Task<Page> ReadPageAsync(string channelUrl, CancellationToken token)
    {
        var url = YouTube.ChannelUrl(channelUrl);
        string json = await MetadataAsync(["--flat-playlist", "-J", "--playlist-items",
            $"1:{YouTube.PageSize + 1}", "--", url], token).ConfigureAwait(false);
        return YouTube.ParsePage(json);
    }

    internal async Task<Page> ReadInitialPageAsync(string channelUrl, CancellationToken token)
    {
        try { return await ReadPageAsync(channelUrl, token).ConfigureAwait(false); }
        catch (EngineException ex) when (ex.Problem == Problem.NoVideosTab)
        {
            // Read only the identity for channels without a Videos tab.
            var root = YouTube.ChannelUrl(channelUrl)[..^"videos".Length];
            async Task<Page> Identity(string tab)
            {
                var json = await MetadataAsync(["--flat-playlist", "--simulate", "-J", "--playlist-items", "1", "--",
                    root + tab], token).ConfigureAwait(false);
                return new Page(YouTube.ParsePage(json).Channel, [], false);
            }
            try { return await Identity("shorts").ConfigureAwait(false); }
            catch (EngineException missing) when (missing.Problem == Problem.NoShortsTab)
            {
                return await Identity("streams").ConfigureAwait(false);
            }
        }
    }

    internal async Task<List<Video>> ReadChannelTabAsync(Channel channel, Playlist tab, CancellationToken token)
    {
        if (!tab.IsChannelTab || tab.TabChannelId != channel.Id) throw new InvalidDataException("Проверьте канал.");
        string json;
        try
        {
            json = await MetadataAsync(["--flat-playlist", "--abort-on-error", "--simulate", "-J", "--",
                tab.Url], token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not EngineException)
        {
            throw new InvalidOperationException($"Не удалось получить список «{tab.Title}». Проверьте доступность канала и версию yt-dlp.");
        }
        token.ThrowIfCancellationRequested();
        return YouTube.ParseChannelTab(json, channel.Id, tab);
    }

    public async Task<List<Playlist>> ReadPlaylistsAsync(Channel channel, CancellationToken token)
    {
        var url = $"https://www.youtube.com/channel/{channel.Id}/playlists";
        try
        {
            var json = await MetadataAsync(["--flat-playlist", "-J", "--", url], token).ConfigureAwait(false);
            return YouTube.ParsePlaylists(json, channel.Id);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("does not have a playlists tab", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
    }

    public Task<List<Video>> ReadVideosAsync(Channel channel, Playlist? playlist, IProgress<int> progress,
        CancellationToken token) =>
        Failures.ReadWithRetry(() => ReadOnceAsync(channel, playlist, progress, token), token, Log);

    // Every retry starts with an empty list. A partial response must never be merged into a later attempt.
    async Task<List<Video>> ReadOnceAsync(Channel channel, Playlist? playlist, IProgress<int> progress,
        CancellationToken token)
    {
        var videos = new List<Video>();
        bool invalid = false;
        // Consume one JSON object at a time; don't retain the raw response of a large channel.
        await RunAsync(["--flat-playlist", "--lazy-playlist", "--abort-on-error", "-j", "--", playlist?.Url ?? channel.Url],
            null, token, line =>
            {
                if (invalid || token.IsCancellationRequested) return;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    if (YouTube.ParseVideo(document.RootElement) is not { } video) return;
                    videos.Add(video);
                    if (videos.Count % 50 == 0) progress.Report(videos.Count);
                }
                catch (JsonException) { invalid = true; }
            }).ConfigureAwait(false);
        if (invalid || (playlist == null && videos.Count == 0))
            throw new InvalidDataException("Список видео получен не полностью. Предыдущий каталог сохранён.");
        return videos;
    }

    internal static string[] DownloadOptions(DownloadJob job) =>
    [
        "--no-simulate", "--no-playlist", "--no-overwrites", "--windows-filenames",
        "--match-filters", "!is_live & live_status~=^(not_live|was_live)$",
        .. (job.Profile ?? DownloadProfile.Best).Arguments(),
        "-P", job.Folder,
        .. (DownloadPaths.StreamFolder(job) is { } temp ? new[] { "-P", "temp:" + temp } : []),
        "-o", DownloadPaths.Template(job),
        "--progress", "--newline", "--progress-delta", "0.3",
        "--progress-template", "download:" + ProgressPrefix + "%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
        "--progress-template", "postprocess:" + Processing,
        "--print", "after_move:" + FilePrefix + "%(filepath)j",
        "--", YouTube.WatchUrl(job.VideoId)
    ];

    static IEnumerable<string> ProcessArguments(string[] args)
    {
        yield return "--ignore-config";
        yield return "--encoding";
        yield return "utf-8";
        yield return "--no-color";
        foreach (var (key, value) in new[] { ("--socket-timeout", "20"), ("--extractor-retries", "2"), ("--retries", "3") })
        {
            if (args.Contains(key)) continue;
            yield return key;
            yield return value;
        }
        foreach (var arg in args) yield return arg;
    }

    // PowerShell representation for display only. Execution always uses ArgumentList.
    static string QuoteForPowerShell(string argument)
    {
        if (argument.StartsWith('-') && argument.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return argument;
        // PowerShell recognizes typographic apostrophes in video titles as delimiters too.
        return "'" + Regex.Replace(argument, @"['\u2018-\u201B]", "$0$0") + "'";
    }

    internal static string PreviewCommand(DownloadJob job) =>
        "yt-dlp.exe " + string.Join(" ", ProcessArguments(DownloadOptions(job)).Select(QuoteForPowerShell));

    internal static void CheckTools(DownloadProfile profile)
    {
        if (profile.Streams != null || profile.AudioFormat != null)
            profile.CheckTools(Locate("ffmpeg.exe") != null,
                profile.AudioFormat is "mp3" or "opus" && Locate("ffprobe.exe") != null);
    }

    internal async Task<string> DownloadAsync(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
    {
        var args = DownloadOptions(job);
        if (job.Profile != null) CheckTools(job.Profile);
        if (job.Profile?.Streams is { } choice)
        {
            progress.Report(new Transfer("Проверяем выбранные потоки…", null));
            var fresh = await ReadSingleAsync(job.VideoId, token);
            if (!choice.Available(fresh.Formats)) throw new EngineException(Problem.Format);
        }
        Directory.CreateDirectory(job.Folder);
        string output;
        try { output = await RunAsync(args, progress, token); }
        catch (EngineException ex) when (job.IsAudio && ex.Problem == Problem.Format)
        {
            throw new EngineException(Problem.AudioMissing);
        }
        var file = CompletedFile(output, job.Folder);
        if (DownloadPaths.StreamFolder(job) is { } temp)
        {
            // Only remove an empty staging directory. Never delete resumable or unrelated files.
            try { Directory.Delete(temp, recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (DownloadPaths.IdFromPath(file) != job.VideoId)
            throw new InvalidDataException("Идентификатор итогового файла не совпадает с заданием.");
        if (job.Profile is { OutputContainer: not "auto" } profile &&
            !Path.GetExtension(file).Equals("." + profile.OutputContainer, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("yt-dlp не создал запрошенный контейнер. Проверьте установку FFmpeg.");
        return file;
    }

    public static string CompletedFile(string output, string folder)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(s => s.StartsWith(FilePrefix, StringComparison.Ordinal));
        if (line == null)
            throw new InvalidDataException("yt-dlp не подтвердил сохранение. Возможно, это премьера или трансляция.");

        var path = JsonSerializer.Deserialize<string>(line[FilePrefix.Length..]);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                StringComparison.OrdinalIgnoreCase) || !File.Exists(path) || new FileInfo(path).Length == 0)
            throw new IOException("Не удалось найти готовый файл в выбранной папке.");
        return path;
    }

    public static Transfer? ParseProgress(string line)
    {
        if (line == Processing) return new Transfer("Обработка файла…", null);
        if (!line.StartsWith(ProgressPrefix, StringComparison.Ordinal)) return null;
        var parts = line[ProgressPrefix.Length..].Split('|', StringSplitOptions.TrimEntries);
        double? percent = double.TryParse(parts[0].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var value) && double.IsFinite(value) ? Math.Clamp(value, 0, 100) : null;
        var text = percent.HasValue ? $"Загрузка  {percent:0.#}%" : "Загрузка…";
        if (parts.Length > 1 && parts[1] is not ("NA" or "Unknown" or "")) text += "   ·   " + parts[1];
        if (parts.Length > 2 && parts[2] is not ("NA" or "Unknown" or "")) text += "   ·   Осталось " + parts[2];
        return new Transfer(text, percent);
    }

    internal ProcessStartInfo StartInfo(string[] args, ProxySettings proxy, out string? input)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        input = null;
        if (proxy.Enabled)
        {
            if (args.Length < 2 || args[^2] != "--") throw new EngineException(Problem.ProxySettings);
            input = proxy.InputFor(args[^1]);
            start.RedirectStandardInput = true;
            start.StandardInputEncoding = new UTF8Encoding(false);
            // yt-dlp consumes the proxy and the target together. Neither appears in argv.
            // Some HLS playlists force a hand-off to FFmpeg even with the native
            // downloader. FFmpeg has no SOCKS transport. Keep DASH and HTTPS instead.
            string[] filter = proxy.Kind == ProxyKind.Socks5 ? ["--extractor-args", "youtube:skip=hls"] : [];
            args = ["--config-locations", "-", "--downloader", "native", .. filter, .. args[..^2]];
        }
        foreach (var arg in ProcessArguments(args))
            start.ArgumentList.Add(arg);
        return start;
    }

    internal async Task<string> RunAsync(string[] args, IProgress<Transfer>? progress, CancellationToken token, Action<string>? onEntry = null)
    {
        token.ThrowIfCancellationRequested();
        var proxy = args is ["--version"] ? ProxySettings.Off : Proxies?.Current ?? ProxySettings.Off;
        var start = StartInfo(args, proxy, out var input);

        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить yt-dlp.");
        void StopProcess()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }
        using var registration = token.Register(StopProcess);

        var stdout = ReadStreamAsync(process.StandardOutput, progress, onEntry);
        var stderr = ReadStreamAsync(process.StandardError, progress);
        if (input != null)
        {
            try
            {
                using var writer = process.StandardInput;
                await writer.WriteAsync(input).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // A failed pipe must not cause another attempt without the proxy.
                StopProcess();
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new EngineException(Problem.ProxySettings);
            }
        }
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var errors = (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var reason = errors.LastOrDefault(s => s.StartsWith("ERROR:", StringComparison.Ordinal))
                         ?? errors.LastOrDefault() ?? $"Ошибка yt-dlp (код {process.ExitCode}).";
            if (proxy.Enabled && reason.Contains("does not have a playlists tab", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Channel does not have a playlists tab");
            // Only fixed messages may leave the adapter for proxied requests.
            if (args.Contains("--extract-audio") && reason.Contains("Postprocessing:", StringComparison.OrdinalIgnoreCase))
                throw new EngineException(Problem.AudioProcessing);
            var problem = Failures.Classify(reason, proxy.Enabled);
            if (problem != Problem.Other) throw new EngineException(problem);
            throw new InvalidOperationException(reason);
        }
        // Some incomplete playlist responses only produce warnings with a successful exit code.
        if (args.Contains("--flat-playlist"))
        {
            string warnings = await stderr;
            // yt-dlp can recover after a timeout. Do not retry a successful complete response.
            if (warnings.Contains("Incomplete data received", StringComparison.OrdinalIgnoreCase) ||
                warnings.Contains("Giving up after", StringComparison.OrdinalIgnoreCase))
                throw new EngineException(Failures.Classify(warnings, proxy.Enabled));
        }
        return await stdout;
    }

    static async Task<string> ReadStreamAsync(StreamReader stream, IProgress<Transfer>? progress, Action<string>? onEntry = null)
    {
        var output = new StringBuilder();
        while (await stream.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (onEntry != null)
                onEntry(line);
            else if (progress != null && ParseProgress(line) is { } transfer)
                progress.Report(transfer);
            else
                output.AppendLine(line);
        }
        return output.ToString();
    }
}
