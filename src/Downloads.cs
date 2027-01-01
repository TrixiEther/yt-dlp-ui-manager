using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtDlpManager;

internal enum DownloadState { Queued, Running, Completed, Cancelled, Failed }
internal enum FileState { Present, Missing, Unavailable }

internal record DownloadJob(long Id, string VideoId, string Title, string? Thumbnail, string Channel,
    string? Playlist, string Root, string Folder, DownloadState State, DateTimeOffset Created, DateTimeOffset? Ended,
    string? FilePath, long? Bytes, string? Error, bool Imported, DownloadProfile? Profile = null)
{
    public string? Author { get; init; }
    public long? Seconds { get; init; }
    public DateOnly? Published { get; init; }
    public long? AutoWatchId { get; init; }
    public AutoSchedule? Schedule { get; init; }
    public DateTimeOffset? RetryAt { get; init; }
    public DateTimeOffset? NetworkDue { get; init; }
    public int NetworkAttempts { get; init; }
    public string? AutomaticInfo => Schedule == null ? null : "Авто  ·  " + Schedule.Summary
        + $"  ·  Резерв {Schedule.ReserveGiB} ГиБ" + (Active && RetryAt != null ? $"  ·  Повтор в {RetryAt.Value.ToLocalTime():HH:mm}" : "");
    internal string? AudioFormat => Profile == null ? DownloadPaths.AudioFormat(FilePath) : Profile.AudioFormat;
    internal bool IsAudio => AudioFormat != null;
    internal const string SharedId = "У видео и аудио общий YouTube ID. Второй файл не создаётся.";
    public string ProfileLabel => Imported && AudioFormat is { } audio ? $"Только аудио  ·  {DownloadProfile.FormatLabel(audio)}"
        : Profile == null || Imported ? ""
        : Profile.AudioFormat != null ? $"{Profile.Description}  ·  {Profile.Name}"
        : Profile.Streams is { } streams ? $"{streams.Summary}  ·  {Profile.Name}"
        : Profile.Name == DownloadProfile.HeightLabel(Profile.MaxHeight) ? Profile.Description
        : $"{Profile.Name}  ·  {Profile.Description}";
    public bool Active => State is DownloadState.Queued or DownloadState.Running;
    public bool IsCurrentAttempt { get; init; } = true;
    public bool Retryable => IsCurrentAttempt && State is DownloadState.Cancelled or DownloadState.Failed;
    public string Location => FilePath ?? Folder;
    public string Source => Playlist == null ? Channel : $"{Channel}  /  {Playlist}";
    public string Info => $"{(Ended ?? Created).ToLocalTime():dd.MM.yyyy HH:mm}    ·    {VideoId}"
        + (Active && NetworkDue != null ? $"  ·  Повтор {NetworkAttempts}/3 в {NetworkDue.Value.ToLocalTime():HH:mm}" : "")
        + (Bytes is long size ? $"    ·    {size / 1048576d:0.##} МБ" : "");
    public FileState Availability { get; init; }
    public bool CanOpen => State == DownloadState.Completed && Availability == FileState.Present;
    public bool CanLocate => IsCurrentAttempt && State == DownloadState.Completed && !CanOpen;
    public bool CanReplace => CanLocate && Availability == FileState.Missing;
    public string Label => State switch
    {
        DownloadState.Running => "Скачивается",
        DownloadState.Queued when NetworkDue != null => "Ожидает сеть",
        DownloadState.Queued when RetryAt != null => "Ожидает диск",
        DownloadState.Queued when Schedule != null => "По расписанию",
        DownloadState.Queued => "В очереди",
        DownloadState.Cancelled => "Отменено",
        DownloadState.Failed => "Ошибка",
        _ when Availability == FileState.Unavailable => "Диск недоступен",
        _ when Availability == FileState.Missing => "Файл не найден",
        _ when Imported => "Найдено на диске",
        _ => "Скачано"
    };
}

internal static class DownloadPaths
{
    const string Other = "Без плейлиста";
    static readonly Regex Reserved = new(@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex FileId = new(@"\[([a-zA-Z0-9_-]{11})\]$");
    static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".avi", ".flv", ".3gp", ".ts", ".mpg", ".mpeg" };
    static readonly Regex Staging = new(@"(?:^|[\\/])\.fmt-[a-fA-F0-9]{12}[\\/]", RegexOptions.IgnoreCase);

    public static string? AudioFormat(string? path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        if (extension.Length > 1)
            foreach (var format in DownloadProfile.AudioFormats)
                if (extension[1..].Equals(format, StringComparison.OrdinalIgnoreCase)) return format;
        return null;
    }

