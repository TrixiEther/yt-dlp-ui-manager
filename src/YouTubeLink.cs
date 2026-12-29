namespace YtDlpManager;

internal enum LinkKind { Channel, Video, Shorts, Live, Playlist }

// Keep the two destinations separate. A video URL must never inherit the list parameter.
internal sealed record YouTubeLink(LinkKind Kind, string Id, string Url, YouTubeLink? Playlist = null);

public static partial class YouTube
{
    const string Site = "https://www.youtube.com/";

    // Called on every edit, including incomplete text. No I/O and no raw URL in the result.
    internal static YouTubeLink? ParseLink(string input)
    {
        string value = input.Trim();
        if (value.Length is 0 or > 4096 || value.StartsWith('-') || value.Contains('\\') ||
            value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return null;
        if (value.StartsWith('@')) value = Site + value;
        else if (IsChannelId(value)) value = Site + "channel/" + value;
        else if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                 !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) value = "https://" + value;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be" or "www.youtu.be"))
            return null;

        // Check the original path before System.Uri can collapse dot segments or escaped separators.
        int authority = value.IndexOf("://", StringComparison.Ordinal) + 3;
        int slash = value.IndexOfAny(['/', '?', '#'], authority);
        if (slash < 0 || value[slash] != '/' || value.AsSpan(authority, slash - authority).Contains('@')) return null;
        int end = value.IndexOfAny(['?', '#'], slash);
        var path = value[(slash + 1)..(end < 0 ? value.Length : end)];
        if (path.EndsWith('/')) path = path[..^1];
        var parts = path.Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (parts.Any(s => s is "" or "." or "..")) return null;

        string? video = null, list = null;
        foreach (var parameter in uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = parameter.Split('=', 2);
            switch (Uri.UnescapeDataString(pair[0]))
            {
                case "v":
                    if (video != null || pair.Length != 2) return null;
                    video = Uri.UnescapeDataString(pair[1]);
                    break;
                case "list":
                    if (list != null || pair.Length != 2) return null;
                    list = Uri.UnescapeDataString(pair[1]);
                    break;
            }
        }

        LinkKind kind = LinkKind.Video;
        if (uri.Host is "youtu.be" or "www.youtu.be")
        {
            if (parts.Length != 1 || video != null) return null;
            video = parts[0];
        }
        else if (parts is ["shorts" or "live", var id])
        {
            if (video != null) return null;
            kind = parts[0] == "shorts" ? LinkKind.Shorts : LinkKind.Live;
            video = id;
        }
        else if (parts is ["watch"])
        {
            if (video == null) return null;
        }
        else if (parts is ["playlist"])
        {
            if (list == null) return null;
        }
        else return video == null && list == null ? ParseChannel(parts) : null;

        if (list != null && (!PlaylistId.IsMatch(list) || list.StartsWith("--", StringComparison.Ordinal))) return null;
        var playlist = list == null ? null : new YouTubeLink(LinkKind.Playlist, list, Site + "playlist?list=" + list);
        if (video == null) return playlist;
        return VideoId.IsMatch(video) ? new(kind, video, Site + "watch?v=" + video, playlist) : null;
    }

    static YouTubeLink? ParseChannel(string[] parts)
    {
        bool handle = parts[0].StartsWith('@');
        int length = handle ? 1 : 2;
        if (parts.Length < length || parts.Length > length + 1
            || (parts.Length > length && parts[^1] is not ("featured" or "videos" or "shorts"
                or "streams" or "playlists" or "community" or "about" or "live" or "posts"))) return null;

        var name = handle ? parts[0][1..] : parts[1];
        if (!Name.IsMatch(name) || name is "." or ".." || (!handle && parts[0] is not ("user" or "c" or "channel"))
            || (parts[0] == "channel" && !IsChannelId(name))) return null;

        var prefix = handle ? "@" : parts[0] + "/";
        return new(LinkKind.Channel, name, Site + prefix + Uri.EscapeDataString(name) + "/videos");
    }
}
