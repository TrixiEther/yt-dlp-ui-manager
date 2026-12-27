using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace YtDlpManager;

// A selected day is the day the window opens, including for overnight windows.
internal sealed record AutoSchedule(TimeOnly? Start = null, TimeOnly? End = null, int Days = 127, int ReserveGiB = 5)
{
    public const long GiB = 1L << 30;
    public static readonly string[] DayNames = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];
    [JsonIgnore] public string Hours => Start == null ? "Весь день" : $"{Start:HH:mm}–{End:HH:mm}";
    [JsonIgnore] public string Summary => (Days == 127 ? "Ежедневно" :
        string.Join(", ", DayNames.Where((_, i) => (Days & (1 << i)) != 0))) + "  ·  " + Hours;

    public void Validate()
    {
        if (Days is < 1 or > 127) throw new ArgumentException("Выберите хотя бы один день недели.");
        if (Start.HasValue != End.HasValue || Start != null && Start == End)
            throw new ArgumentException("Укажите разное время начала и окончания.");
        if (ReserveGiB is < 1 or > 99999) throw new ArgumentException("Резерв на диске должен быть от 1 до 99 999 ГиБ.");
    }

    public bool Allows(DateTimeOffset local)
    {
        int day = ((int)local.DayOfWeek + 6) % 7;
        if (Start is { } start && End is { } end)
        {
            var time = TimeOnly.FromDateTime(local.DateTime);
            if (!time.IsBetween(start, end)) return false;
            if (end < start && time < end) day = (day + 6) % 7;
        }
        return (Days & (1 << day)) != 0;
    }

    public static TimeOnly ParseTime(string value) =>
        TimeOnly.TryParseExact(value.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time) ? time : throw new ArgumentException("Введите время в формате ЧЧ:ММ, например 23:30.");
}

internal sealed record DownloadRule(bool Enabled, string Root, AutoSchedule Schedule, string Include = "",
    string Exclude = "", int? MinMinutes = null, int? MaxMinutes = null, string? ProfileId = null)
{
    public void Validate()
    {
        Schedule.Validate();
        if (MinMinutes is <= 0 or > 99999 || MaxMinutes is <= 0 or > 99999 || MinMinutes > MaxMinutes)
            throw new ArgumentException("Проверьте границы длительности. Укажите целые минуты от 1 до 99 999.");
        if (Include.Trim().Length > 0 && !Terms(Include).Any())
            throw new ArgumentException("Введите слова для поиска или очистите поле.");
        DownloadPaths.Root(Root);
    }

    static string Normalize(string s) => s.Normalize(NormalizationForm.FormKC).ToUpperInvariant().Replace('Ё', 'Е');
    static string[] Terms(string s) => Normalize(s).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool Matches(Video video)
    {
        if (!video.CanDownload) return false;
        if (MinMinutes.HasValue || MaxMinutes.HasValue)
        {
            if (video.Seconds is not > 0 || video.Seconds < MinMinutes * 60L || video.Seconds > MaxMinutes * 60L)
                return false;
        }
        var title = Normalize(video.Title);
        var include = Terms(Include);
        return (include.Length == 0 || include.Any(term => title.Contains(term, StringComparison.Ordinal)))
            && !Terms(Exclude).Any(term => title.Contains(term, StringComparison.Ordinal));
    }
}
