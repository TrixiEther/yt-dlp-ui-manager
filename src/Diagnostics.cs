using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YtDlpManager;

internal enum Area { App, Catalog, Monitor, Queue, Engine, Startup, Storage, Automation }
internal enum Activity { Open, Ready, Start, Complete, Cancel, Retry, Fail, Close, Enabled, Disabled, Recover }
internal enum Problem { None, Dns, Timeout, Connection, RateLimit, Service, Access, Certificate, Format, Incomplete, Disk, Database, Missing, Other,
    ProxySettings, ProxyAuth, ProxyConnection, ProxyRequest, AudioMissing, AudioProcessing, NoShortsTab, NoVideosTab, NoStreamsTab }

// A closed set of fields keeps command lines, titles, user paths and raw errors out of the log and exports.
internal sealed record LogEntry(DateTimeOffset At, Area Area, Activity Action, Problem Issue, long? Number)
{
    [JsonIgnore] public bool Warning => Issue != Problem.None;
    [JsonIgnore] public string Time => At.ToLocalTime().ToString("dd.MM  HH:mm:ss");
    [JsonIgnore] public string Section => Area switch
    {
        Area.Catalog => "Каталог", Area.Monitor => "Подписки", Area.Queue => "Загрузки",
        Area.Engine => "yt-dlp", Area.Startup => "Автозапуск", Area.Storage => "Хранилище",
        Area.Automation => "Автозагрузка", _ => "Приложение"
    };
    [JsonIgnore] public string Description => (Action switch
    {
        Activity.Open => "Запуск", Activity.Close => "Выход", Activity.Ready => "Готово",
        Activity.Start => "Начато", Activity.Complete => "Завершено", Activity.Cancel => "Отменено",
        Activity.Retry => "Запланирован повтор", Activity.Enabled => "Включён", Activity.Disabled => "Выключен",
        Activity.Recover => "Восстановление очереди", _ => "Ошибка"
    }) + (Number is { } id ? $"  ·  № {id}" : "") + (Warning ? "  ·  " + Failures.Describe(Issue) : "");
    public string Line() => $"{At.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}  {Section}  {Description}";
}

internal sealed class DiagnosticLog(string directory, int maxBytes = 512 * 1024)
{
    readonly object gate = new();
    readonly string file = Path.Combine(directory, "events.jsonl");
    readonly JsonSerializerOptions options = new() { Converters = { new JsonStringEnumConverter() } };
    public bool Unavailable { get; private set; }

    public void Write(Area area, Activity action, Problem problem = Problem.None, long? number = null)
    {
        var entry = new LogEntry(DateTimeOffset.Now, area, action, problem, number);
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var line = JsonSerializer.Serialize(entry, options) + Environment.NewLine;
                if (File.Exists(file) && new FileInfo(file).Length + Encoding.UTF8.GetByteCount(line) > maxBytes)
                    File.Move(file, file + ".1", true);
                File.AppendAllText(file, line);
                Unavailable = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Unavailable = true; }
        }
    }

    public void Error(Area area, Exception ex, long? number = null) =>
        Write(area, Activity.Fail, Failures.From(ex), number);

    public List<LogEntry> Recent(int limit = 300)
    {
        lock (gate)
        {
            var entries = new List<LogEntry>();
            try
            {
                foreach (string path in new[] { file, file + ".1" })
                {
                    if (!File.Exists(path)) continue;
                    foreach (var line in File.ReadLines(path).Reverse())
                    {
                        try
                        {
                            if (JsonSerializer.Deserialize<LogEntry>(line, options) is { } entry) entries.Add(entry);
                            if (entries.Count >= limit) return entries;
                        }
                        catch (JsonException) { } // A power loss can truncate the last record.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Unavailable = true; }
            return entries;
        }
    }
}