    static bool IsMedia(string path) => Media.Contains(Path.GetExtension(path)) || AudioFormat(path) != null;

    public static string Root(string path)
    {
        path = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\") || path.StartsWith(@"\\?\"))
            throw new ArgumentException("Укажите полный путь к папке загрузки.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static string Segment(string name, int maxLength = 54)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Normalize(NormalizationForm.FormC).Select(c =>
            invalid.Contains(c) || c == '%' ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (Reserved.IsMatch(clean)) clean = "_" + clean;
        if (clean.Length > maxLength)
            clean = clean[..(char.IsHighSurrogate(clean[maxLength - 1]) ? maxLength - 1 : maxLength)].TrimEnd('.', ' ');
        return string.IsNullOrEmpty(clean) ? "Без названия" : clean;
    }

    public static string Folder(string root, string channel, string? playlist)
    {
        var path = Path.GetFullPath(Path.Combine(root, channel, playlist ?? Other));
        if (Path.GetRelativePath(root, path).StartsWith(@"..\", StringComparison.Ordinal)
            || path.Length > 210)
            throw new ArgumentException("Путь к папке слишком длинный. Выберите более короткий корневой путь.");
        return path;
    }

    public static string Template(DownloadJob job)
    {
        var folder = StreamFolder(job) ?? job.Folder;
        var name = Segment(job.Title, Math.Clamp(235 - folder.Length - 20, 10, 110));
        return $"{name} [{job.VideoId}].%(ext)s";
    }

    // IDs can be reassigned to another language or encoding. Keep estimates out of the resume key.
    public static string? StreamFolder(DownloadJob job)
    {
        var choice = job.Profile?.Streams;
        if (choice == null && !job.IsAudio) return null;
        static object? Track(FormatTrack? t) => t == null ? null : new
        {
            t.Id, t.Ext, t.VideoCodec, t.AudioCodec, t.Width, t.Height, t.Fps, t.Language
        };
        var key = SHA256.HashData(choice == null
            ? JsonSerializer.SerializeToUtf8Bytes(new { job.VideoId, job.AudioFormat })
            : JsonSerializer.SerializeToUtf8Bytes(new
        {
            job.VideoId, Video = Track(choice.Video), Audio = Track(choice.Audio)
        }));
        return Path.Combine(job.Folder, ".fmt-" + Convert.ToHexStringLower(key.AsSpan(0, 6)));
    }

    public static string PreviewPath(DownloadJob job) =>
        job.FilePath ?? Path.Combine(job.Folder, Template(job).Replace("%(ext)s",
            job.Profile?.OutputContainer is null or "auto" ? "<формат>" : job.Profile.OutputContainer));

    public static string? IdFromPath(string path)
    {
        if (!IsMedia(path)) return null;
        var match = FileId.Match(Path.GetFileNameWithoutExtension(path));
        return match.Success ? match.Groups[1].Value : null;
    }

    public static FileState Inspect(string path)
    {
        try
        {
            if (!Directory.Exists(Path.GetPathRoot(path))) return FileState.Unavailable;
            var file = new FileInfo(path);
            return file.Length > 0 ? FileState.Present : FileState.Missing;
        }
        catch (FileNotFoundException) { return FileState.Missing; }
        catch (DirectoryNotFoundException) { return FileState.Missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return FileState.Unavailable; }
    }

    // The old application saved files directly under Root. Never treat fragments or .part files as completed.
    public static string? FindExisting(DownloadJob job)
    {
        foreach (var dir in new[] { job.Folder, job.Root }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, $"*[{job.VideoId}].*"))
                if (IdFromPath(file) == job.VideoId && Inspect(file) == FileState.Present) return file;
        }
        return null;
    }

    public static IEnumerable<string> MediaFiles(string directory, CancellationToken token)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        foreach (var path in Directory.EnumerateFiles(directory, "*", options))
        {
            token.ThrowIfCancellationRequested();
            // Staging may contain a complete source track after a failed conversion.
            if (IsMedia(path) && !Staging.IsMatch(path)) yield return path;
        }
    }

    public static void CheckMedia(string path, DownloadJob job)
    {
        if (!IsMedia(path) || Staging.IsMatch(path) || Inspect(path) != FileState.Present)
            throw new IOException("Файл недоступен, пуст или ещё обрабатывается.");
        if (IdFromPath(path) is { } other && other != job.VideoId)
            throw new InvalidDataException("В имени файла указан ID другого ролика.");
        if (AudioFormat(path) != job.AudioFormat)
            throw new InvalidDataException("Найден файл другого формата. " + DownloadJob.SharedId);
    }
}
