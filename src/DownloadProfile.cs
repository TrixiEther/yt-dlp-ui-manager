using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Globalization;

namespace YtDlpManager;

internal sealed record DownloadProfile(string Id, string Name, int MaxHeight = 0, string Container = "auto",
    bool Metadata = false, string Subtitles = "off", string Languages = "ru,en", bool AutoSubs = false,
    string Rate = "", string Flags = "")
{
    // Explicit video tracks belong to the queue snapshot only.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StreamChoice? Streams { get; init; }

    // Missing in older profiles and jobs. Keep their video settings intact.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioFormat { get; init; }
    internal string OutputContainer => AudioFormat ?? Streams?.Container ?? Container;

    public static readonly DownloadProfile Best = new("best", "Лучшее доступное");
    public static readonly DownloadProfile[] Defaults =
    [
        Best, new("hd", "До 1080p", 1080, "mp4"), new("small", "Экономия места", 480, "mp4")
    ];
    public static readonly int[] Heights = [0, 4320, 2160, 1440, 1080, 720, 480, 360, 240, 144];
    public static readonly string[] Containers = ["auto", "mp4", "mkv", "webm"];
    public static readonly string[] AudioFormats = ["m4a", "mp3", "opus"];
    public static readonly string[] SubtitleModes = ["off", "files", "embed", "both"];

    public static string HeightLabel(int height) => height == 0 ? "Без ограничения" : $"До {height}p";
    public static string FormatLabel(string container) => container == "auto" ? "Авто" : container.ToUpperInvariant();
    [JsonIgnore] public string Description => AudioFormat != null ? $"Только аудио  ·  {FormatLabel(AudioFormat)}"
        : $"{HeightLabel(MaxHeight)}  ·  {FormatLabel(Container)}";
    [JsonIgnore] public string Caption => AudioFormat == null ? Name : $"{Name}  ·  {FormatLabel(AudioFormat)}";

    public string[] Arguments()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 60 || Name.Any(char.IsControl))
            throw new ArgumentException("Введите название профиля длиной до 60 символов.");
        if (!Heights.Contains(MaxHeight) || !Containers.Contains(Container) || !SubtitleModes.Contains(Subtitles))
            throw new ArgumentException("Проверьте качество, формат и режим субтитров.");

        List<string> args = [];
        if (AudioFormat != null)
        {
            if (!AudioFormats.Contains(AudioFormat) || Streams != null)
                throw new ArgumentException("Выберите формат аудио без видеопотока.");
            // Never fall back to a video or silently change the requested file type.
            args.AddRange(["-f", AudioFormat switch
            {
                "m4a" => "ba[ext=m4a]", "opus" => "ba[acodec=opus]/ba", _ => "ba"
            }, "--no-post-overwrites"]);
            if (AudioFormat != "m4a") args.AddRange(["--extract-audio", "--audio-format", AudioFormat]);
            if (AudioFormat == "mp3") args.AddRange(["--audio-quality", "192K"]);
        }
        else if (Streams is { } choice)
        {
            choice.Validate();
            args.AddRange(["-f", choice.Selector]);
            if (choice.Audio != null) args.AddRange(["--merge-output-format", choice.Container]);
        }
        else if (MaxHeight != 0 || Container != "auto")
        {
            // Apply the same strict cap to both separate streams and a combined fallback.
            string cap = MaxHeight == 0 ? "" : $"[height<={MaxHeight}]";
            string video = Container is "mp4" or "webm" ? $"[ext={Container}]" : "";
            string audio = Container switch { "mp4" => "[ext=m4a]", "webm" => "[ext=webm]", _ => "" };
            args.AddRange(["-f", $"bv*{cap}{video}+ba{audio}/b{cap}{video}"]);
        }
        if (AudioFormat == null && Streams == null && Container != "auto")
            args.AddRange(["--merge-output-format", Container, "--remux-video", Container]);
        if (Metadata) args.AddRange(["--embed-metadata", "--no-embed-info-json"]);
        if (AudioFormat == null && Subtitles != "off")
        {
            if (string.IsNullOrWhiteSpace(Languages) || Languages.Length > 100 ||
                !Regex.IsMatch(Languages, @"\A[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]+)*(?:,[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]+)*)*\z"))
                throw new ArgumentException("Укажите коды языков через запятую, например ru,en,en-US.");
            if (Subtitles is "files" or "both") args.Add("--write-subs");
            if (Subtitles is "embed" or "both") args.Add("--embed-subs");
            if (AutoSubs) args.Add("--write-auto-subs");
            args.AddRange(["--sub-langs", Languages]);
        }
        if (Rate.Length > 0)
        {
            if (!ExtraFlags.Size(Rate))
                throw new ArgumentException("Укажите положительный лимит скорости, например 512K или 2.5M.");
            args.AddRange(["--limit-rate", Rate]);
        }
        var extra = ExtraFlags.Parse(Flags);
        if (OutputContainer == "webm" && extra.Contains("--embed-thumbnail"))
            throw new ArgumentException("Для WebM используйте --write-thumbnail, чтобы сохранить обложку отдельно.");
        if (AudioFormat == "opus" && extra.Contains("--embed-thumbnail"))
            throw new ArgumentException("Для Opus используйте --write-thumbnail, чтобы сохранить обложку отдельно.");
        args.AddRange(extra);
        return args.ToArray();
    }

    internal void CheckTools(bool hasFFmpeg, bool hasFFprobe = false)
    {
        if (AudioFormat is "mp3" or "opus" && (!hasFFmpeg || !hasFFprobe))
            throw new InvalidOperationException("Для MP3 и Opus нужны FFmpeg и FFprobe в PATH. Можно выбрать исходную дорожку M4A.");
        if (hasFFmpeg || (Streams == null && AudioFormat == null)) return;
        if (Streams?.Audio != null)
            throw new InvalidOperationException("Для объединения нужен FFmpeg. Выберите готовый файл или установите FFmpeg.");
        if (Metadata || (AudioFormat == null && Subtitles is "embed" or "both") ||
            ExtraFlags.Parse(Flags).Any(f => f is "--embed-chapters" or "--embed-thumbnail"))
            throw new InvalidOperationException("Для встраивания данных нужен FFmpeg. Выберите профиль без встраивания.");
    }
}

