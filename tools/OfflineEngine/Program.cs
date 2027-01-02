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
if (args.Length > 2 && args[^2] == "--" && args.Contains("--flat-playlist") && args.Contains("-J")
    && args.Contains("--playlist-items"))
{
    if (args[^1] == "https://www.youtube.com/@onlyshorts/videos")
    {
        Console.Error.WriteLine("ERROR: This channel does not have a videos tab");
        return 1;
    }
    if (args[^1] == "https://www.youtube.com/@onlyshorts/shorts" && args.Contains("--simulate") &&
        args[Array.IndexOf(args, "--playlist-items") + 1] == "1")
    {
        Console.WriteLine("""{"channel_id":"UC0000000000000000000002","channel":"Мир природы","entries":[{"id":"Short_00001"}]}""");
        return 0;
    }
}

if (args.Length > 2 && args[^2] == "--" && args[^1].EndsWith("/shorts", StringComparison.Ordinal)
    && args.Contains("--flat-playlist") && args.Contains("--abort-on-error") && args.Contains("--ignore-config")
    && args.Contains("-J") && args.Contains("--simulate") && !args.Contains("--no-simulate"))
{
    switch (args[^1])
    {
        case authorUrl + "/shorts":
            Console.WriteLine("""
                {"_type":"playlist","channel_id":"UC0000000000000000000002",
                 "entries":[{"id":"Short_00001","title":"Полярная ночь","duration":36},
                            {"id":"Single_0008","title":"Ледники","duration":49},
                            {"id":"Short_00001","title":"Повтор"},null,{"id":"Short_00002","title":"[Private video]"}]}
                """);
            return 0;
        case "https://www.youtube.com/channel/UC0000000000000000000003/shorts":
            Console.Error.WriteLine("ERROR: This channel does not have a shorts tab " + args[^1]);
            return 1;
        case "https://www.youtube.com/channel/UC0000000000000000000004/shorts":
            Console.WriteLine("""{"channel_id":"UC0000000000000000000004","entries":[]}""");
            return 0;
        case "https://www.youtube.com/channel/UC0000000000000000000005/shorts":
            Console.WriteLine("""{"channel_id":"UC0000000000000000000005","entries":[{"id":"Short_00001"}]}""");
            Console.Error.WriteLine("WARNING: Incomplete data received");
            return 0;
    }
}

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

