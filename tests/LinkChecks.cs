using YtDlpManager;

static class LinkChecks
{
    public static void Run()
    {
        const string site = "https://www.youtube.com/";
        const string video = "AbC_1234-xY";
        const string list = "PLtest_12-34";
        const string channel = "UC0000000000000000000001";
        const string watch = site + "watch?v=" + video;
        const string playlist = site + "playlist?list=" + list;
        (string Input, LinkKind Kind, string Id, string Url)[] valid =
        [
            (" @example ", LinkKind.Channel, "example", site + "@example/videos"),
            ("@Пример", LinkKind.Channel, "Пример", site + "@" + Uri.EscapeDataString("Пример") + "/videos"),
            (channel, LinkKind.Channel, channel, site + "channel/" + channel + "/videos"),
            ("http://m.youtube.com/channel/" + channel + "/playlists?si=ignore", LinkKind.Channel, channel, site + "channel/" + channel + "/videos"),
            ("youtube.com/@example/live", LinkKind.Channel, "example", site + "@example/videos"),
            ("youtube.com/@example/shorts", LinkKind.Channel, "example", site + "@example/videos"),
            ("youtube.com/c/Example/about", LinkKind.Channel, "Example", site + "c/Example/videos"),
            ("youtube.com/user/Example", LinkKind.Channel, "Example", site + "user/Example/videos"),
            ("HTTP://M.YOUTUBE.COM/watch?t=20&v=" + video + "&si=trash#comments", LinkKind.Video, video, watch),
            ("youtu.be/" + video + "?si=trash&t=4", LinkKind.Video, video, watch),
            ("youtube.com/watch?v=" + video + "&ref=https://example.org/", LinkKind.Video, video, watch),
            ("https://www.youtu.be/" + video + "/", LinkKind.Video, video, watch),
            ("m.youtube.com/shorts/" + video + "?feature=share", LinkKind.Shorts, video, watch),
            ("https://youtube.com/live/" + video + "?start=2", LinkKind.Live, video, watch),
            (site + "watch?v=AbC%5F1234%2DxY", LinkKind.Video, video, watch),
            ("m.youtube.com/playlist?si=ignore&list=" + list + "#share", LinkKind.Playlist, list, playlist),
            (site + "playlist?list=WL", LinkKind.Playlist, "WL", site + "playlist?list=WL")
        ];
        foreach (var (input, kind, id, url) in valid)
        {
            if (YouTube.ParseLink(input) != new YouTubeLink(kind, id, url) ||
                YouTube.ParseLink(url)?.Url != url) throw new Exception("Unexpected destination for " + input);
            Console.WriteLine("OK  Canonical link " + kind);
        }

        foreach (var (input, kind) in new[]
        {
            (watch + "&list=" + list + "&index=4", LinkKind.Video),
            ("youtu.be/" + video + "?list=" + list, LinkKind.Video),
            (site + "shorts/" + video + "?list=" + list, LinkKind.Shorts),
            ("m.youtube.com/live/" + video + "?list=" + list, LinkKind.Live),
            (playlist + "&v=" + video, LinkKind.Video)
        })
        {
            var both = new YouTubeLink(kind, video, watch, new(LinkKind.Playlist, list, playlist));
            if (YouTube.ParseLink(input) != both) throw new Exception("Expected two destinations for " + input);
            Console.WriteLine("OK  Explicit video/playlist choice " + kind);
        }

        foreach (var input in new[]
        {
            "", "   ", "--exec", "-o output", "--proxy=http://example.org", "yt-dlp " + watch,
            "file:///watch?v=" + video, "ftp://youtube.com/@example", "javascript:" + watch,
            "https://youtube.com.example.org/@test", "https://@youtube.com/@test", "https://youtube.com:8080/@test",
            new UriBuilder(site + "@test") { UserName = "example" }.Uri.AbsoluteUri,
            new UriBuilder("https://example.org/@test") { UserName = "youtube.com" }.Uri.AbsoluteUri,
            "https://example.org/https://youtu.be/" + video, "youtu.be.example.org/" + video,
            "youтube.com/@test", "youtube.com\\@test", "youtube.com/@name%2Fvideos",
            "youtube.com/other/../@test", "youtube.com/%2e%2e/@test", "youtube.com/@name%0A",
            "youtube.com/channel/UCshort", "youtube.com/@test/other", "youtu.be/", "youtu.be/" + video + "/more",
            site + "watch", site + "watch?list=" + list, site + "watch?v=wrong", site + "watch?v=" + video + "x",
            site + "watch?v=abc%2Fdefg123", watch + "%0a", watch + "&v=" + video, watch + "&%76=other",
            watch + "&list", watch + "&list=", watch + "&list=--exec", watch + "&list=bad%20name",
            watch + "\n--exec", watch + " --exec", watch + "\r\n" + playlist, playlist + "&list=PLother",
            site + "playlist?list=a", site + "playlist?list=" + new string('a', 129), site + "playlist?list=%00ab",
            site + "shorts/" + video + "?v=" + video, site + "live/", site + "playlist?v=" + video,
            site + "watch?v=абвгдежзикл", "youtu.be/" + video + "?si=" + new string('a', 4100)
        })
        {
            if (YouTube.ParseLink(input) != null) throw new Exception("Invalid link accepted: " + input);
            Console.WriteLine("OK  Invalid link rejected");
        }
    }
}
