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

    public async Task<Page> ReadPageAsync(string channelUrl, CancellationToken token)
    {
        var url = YouTube.ChannelUrl(channelUrl);
        string json = await MetadataAsync(["--flat-playlist", "-J", "--playlist-items",
            $"1:{YouTube.PageSize + 1}", "--", url], token).ConfigureAwait(false);
        return YouTube.ParsePage(json);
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
        "--match-filters", "!is_live & live_status!=?is_upcoming",
        .. (job.Profile ?? DownloadProfile.Best).Arguments(),
        "-P", job.Folder, "-o", DownloadPaths.Template(job),
        "--progress", "--newline", "--progress-delta", "0.3",
        "--progress-template", "download:" + ProgressPrefix + "%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
        "--progress-template", "postprocess:" + Processing,
        "--print", "after_move:" + FilePrefix + "%(filepath)j",
        "--", $"https://www.youtube.com/watch?v={job.VideoId}"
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

    internal async Task<string> DownloadAsync(DownloadJob job, IProgress<Transfer> progress, CancellationToken token)
    {
        var args = DownloadOptions(job);
        Directory.CreateDirectory(job.Folder);
        var output = await RunAsync(args, progress, token);
        var file = CompletedFile(output, job.Folder);
        if (DownloadPaths.IdFromPath(file) != job.VideoId)
            throw new InvalidDataException("Идентификатор итогового файла не совпадает с заданием.");
        if (job.Profile is { Container: not "auto" } profile &&
            !Path.GetExtension(file).Equals("." + profile.Container, StringComparison.OrdinalIgnoreCase))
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
            throw new IOException("Не удалось найти готовый видеофайл в выбранной папке.");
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

    async Task<string> RunAsync(string[] args, IProgress<Transfer>? progress, CancellationToken token, Action<string>? onEntry = null)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in ProcessArguments(args))
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить yt-dlp.");
        using var registration = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        });

        var stdout = ReadStreamAsync(process.StandardOutput, progress, onEntry);
        var stderr = ReadStreamAsync(process.StandardError, progress);
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var errors = (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var reason = errors.LastOrDefault(s => s.StartsWith("ERROR:", StringComparison.Ordinal))
                         ?? errors.LastOrDefault() ?? $"Ошибка yt-dlp (код {process.ExitCode}).";
            var problem = Failures.Classify(reason);
            if (problem != Problem.Other) throw new EngineException(problem);
            if (reason.Contains("does not have a videos tab", StringComparison.OrdinalIgnoreCase))
                reason = "На канале нет вкладки «Видео». В этой версии доступны обычные публикации.";
            throw new InvalidOperationException(reason);
        }
        // Some incomplete playlist responses only produce warnings with a successful exit code.
        if (args.Contains("--flat-playlist"))
        {
            string warnings = await stderr;
            // yt-dlp can recover after a timeout. Do not retry a successful complete response.
            if (warnings.Contains("Incomplete data received", StringComparison.OrdinalIgnoreCase) ||
                warnings.Contains("Giving up after", StringComparison.OrdinalIgnoreCase))
                throw new EngineException(Failures.Classify(warnings));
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
