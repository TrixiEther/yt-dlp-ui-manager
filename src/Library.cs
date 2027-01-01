using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace YtDlpManager;

public abstract record CatalogSource(string Id, string Name);

public sealed record Channel(string Id, string Name, string? Avatar = null) : CatalogSource(Id, Name)
{
    [JsonIgnore] public string Url => $"https://www.youtube.com/channel/{Id}/videos";
    [JsonIgnore] public string Initial => StringInfo.GetNextTextElement(Name).ToUpperInvariant();
}

internal sealed record PlaylistSource(string PlaylistId, string? Owner, string? OwnerId)
    : CatalogSource("playlist:" + PlaylistId, Owner ?? "Плейлисты");

public sealed record Playlist(string Id, string Title, string? Thumbnail, int? Count = null)
{
    internal PlaylistSource? Source { get; init; }
    // A channel tab uses the same ordered links as a playlist. ':' cannot occur in a YouTube playlist ID.
    internal const string ShortsId = ":shorts";
    internal bool IsShorts => Id == ShortsId;
    internal string? ShortsChannelId { get; private init; }
    internal static Playlist Shorts(string channelId) => new(ShortsId, "Shorts", null) { ShortsChannelId = channelId };
    public string Url => ShortsChannelId is { } channel ? YouTube.ShortsUrl(channel) : YouTube.PlaylistUrl(Id);
    public string Summary => Count is null ? "Открыть плейлист" :
        Source?.Owner is { } owner ? $"{Count} видео  ·  {owner}" : $"{Count} видео";
}

public sealed record Video(string Id, string Title, long? Seconds, string? Thumbnail, long? Views, string? LiveStatus, string? Author = null)
{
    public DateOnly? Published { get; init; }
    public string? AuthorId { get; init; }
    internal Channel? AuthorChannel => AuthorId != null && YouTube.IsChannelId(AuthorId) && !string.IsNullOrWhiteSpace(Author)
        ? new Channel(AuthorId, Author) : null;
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

// A playlist's owner determines the folder, but only the video's author can be followed here.
internal sealed record SingleVideo(Video Video, CatalogSource? Source = null, Playlist? Playlist = null)
{
    public Channel? Author => Video.AuthorChannel;
    internal IReadOnlyList<FormatTrack> Formats { get; init; } = [];
}

public static partial class YouTube
{
    public const int PageSize = 30;
    static readonly Regex ChannelId = new(@"^UC[A-Za-z0-9_-]{22}\z");
    static readonly Regex VideoId = new(@"^[A-Za-z0-9_-]{11}\z");
    static readonly Regex Name = new(@"^[\p{L}\p{M}\p{N}_.\-·]+\z");
    static readonly Regex PlaylistId = new(@"^[A-Za-z0-9_-]{2,128}\z");

    public static bool IsChannelId(string id) => ChannelId.IsMatch(id);

    internal static string ShortsUrl(string channelId) => IsChannelId(channelId)
        ? $"{Site}channel/{channelId}/shorts"
        : throw new ArgumentException("Некорректный ID канала.");

    internal static string WatchUrl(string id) => VideoId.IsMatch(id)
        ? Site + "watch?v=" + id
        : throw new ArgumentException("Некорректный ID видео.");

    internal static string PlaylistUrl(string id) => PlaylistId.IsMatch(id) && !id.StartsWith("--", StringComparison.Ordinal)
        ? Site + "playlist?list=" + id
        : throw new ArgumentException("Некорректный ID плейлиста.");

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

