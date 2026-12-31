using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace YtDlpManager;

// Retain only the fields needed for selection. Media URLs, headers and fragments expire and stay out of SQLite.
internal sealed record FormatTrack(string Id, string Ext, string VideoCodec, string AudioCodec,
    int? Width, int? Height, double? Fps, double? AudioRate, string? Language, long? Bytes, bool Estimated)
{
    internal bool Video => VideoCodec != "none";
    internal bool Audio => AudioCodec != "none";
    internal bool Valid =>
        Id is { Length: > 0 and <= 48 } && Regex.IsMatch(Id, @"\A[0-9]+(?:[-_][A-Za-z0-9]+)*\z") &&
        ValidCodec(VideoCodec) && ValidCodec(AudioCodec) && (Video || Audio) &&
        (Video ? Ext is "mp4" or "webm" or "mkv" or "3gp" : Ext is "m4a" or "webm" or "mp4" or "opus");

    static bool ValidCodec(string value) => value is { Length: > 0 and <= 64 } and not ("unknown" or "images")
        && Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9._-]*\z");

    internal bool Matches(FormatTrack current) =>
        Id == current.Id && Ext == current.Ext && VideoCodec == current.VideoCodec && AudioCodec == current.AudioCodec &&
        (Width == null || Width == current.Width) && (Height == null || Height == current.Height) &&
        (Fps == null || Fps == current.Fps) && (Language == null || Language == current.Language);

    internal string Quality => !Video ? AudioCodec : (Width, Height) switch
    {
        (int w, int h) => $"{w} × {h}",
        (_, int h) => $"{h}p",
        _ => "Разрешение неизвестно"
    };

    [JsonIgnore] public string Heading => string.Join("  ·  ", new[]
    {
        Quality, Video && Fps.HasValue ? $"{Fps:0.##} кадр/с" : null,
        Audio && AudioRate.HasValue ? $"{AudioRate:0.#} кбит/с" : null, Audio ? Language : null
    }.Where(part => part != null));
    [JsonIgnore] public string Details => string.Join("  ·  ", new[]
    {
        Ext.ToUpperInvariant(), Video ? VideoCodec : null, Video && Audio ? AudioCodec : null, $"ID {Id}"
    }.Where(part => part != null));
    [JsonIgnore] public string Size => SizeText(Bytes, Estimated);

    internal static string SizeText(long? bytes, bool estimated) => bytes is not > 0 ? "Размер неизвестен" :
        (estimated ? "≈ " : "") + (bytes >= 1073741824 ? $"{bytes / 1073741824d:0.##} ГиБ"
            : bytes >= 1048576 ? $"{bytes / 1048576d:0.##} МиБ" : $"{Math.Ceiling(bytes.Value / 1024d)} КиБ");
}

// This choice belongs to the job snapshot only. Revalidate it after deserialization before building -f.
internal sealed record StreamChoice(FormatTrack Video, FormatTrack? Audio)
{
    internal string Selector => Audio == null ? Video.Id : $"{Video.Id}+{Audio.Id}";
    internal string Container => Audio == null ? Video.Ext : (Video.Ext, Audio.Ext) switch
    {
        ("mp4", "m4a" or "mp4") when Audio.AudioCodec.StartsWith("mp4a", StringComparison.Ordinal)
            || Audio.AudioCodec == "aac" => "mp4",
        ("webm", "webm" or "opus") when Audio.AudioCodec is "opus" or "vorbis" => "webm",
        _ => "mkv"
    };
    internal string Summary => $"{Video.Heading}  ·  {Container.ToUpperInvariant()}  ·  {Selector}" +
        (Audio == null ? "" : $"  ·  {Audio.Heading}");
    internal string Size => Audio == null ? Video.Size :
        FormatTrack.SizeText(Video.Bytes is long v && Audio.Bytes is long a && v <= long.MaxValue - a ? v + a : null, true);

    internal void Validate()
    {
        if (Video is not { Valid: true, Video: true } ||
            (Video.Audio ? Audio != null : Audio is not { Valid: true, Audio: true, Video: false } || Audio.Id == Video.Id))
            throw new ArgumentException("Выберите готовый файл или видео и отдельную звуковую дорожку.");
    }

    internal bool Available(IReadOnlyList<FormatTrack> tracks) =>
        tracks.Any(Video.Matches) && (Audio == null || tracks.Any(Audio.Matches));

    internal static IEnumerable<FormatTrack> Sounds(FormatTrack video, IEnumerable<FormatTrack> tracks) =>
        tracks.Where(a => !a.Video && a.Audio && a.Id != video.Id)
            .OrderByDescending(a => new StreamChoice(video, a).Container == video.Ext)
            .ThenByDescending(a => a.AudioRate);
}

public static partial class YouTube
{
    static IReadOnlyList<FormatTrack> ParseFormats(JsonElement item)
    {
        if (!item.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array) return [];
        var result = new List<FormatTrack>();
        foreach (var f in formats.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object || f.TryGetProperty("has_drm", out var drm) &&
                drm.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)) continue;
            string Field(string key) => Text(f, key)?.Trim().ToLowerInvariant() ?? "";
            int? Pixels(string key) => Number(f, key) is > 0 and <= 100000 and long n ? (int)n : null;
            double? Rate(string key) => f.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out var n) && n is > 0 and <= 100000 ? n : null;
            long? exact = Number(f, "filesize");
            long? bytes = exact is > 0 ? exact : Number(f, "filesize_approx");
            var language = Text(f, "language");
            var track = new FormatTrack(Text(f, "format_id") ?? "", Field("ext"), Field("vcodec"), Field("acodec"),
                Pixels("width"), Pixels("height"), Rate("fps"), Rate("abr"),
                language is { Length: <= 32 } && Regex.IsMatch(language, @"\A[a-zA-Z0-9_-]+\z") ? language : null,
                bytes is > 0 ? bytes : null, exact is not > 0);
            if (track.Valid) result.Add(track);
        }
        // Never guess which of two ambiguous IDs the extractor would select.
        return result.GroupBy(t => t.Id).Where(g => g.Count() == 1).Select(g => g.First())
            .OrderByDescending(t => t.Height).ThenByDescending(t => t.Fps).ToArray();
    }
}
