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
    internal const string StreamsId = ":streams";
    internal bool IsShorts => Id == ShortsId;
    internal bool IsStreams => Id == StreamsId;
    internal bool IsChannelTab => IsShorts || IsStreams;
    internal string? TabChannelId { get; private init; }
    internal static Playlist Shorts(string channelId) => new(ShortsId, "Shorts", null) { TabChannelId = channelId };
    internal static Playlist Streams(string channelId) => new(StreamsId, "Эфиры", null) { TabChannelId = channelId };
    internal static Playlist? ChannelTab(string channelId, string? id) => id switch
    {
        ShortsId => Shorts(channelId),
        StreamsId => Streams(channelId),
        _ => null
    };
    public string Url => TabChannelId is { } channel ? YouTube.TabUrl(channel, IsStreams) : YouTube.PlaylistUrl(Id);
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
    internal const string UnknownStream = "stream_unknown";
    internal static bool Available(string? status) => status is null or "not_live" or "was_live";
    public bool CanDownload => Available(LiveStatus);
    public string? UnavailableReason => LiveStatus switch
    {
        "is_upcoming" => "Эфир ещё не начался. Запись появится после завершения и обработки.",
        "is_live" => "Эфир идёт. Дождитесь готовой записи.",
        "post_live" => "YouTube обрабатывает запись. Попробуйте позже.",
        _ => CanDownload ? null : "Готовность записи пока не подтверждена."
    };
    public string Detail => LiveStatus switch
    {
        "is_live" => "Сейчас в эфире",
        "is_upcoming" => "Запланировано",
        "post_live" => "Идёт обработка записи",
        "was_live" => "Запись готова",
        _ when !CanDownload => "Нужно проверить запись",
        _ when Discovered is { } date => $"Найдено {date.ToLocalTime():dd.MM · HH:mm}",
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

    internal static string TabUrl(string channelId, bool streams) => IsChannelId(channelId)
        ? $"{Site}channel/{channelId}/{(streams ? "streams" : "shorts")}"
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
        var status = Text(item, "live_status");
        if (item.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True) status = "is_live";
        else if (status == null && item.TryGetProperty("was_live", out var past) && past.ValueKind == JsonValueKind.True)
            status = Video.UnknownStream;
        return new Video(id, string.IsNullOrEmpty(title) ? id : title, Number(item, "duration"), Thumbnail(item),
            Number(item, "view_count"), status, string.IsNullOrEmpty(author) ? null : author)
        {
            Published = PublicationDate(item),
            AuthorId = authorId != null && IsChannelId(authorId) ? authorId : null
        };
    }

    internal static SingleVideo ParseSingleVideo(string json, string expectedId, bool includePending = false, bool expectStream = false)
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
            if (expectStream && video.LiveStatus is null or "not_live")
                video = video with { LiveStatus = Video.UnknownStream };
            // --ignore-no-formats-error also returns metadata for scheduled and processing streams.
            bool listed = item.TryGetProperty("formats", out var formats);
            if (includePending && video.CanDownload && (video.LiveStatus == "was_live" || listed) &&
                (formats.ValueKind != JsonValueKind.Array || !formats.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.Object &&
                    (!f.TryGetProperty("has_drm", out var drm) || drm.ValueKind is JsonValueKind.False or JsonValueKind.Null) &&
                    (Text(f, "vcodec") is not (null or "none" or "images") || Text(f, "acodec") is not (null or "none")))))
            {
                if (video.LiveStatus != "was_live") throw new EngineException(Problem.Format);
                video = video with { LiveStatus = Video.UnknownStream };
            }
            if (!includePending && !video.CanDownload) throw new InvalidOperationException(video.UnavailableReason);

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

    internal static List<Video> ParseChannelTab(string json, string channelId, Playlist tab)
    {
        if (!tab.IsChannelTab || tab.TabChannelId != channelId) throw new InvalidDataException("Проверьте канал.");
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || (Text(root, "channel_id") ?? Text(root, "id")) != channelId ||
                Text(root, "_type") is not (null or "playlist") ||
                (Text(root, "webpage_url") is { } url && (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || !uri.AbsolutePath.TrimEnd('/').EndsWith(tab.IsStreams ? "/streams" : "/shorts", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException($"yt-dlp не подтвердил вкладку «{tab.Title}» выбранного канала.");

            var entries = Entries(root);
            var videos = new List<Video>();
            foreach (var item in entries.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null) continue;
                if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id || !VideoId.IsMatch(id))
                    throw new InvalidDataException($"Не удалось распознать список «{tab.Title}». Предыдущий список сохранён.");
                if (Text(item, "availability") is "needs_auth" or "subscriber_only" || ParseVideo(item) is not { } video) continue;
                if (video.AuthorId != null && video.AuthorId != channelId)
                    throw new InvalidDataException($"В списке «{tab.Title}» найден ролик другого канала.");
                if (tab.IsStreams && video.LiveStatus is null or "not_live")
                    video = video with { LiveStatus = Video.UnknownStream };
                videos.Add(video with { AuthorId = channelId });
            }
            if (entries.GetArrayLength() > 0 && videos.Count == 0)
                throw new InvalidDataException($"Во вкладке «{tab.Title}» нет доступных видео. Предыдущий список сохранён.");
            return videos.DistinctBy(v => v.Id).ToList();
        }
        catch (JsonException)
        {
            throw new InvalidDataException($"Не удалось прочитать список «{tab.Title}». Предыдущий список сохранён.");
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