    static DateOnly? PublicationDate(JsonElement item)
    {
        // yt-dlp returns calendar dates in UTC. Never substitute the date of discovery.
        foreach (var key in new[] { "upload_date", "release_date" })
            if (DateOnly.TryParseExact(Text(item, key), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)) return date;
        var timestamp = Number(item, "timestamp") ?? Number(item, "release_timestamp");
        return timestamp is > 0 and <= 253402300799
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).UtcDateTime) : null;
    }

    public static Video? ParseVideo(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id
            || !VideoId.IsMatch(id) || Text(item, "availability") is "private" or "premium_only"
            || Text(item, "title") is "[Private video]" or "[Deleted video]") return null;
        string? title = Text(item, "title")?.Trim();
        string? author = Text(item, "channel")?.Trim();
        if (string.IsNullOrEmpty(author)) author = Text(item, "uploader")?.Trim();
        var authorId = Text(item, "channel_id") ?? Text(item, "uploader_id");
        return new Video(id, string.IsNullOrEmpty(title) ? id : title, Number(item, "duration"), Thumbnail(item),
            Number(item, "view_count"), Text(item, "live_status"), string.IsNullOrEmpty(author) ? null : author)
        {
            Published = PublicationDate(item),
            AuthorId = authorId != null && IsChannelId(authorId) ? authorId : null
        };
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

            return new(video, video.AuthorChannel) { Formats = ParseFormats(item) };
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Не удалось прочитать данные видео. Повторите запрос.");
        }
    }

    internal static ScanResult ParseDirectPlaylist(string json, string expectedId)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "_type") is not (null or "playlist") ||
                Text(root, "id") != expectedId || !PlaylistId.IsMatch(expectedId))
                throw new InvalidDataException("yt-dlp не подтвердил ID выбранного плейлиста.");
            if (Text(root, "availability") is "private" or "needs_auth" or "subscriber_only" or "premium_only")
                throw new EngineException(Problem.Access);
            var title = Text(root, "title")?.Trim();
            if (string.IsNullOrEmpty(title)) throw new InvalidDataException("Не удалось получить название плейлиста.");

            var entries = Entries(root);
            var videos = entries.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Object && Text(e, "availability") is not ("needs_auth" or "subscriber_only"))
                .Select(ParseVideo).OfType<Video>().DistinctBy(v => v.Id).ToList();
            if (entries.GetArrayLength() > 0 && videos.Count == 0)
                throw new InvalidDataException("В плейлисте нет доступных видео. Локальные данные сохранены.");
            var owner = Text(root, "channel")?.Trim();
            if (string.IsNullOrEmpty(owner)) owner = Text(root, "uploader")?.Trim();
            var ownerId = Text(root, "channel_id") ?? Text(root, "uploader_id");
            var source = new PlaylistSource(expectedId, string.IsNullOrEmpty(owner) ? null : owner,
                ownerId != null && IsChannelId(ownerId) ? ownerId : null);
            var playlist = new Playlist(expectedId, title, Thumbnail(root), videos.Count) { Source = source };
            return new(videos, true, DirectPlaylist: playlist);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Не удалось прочитать данные плейлиста. Повторите запрос.");
        }
    }

    internal static List<Video> ParseShorts(string json, string channelId)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || (Text(root, "channel_id") ?? Text(root, "id")) != channelId ||
                Text(root, "_type") is not (null or "playlist") ||
                (Text(root, "webpage_url") is { } url && (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || !uri.AbsolutePath.TrimEnd('/').EndsWith("/shorts", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("yt-dlp не подтвердил вкладку Shorts выбранного канала.");

            var entries = Entries(root);
            var videos = new List<Video>();
            foreach (var item in entries.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null) continue;
                if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id || !VideoId.IsMatch(id))
                    throw new InvalidDataException("Не удалось распознать список Shorts. Предыдущий список сохранён.");
                if (Text(item, "availability") is "needs_auth" or "subscriber_only" || ParseVideo(item) is not { } video) continue;
                if (video.AuthorId != null && video.AuthorId != channelId)
                    throw new InvalidDataException("В списке Shorts найден ролик другого канала.");
                videos.Add(video with { AuthorId = channelId });
            }
            if (entries.GetArrayLength() > 0 && videos.Count == 0)
                throw new InvalidDataException("Нет доступных роликов Shorts. Предыдущий список сохранён.");
            return videos.DistinctBy(v => v.Id).ToList();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Не удалось прочитать список Shorts. Предыдущий список сохранён.");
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