internal static class ExtraFlags
{
    // Only known switches and typed values reach the process. Do not allow arbitrary yt-dlp aliases.
    static readonly HashSet<string> Switches =
    [
        "--write-thumbnail", "--embed-thumbnail", "--write-description", "--embed-chapters", "--no-embed-chapters",
        "--mtime", "--no-mtime", "--check-formats", "--prefer-free-formats",
        "--abort-on-unavailable-fragments", "--force-ipv4", "--force-ipv6"
    ];
    static readonly Dictionary<string, (int Min, int Max)> Numbers = new()
    {
        ["--concurrent-fragments"] = (1, 32), ["--retries"] = (0, 100),
        ["--fragment-retries"] = (0, 100), ["--extractor-retries"] = (0, 100),
        ["--file-access-retries"] = (0, 100), ["--socket-timeout"] = (1, 600),
        ["--sleep-interval"] = (0, 3600), ["--sleep-requests"] = (0, 600),
        ["--sleep-subtitles"] = (0, 600)
    };

    public static bool Size(string value, long maximum = 1024L * 1024 * 1024 * 1024)
    {
        var match = Regex.Match(value, @"\A([0-9]{1,10}(?:\.[0-9]{1,3})?)([KkMmGg]?)\z");
        if (!match.Success) return false;
        var factor = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "K" => 1024, "M" => 1024 * 1024, "G" => 1024 * 1024 * 1024, _ => 1
        };
        var bytes = decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * factor;
        return bytes >= 1 && bytes <= maximum;
    }

    public static IEnumerable<string> Help => Switches.Order()
        .Concat(Numbers.Select(pair => $"{pair.Key} {pair.Value.Min}…{pair.Value.Max}"))
        .Concat(["--http-chunk-size 10M", "--buffer-size 16K"]);

    public static List<string> Parse(string flags)
    {
        if (flags.Length > 2000) throw new ArgumentException("Сократите список флагов до 2000 символов.");
        var words = flags.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        HashSet<string> used = [];
        List<string> result = [];
        for (int i = 0; i < words.Length; i++)
        {
            var pair = words[i].Split('=', 2);
            string key = pair[0] switch
            {
                "-4" => "--force-ipv4", "-6" => "--force-ipv6", "-N" => "--concurrent-fragments",
                "-R" => "--retries", _ => pair[0]
            };
            bool toggle = Switches.Contains(key);
            bool number = Numbers.TryGetValue(key, out var range);
            if (!toggle && !number && key is not ("--http-chunk-size" or "--buffer-size"))
                throw new ArgumentException($"Параметр №{i + 1} не поддерживается. Проверьте перечень флагов.");
            string group = key switch
            {
                "--force-ipv6" => "--force-ipv4", "--no-mtime" => "--mtime",
                "--no-embed-chapters" => "--embed-chapters", _ => key
            };
            if (!used.Add(group)) throw new ArgumentException($"Флаг {key} повторяется или противоречит другому.");
            result.Add(key);
            if (toggle)
            {
                if (pair.Length > 1) throw new ArgumentException($"Флаг {key} не принимает значение.");
                continue;
            }
            string value = pair.Length > 1 ? pair[1] : ++i < words.Length ? words[i] : "";
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                value = value[1..^1];
            if (number)
            {
                if (!value.All(char.IsAsciiDigit) || !int.TryParse(value, out int n) || n < range.Min || n > range.Max)
                    throw new ArgumentException($"Для {key} нужно целое число от {range.Min} до {range.Max}.");
            }
            else if (!Size(value, 64 * 1024 * 1024))
                throw new ArgumentException($"Укажите размер до 64M для {key}, например 16K или 2M.");
            result.Add(value);
        }
        return result;
    }
}
