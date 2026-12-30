using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace YtDlpManager;

public sealed record Channel(string Id, string Name, string? Avatar = null)
{
    [JsonIgnore] public string Url => $"https://www.youtube.com/channel/{Id}/videos";
    [JsonIgnore] public string Initial => StringInfo.GetNextTextElement(Name).ToUpperInvariant();
}

public sealed record Playlist(string Id, string Title, string? Thumbnail, int? Count = null)
{
    public string Url => $"https://www.youtube.com/playlist?list={Id}";
    public string Summary => Count is null ? "Открыть плейлист" : $"{Count} видео";
}

public sealed record Video(string Id, string Title, long? Seconds, string? Thumbnail, long? Views, string? LiveStatus, string? Author = null)
{
    public string? NewsSource { get; init; }
    public bool Unread { get; init; }
    public DateTimeOffset? Discovered { get; init; }
    public string Byline => NewsSource ?? Author ?? "";
    public string Duration => Seconds is not long t || t <= 0 ? "" : t >= 3600
        ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}";
    public string Url => $"https://www.youtube.com/watch?v={Id}";
    public bool CanDownload => LiveStatus is not ("is_live" or "is_upcoming" or "post_live");
    public string Detail => Discovered is { } date ? $"Найдено {date.ToLocalTime():dd.MM · HH:mm}" : LiveStatus switch
    {
        "is_live" => "Сейчас в эфире",
        "is_upcoming" => "Запланировано",
        "post_live" => "Идёт обработка",
        _ => Views is long count ? $"Просмотров — {count.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))}" : "Видео"
    };
}

public sealed record Page(Channel Channel, List<Video> Videos, bool HasMore);

// An optional author identity for folder naming only. It is never added to Channels.
internal sealed record SingleVideo(Video Video, Channel? Author);

public static partial class YouTube
{
    public const int PageSize = 30;
    static readonly Regex ChannelId = new(@"^UC[A-Za-z0-9_-]{22}\z");
    static readonly Regex VideoId = new(@"^[A-Za-z0-9_-]{11}\z");
    static readonly Regex Name = new(@"^[\p{L}\p{M}\p{N}_.\-·]+\z");
    static readonly Regex PlaylistId = new(@"^[A-Za-z0-9_-]{2,128}\z");

    public static bool IsChannelId(string id) => ChannelId.IsMatch(id);

    internal static string WatchUrl(string id) => VideoId.IsMatch(id)
        ? Site + "watch?v=" + id
        : throw new ArgumentException("Некорректный ID видео.");

    public static string ChannelUrl(string input) =>
        ParseLink(input) is { Kind: LinkKind.Channel } channel ? channel.Url :
        throw new ArgumentException("Введите @имя канала или ссылку на его страницу на YouTube.");

    static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    static long? Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var n) && n is >= 0 and < long.MaxValue ? (long)n : null;

    static IEnumerable<JsonElement> Images(JsonElement item) =>
        item.TryGetProperty("thumbnails", out var images) && images.ValueKind == JsonValueKind.Array
            ? images.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object)
            : [];

    static string? Thumbnail(JsonElement item) => Text(item, "thumbnail")
        ?? Images(item).Select(i => Text(i, "url")).LastOrDefault(url => url != null);

    static string? Avatar(JsonElement item) =>
        Images(item).Where(i => Number(i, "width") is > 0 && Number(i, "width") == Number(i, "height"))
            .Select(i => Text(i, "url")).FirstOrDefault(url => url != null)
        ?? Images(item).Where(i => Text(i, "id") == "avatar_uncropped").Select(i => Text(i, "url")).FirstOrDefault();

    static JsonElement Entries(JsonElement root)
    {
        if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("yt-dlp не вернул список публикаций.");
        return entries;
    }

    public static Video? ParseVideo(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id
            || !VideoId.IsMatch(id) || Text(item, "availability") is "private" or "premium_only"
            || Text(item, "title") is "[Private video]" or "[Deleted video]") return null;
        return new Video(id, Text(item, "title") ?? id, Number(item, "duration"), Thumbnail(item),
            Number(item, "view_count"), Text(item, "live_status"), Text(item, "channel") ?? Text(item, "uploader"));
    }

    internal static SingleVideo ParseSingleVideo(string json, string expectedId)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var item = document.RootElement;
            if (item.ValueKind != JsonValueKind.Object || item.TryGetProperty("entries", out _) ||
                Text(item, "_type") is not (null or "video") || Text(item, "id") != expectedId)
                throw new InvalidDataException("yt-dlp не подтвердил ID выбранного видео.");

            if (Text(item, "availability") is "needs_auth" or "subscriber_only" || ParseVideo(item) is not { } video)
                throw new EngineException(Problem.Access);
            if (!video.CanDownload || item.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True)
                throw new InvalidOperationException("Видео пока недоступно для скачивания. Дождитесь окончания эфира или обработки записи.");

            string? author = string.IsNullOrWhiteSpace(video.Author) ? null : video.Author.Trim();
            var channel = Text(item, "channel_id") is { } id && IsChannelId(id) && author != null
                ? new Channel(id, author) : null;
            return new(video with { Author = author, Title = string.IsNullOrWhiteSpace(video.Title) ? video.Id : video.Title }, channel);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Не удалось прочитать данные видео. Повторите запрос.");
        }
    }

    public static Page ParsePage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string? id = Text(root, "channel_id") ?? Text(root, "id");
        string? name = Text(root, "channel") ?? Text(root, "uploader") ?? Text(root, "title");
        if (id is null || !IsChannelId(id) || string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("yt-dlp не вернул данные канала. Проверьте ссылку и версию утилиты.");

        var entries = Entries(root);
        var videos = entries.EnumerateArray().Take(PageSize).Select(ParseVideo).OfType<Video>().ToList();
        if (entries.GetArrayLength() > 0 && videos.Count == 0)
            throw new InvalidDataException("Не удалось распознать видео канала. Локальные данные сохранены.");
        return new Page(new Channel(id, name.Trim(), Avatar(root)), videos, entries.GetArrayLength() > PageSize);
    }

    public static List<Playlist> ParsePlaylists(string json, string channelId)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if ((Text(root, "channel_id") ?? Text(root, "id")) != channelId)
            throw new InvalidDataException("Список плейлистов относится к другому каналу.");
        var entries = Entries(root);
        var playlists = new List<Playlist>();
        foreach (var item in entries.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id
                || !PlaylistId.IsMatch(id) || Text(item, "ie_key") == "Youtube") continue;
            playlists.Add(new Playlist(id, Text(item, "title") ?? id, Thumbnail(item)));
        }
        if (entries.GetArrayLength() > 0 && playlists.Count == 0)
            throw new InvalidDataException("Не удалось распознать плейлисты канала.");
        return playlists.DistinctBy(p => p.Id).ToList();
    }
}