if (args.Length > 2 && args[^2] == "--" && args.Contains("--flat-playlist") && args.Contains("-J")
    && args.Contains("--ignore-config") && !args.Contains("--no-simulate"))
{
    switch (args[^1])
    {
        case "https://www.youtube.com/@onlystreams/videos":
            Console.Error.WriteLine("ERROR: This channel does not have a videos tab");
            return 1;
        case "https://www.youtube.com/@onlystreams/shorts":
            Console.Error.WriteLine("ERROR: This channel does not have a shorts tab");
            return 1;
        case "https://www.youtube.com/@onlystreams/streams" when args.Contains("--playlist-items"):
            Console.WriteLine("""{"channel_id":"UC0000000000000000000002","channel":"Мир природы","entries":[]}""");
            return 0;
        case authorUrl + "/streams" when args.Contains("--simulate") && args.Contains("--abort-on-error"):
            Console.WriteLine("""
                {"_type":"playlist","channel_id":"UC0000000000000000000002",
                 "entries":[{"id":"Stream_0001","title":"Наблюдаем лунное затмение","live_status":"is_upcoming"},
                            {"id":"Stream_0002","title":"Птицы у лесного озера","live_status":"is_live"},
                            {"id":"Stream_0003","title":"По следам северного оленя","live_status":"was_live","duration":3800},
                            {"id":"Stream_0004","title":"Путешествие в Арктику","live_status":"was_live","duration":4920},
                            {"id":"Stream_0004","title":"Повтор","live_status":"was_live"}]}
                """);
            return 0;
        case "https://www.youtube.com/channel/UC0000000000000000000003/streams":
            Console.Error.WriteLine("ERROR: This channel does not have a streams tab " + args[^1]);
            return 1;
    }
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
            case "Stream_0001" or "Stream_0002" or "Stream_0003" or "Stream_0004"
                when args.Contains("--ignore-no-formats-error") && !args.Contains("--no-simulate"):
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id, title = "Природа Арктики", channel = "Мир природы", channel_id = "UC0000000000000000000002",
                    live_status = id[^1] switch { '1' => "is_upcoming", '2' => "is_live", '3' => "post_live", _ => "was_live" },
                    formats = id[^1] == '4' ? new[] { new { format_id = "18", ext = "mp4", vcodec = "avc1", acodec = "aac" } } : []
                }));
                return 0;
            case "FmtTest_001" when args.Contains("--no-check-formats") && !args.Contains("--no-simulate") && !args.Contains("-o"):
                Console.WriteLine("""
                    {"id":"FmtTest_001","title":"Тест форматов","channel":"Тест","formats":[
                      {"format_id":"22","ext":"mp4","width":1280,"height":720,"fps":30,"vcodec":"avc1","acodec":"mp4a","filesize_approx":33000000},
                      {"format_id":"18","ext":"mp4","width":640,"height":360,"fps":30,"vcodec":"avc1","acodec":"mp4a","filesize":20000000},
                      {"format_id":"137","ext":"mp4","height":1080,"fps":60,"vcodec":"avc1","acodec":"none"},
                      {"format_id":"140","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":128,"language":"ru"}]}
                    """);
                return 0;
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

    if (id == "Stream_0004" && args.Contains("--no-simulate") && args.Contains("--no-overwrites") &&
        args.Contains("--match-filters") && args[Array.IndexOf(args, "--match-filters") + 1] == "!is_live & live_status~=^(not_live|was_live)$")
    {
        var target = Path.GetFullPath(args[Array.IndexOf(args, "-P") + 1]);
        var checks = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "checks"));
        var relative = Path.GetRelativePath(checks, target).Split(Path.DirectorySeparatorChar);
        if (relative is not [var run, "streams-ui", "output", "Мир природы", "Эфиры"] ||
            !Guid.TryParseExact(run, "N", out _)) return 1;
        var file = Path.Combine(target, $"Тест [{id}].mp4");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write("test data"u8);
        Console.WriteLine("DL_FILE:" + JsonSerializer.Serialize(file));
        return 0;
    }

    if (id.StartsWith("Audio_") && args.Contains("--no-simulate") && args.Contains("--no-overwrites")
        && args.Contains("--no-post-overwrites") && !args.Contains("--remux-video") && args.Count(a => a == "-f") == 1)
    {
        if (id == "Audio_00002" && args.Contains("ba[ext=m4a]"))
        {
            Console.Error.WriteLine("ERROR: Requested format is not available");
            return 1;
        }
        if (id == "Audio_00003" && args.Contains("--extract-audio") && args.Contains("mp3"))
        {
            Console.Error.WriteLine("ERROR: Postprocessing: audio conversion failed " + args[^1]);
            return 1;
        }
        if (id is not ("Audio_00001" or "Audio_00004") || !args.Contains("ba[ext=m4a]") ||
            args.Contains("--extract-audio") || args.Count(a => a == "-P") != 2) return 1;
        var target = Path.GetFullPath(args[Array.IndexOf(args, "-P") + 1]);
        var checks = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "checks"));
        var relative = Path.GetRelativePath(checks, target).Split(Path.DirectorySeparatorChar);
        if (relative is not [var run, "audio-ui", "output", "Тест", "Без плейлиста"] ||
            !Guid.TryParseExact(run, "N", out _)) return 1;
        var file = Path.Combine(target, $"Лекция [{id}]." + (id == "Audio_00001" ? "m4a" : "mp4"));
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write("test data"u8);
        Console.WriteLine("DL_FILE:" + JsonSerializer.Serialize(file));
        return 0;
    }

    if (id == "FmtTest_001" && args.Contains("--no-simulate") && args.Count(a => a == "-f") == 1
        && !args.Contains("--remux-video") && args.Contains("--no-overwrites") && args.Contains("-P"))
    {
        var format = args[Array.IndexOf(args, "-f") + 1];
        if (format == "22")
        {
            Console.Error.WriteLine("ERROR: Requested format is not available");
            return 1;
        }
        if (format != "18") return 1;
        var target = Path.GetFullPath(args[Array.IndexOf(args, "-P") + 1]);
        var checks = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "checks"));
        var relative = Path.GetRelativePath(checks, target).Split(Path.DirectorySeparatorChar);
        if (relative is not [var run, "formats-ui", "output", "Тест", "Без плейлиста"] ||
            !Guid.TryParseExact(run, "N", out _)) return 1;
        var file = Path.Combine(target, "Fixture [FmtTest_001].mp4");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write("test data"u8);
        Console.WriteLine("DL_FILE:" + JsonSerializer.Serialize(file));
        return 0;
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
