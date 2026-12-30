using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

// Local test double only. There is deliberately no network client.
Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length > 0 && args[^1] == "--version")
{
    Console.WriteLine("offline-test");
    return 0;
}

const string playlist = "https://www.youtube.com/playlist?list=";
if (args.Length > 2 && args[^2] == "--" && args[^1].StartsWith(playlist, StringComparison.Ordinal)
    && args.Count(a => a.StartsWith("https://", StringComparison.Ordinal)) == 1
    && args.Contains("--flat-playlist") && args.Contains("--ignore-config") && args.Contains("--abort-on-error")
    && args.Contains("-J") && args.Contains("--simulate"))
{
    switch (args[^1][playlist.Length..])
    {
        case "PLdirect":
            Console.WriteLine("""
                {"_type":"playlist","id":"PLdirect","title":"Путешествие к звёздам","uploader":"Мир науки",
                 "entries":[{"id":"Video_00002","title":"Звёзды и туманности","channel":"Открытый космос","duration":606},
                            null,{"id":"Video_00003","title":"[Deleted video]"},
                            {"id":"Video_00001","title":"Свет далёких галактик","uploader":"Физика","duration":1220}]}
                """);
            return 0;
        case "PLoverlap":
            Console.WriteLine("""
                {"_type":"playlist","id":"PLoverlap","title":"Космос","uploader":"Мир науки",
                 "entries":[{"id":"Video_00002","title":"Звёзды и туманности"},
                            {"id":"Single_0001","title":"Сияние"},
                            {"id":"Video_00004","title":"Ожидается","live_status":"is_upcoming"},
                            {"id":"Video_00005","title":"Солнце"}]}
                """);
            return 0;
        case "PLmissing":
            Console.Error.WriteLine("ERROR: Unexpected details " + args[^1]);
            return 1;
        case "PLpartial":
            Console.WriteLine("""{"id":"PLpartial","title":"Обрыв","entries":[{"id":"Video_00001","title":"Часть"}]}""");
            Console.Error.WriteLine("WARNING: Incomplete data received");
            return 0;
    }
}

const string authorUrl = "https://www.youtube.com/channel/UC0000000000000000000002";
if (args.Length > 2 && args[^2] == "--" && args.Contains("--flat-playlist") && args.Contains("-J") &&
    args[^1] is authorUrl + "/videos" or authorUrl + "/playlists")
{
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        channel_id = "UC0000000000000000000002", channel = "Мир природы",
        entries = args[^1].EndsWith("/videos") ? new[] { new { id = "Single_0008", title = "Ледники" } } : []
    }));
    return 0;
}

const string watch = "https://www.youtube.com/watch?v=";
if (args.Length > 2 && args[^2] == "--" && args[^1].StartsWith(watch, StringComparison.Ordinal)
    && args.Count(a => a.StartsWith("https://", StringComparison.Ordinal)) == 1
    && args.Contains("--no-playlist") && args.Contains("--ignore-config"))
{
    var id = args[^1][watch.Length..];
    if (args.Contains("--simulate") && args.Contains("--dump-single-json"))
    {
        switch (id)
        {
            case "Single_0001":
            case "Single_0005":
            case "Single_0008":
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id, title = id == "Single_0008" ? "Ледники" : "Как устроено северное сияние", channel = "Мир природы",
                    upload_date = "20240229", thumbnail = id == "Single_0001" ? "https://i.ytimg.com/vi/Single_0001/hqdefault.jpg" : null,
                    channel_id = "UC0000000000000000000002", duration = 492, live_status = "not_live"
                }));
                return 0;
            case "Single_0007":
                Console.WriteLine("""{"id":"Single_0007","title":" ","upload_date":"20240230"}""");
                return 0;
            case "Single_0002":
                Console.Error.WriteLine("ERROR: Private video");
                return 1;
            case "Single_0003":
                Console.Error.WriteLine("ERROR: HTTP Error 503");
                return 1;
            case "Single_0004":
                Thread.Sleep(TimeSpan.FromSeconds(30));
                return 1;
            case "Single_0006":
                Console.Error.WriteLine("ERROR: Unexpected details " + args[^1]);
                return 1;
        }
    }

    if (id == "Single_0005" && args.Contains("--no-simulate"))
    {
        Console.Error.WriteLine("ERROR: Connection reset");
        return 1;
    }

    if (id == "Single_0001" && args.Contains("--no-simulate") && args.Contains("--no-overwrites")
        && args.Contains("after_move:DL_FILE:%(filepath)j") && args.Contains("-P") && args.Contains("-o"))
    {
        var target = Path.GetFullPath(args[Array.IndexOf(args, "-P") + 1]);
        var checks = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "checks"));
        var relative = Path.GetRelativePath(checks, target).Split(Path.DirectorySeparatorChar);
        if (relative is not [var run, "single", "output", "Мир природы", "Без плейлиста"] ||
            !Guid.TryParseExact(run, "N", out _) ||
            !args[Array.IndexOf(args, "-o") + 1].EndsWith("[Single_0001].%(ext)s", StringComparison.Ordinal)) return 1;
        var file = Path.Combine(target, "Fixture [Single_0001].mp4");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write("test data"u8);
        Console.WriteLine("DL_FILE:" + JsonSerializer.Serialize(file));
        return 0;
    }
}

Console.Error.WriteLine("ERROR: Unexpected arguments for the offline fixture.");
return 1;
