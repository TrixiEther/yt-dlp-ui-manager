using System.ComponentModel;

namespace YtDlpManager;

internal abstract class BatchEntry(int number, bool selected) : INotifyPropertyChanged
{
    public int Number => number;
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Selected
    {
        get;
        set
        {
            if (value == field) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    } = selected;
}

internal sealed class BatchLine(int number, YouTubeLink? link) : BatchEntry(number, link != null)
{
    public YouTubeLink? Link => link;
    public bool Valid => link != null;
    public bool Mixed => link?.Playlist != null;
    public int Choice { get; set; }
    public YouTubeLink? Target => !Selected ? null : !Mixed ? link : Choice switch
    {
        1 => link! with { Playlist = null },
        2 => link!.Playlist,
        _ => null
    };
    public string Caption => link == null ? "Проверьте ссылку YouTube" :
        Mixed ? $"{link.Id}  /  {link.Playlist!.Id}" : link.Id;
    public string Type => Kind(link?.Kind);

    public static string Kind(LinkKind? kind) => kind switch
    {
        LinkKind.Channel => "Канал",
        LinkKind.Playlist => "Плейлист",
        LinkKind.Shorts => "Shorts",
        LinkKind.Live => "Трансляция",
        null => "Ошибка",
        _ => "Видео"
    };

    public static List<BatchLine> Parse(string text)
    {
        var lines = new List<BatchLine>();
        int n = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            n++;
            if (!line.IsWhiteSpace()) lines.Add(new(n, YouTube.ParseLink(line.Trim().ToString())));
        }
        return lines;
    }
}

internal enum BatchStatus { Normal, Error, Duplicate, Group }

internal sealed class BatchRow(int number, string type, string title, string status, BatchStatus state = BatchStatus.Normal,
    SingleVideo? item = null, bool selected = false) : BatchEntry(number, selected)
{
    public string Type => type;
    public string Title => title;
    public string Status => status;
    public BatchStatus State => state;
    public SingleVideo? Item => item;
    public bool Available => item != null;
    public bool Group => state == BatchStatus.Group;
    public bool Error => state == BatchStatus.Error;
}

internal static class BatchLinks
{
    sealed record Source(string Title, List<SingleVideo> Items);

    static async Task<Source> ReadAsync(YtDlp engine, YouTubeLink link, CancellationToken token)
    {
        if (link.Kind == LinkKind.Playlist)
        {
            var scan = await engine.ReadPlaylistAsync(link.Id, token);
            var list = scan.DirectPlaylist!;
            return new(list.Title, scan.Videos.Select(v => new SingleVideo(v, list.Source, list)).ToList());
        }
        if (link.Kind == LinkKind.Channel)
        {
            var page = await engine.ReadPageAsync(link.Url, token);
            var videos = page.HasMore
                ? await engine.ReadVideosAsync(page.Channel, null, new Progress<int>(), token)
                : page.Videos;
            return new(page.Channel.Name, videos.Select(v => new SingleVideo(v, page.Channel)).ToList());
        }
        var item = await engine.ReadSingleAsync(link.Id, token, includePending: true, expectStream: link.Kind == LinkKind.Live);
        return new(item.Video.Title, [item]);
    }

    // No writes during the check. Keep completed sources when a later request fails or is stopped.
    public static async Task<List<BatchRow>> CheckAsync(IReadOnlyList<BatchLine> lines, YtDlp engine,
        CatalogStore store, IProgress<int> progress, CancellationToken token)
    {
        var known = store.BatchHistory();
        var requests = new Dictionary<string, int>();
        var results = new Dictionary<int, Source>();
        var notes = new Dictionary<int, BatchRow>();
        var first = new Dictionary<string, int>();
        foreach (var line in lines)
        {
            int n = line.Number;
            if (line.Target is not { } link)
            {
                notes[n] = line.Valid ? new(n, line.Type, line.Caption, "Исключено") :
                    new(n, line.Type, line.Caption, "Некорректная ссылка", BatchStatus.Error);
                continue;
            }
            string type = BatchLine.Kind(link.Kind);
            bool group = link.Kind is LinkKind.Channel or LinkKind.Playlist;
            if (!requests.TryAdd(link.Url, n))
                notes[n] = new(n, type, link.Id, $"Повтор строки {requests[link.Url]}", BatchStatus.Duplicate);
            else if (!group && known.TryGetValue(link.Id, out var status))
                notes[n] = new(n, type, link.Id, status, BatchStatus.Duplicate);
            else if (!token.IsCancellationRequested)
            {
                progress.Report(n);
                try
                {
                    var source = await ReadAsync(engine, link, token);
                    token.ThrowIfCancellationRequested();
                    results[n] = source;
                    // Prefer an explicit video link over its occurrence in a collection.
                    if (!group) first[link.Id] = n;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    // Channel errors in particular may carry raw stderr, URLs or local paths.
                    var problem = Failures.From(ex);
                    notes[n] = new(n, type, link.Id, problem == Problem.Other
                        ? "Не удалось получить данные. Проверьте доступность ссылки."
                        : Failures.Describe(problem), BatchStatus.Error);
                }
            }
            if (!results.ContainsKey(n) && !notes.ContainsKey(n))
                notes[n] = new(n, type, link.Id, "Проверка отменена");
        }

        known = store.BatchHistory();
        var pending = store.PendingStreams();
        foreach (var item in results.Values.SelectMany(source => source.Items))
            if (!item.Video.CanDownload) pending[item.Video.Id] = item.Video.LiveStatus!;
        var rows = new List<BatchRow>();
        foreach (var line in lines)
        {
            int n = line.Number;
            if (notes.TryGetValue(n, out var note)) { rows.Add(note); continue; }
            var source = results[n];
            var link = line.Target!;
            bool group = link.Kind is LinkKind.Channel or LinkKind.Playlist;
            string type = BatchLine.Kind(link.Kind);
            int header = rows.Count;
            string kind = link.Kind switch
            {
                LinkKind.Channel => "Из канала", LinkKind.Playlist => "Из списка", _ => type
            };
            int available = 0;
            foreach (var item in source.Items)
            {
                var video = item.Video;
                if (pending.TryGetValue(video.Id, out var state))
                {
                    var blocked = video with { LiveStatus = state };
                    rows.Add(new(n, kind, video.Title, $"{video.Id}  ·  {blocked.Detail}"));
                }
                else if (known.TryGetValue(video.Id, out var status))
                    rows.Add(new(n, kind, video.Title, $"{video.Id}  ·  {status}", BatchStatus.Duplicate));
                else if (group && !first.TryAdd(video.Id, n))
                    rows.Add(new(n, kind, video.Title, $"{video.Id}  ·  Повтор строки {first[video.Id]}", BatchStatus.Duplicate));
                else
                {
                    available++;
                    rows.Add(new(n, kind, video.Title, $"{video.Id}  ·  Доступно", item: item, selected: !group));
                }
            }
            if (group)
                rows.Insert(header, new(n, type, source.Title, $"Доступно {available} из {source.Items.Count}",
                    available > 0 ? BatchStatus.Group : BatchStatus.Normal));
        }
        return rows;
    }
}
