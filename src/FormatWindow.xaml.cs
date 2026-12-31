using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace YtDlpManager;

public partial class FormatWindow : Window
{
    readonly DownloadProfile profile;
    readonly Func<CancellationToken, Task<SingleVideo>> read;
    readonly bool ffmpeg;
    readonly CancellationTokenSource stop = new();
    IReadOnlyList<FormatTrack> tracks = [];
    string? failure;
    bool updating;

    internal DownloadProfile Selection { get; private set; }
    internal IReadOnlyList<FormatTrack> Tracks => tracks;

    internal FormatWindow(string title, DownloadProfile profile, Appearance theme,
        Func<CancellationToken, Task<SingleVideo>> read, bool ffmpeg,
        IReadOnlyList<FormatTrack>? initial = null, bool retry = false)
    {
        this.profile = Selection = profile;
        this.read = read;
        this.ffmpeg = ffmpeg;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        VideoTitle.Text = title;
        if (retry) Apply.Content = "В очередь";
        Ready.Checked += ModeChanged;
        Separate.Checked += ModeChanged;
        Automatic.Checked += ModeChanged;
        Pictures.SelectionChanged += (_, _) => { if (!updating) SelectSound(null); };
        Sounds.SelectionChanged += (_, _) => { if (!updating) Preview(); };
        Closed += (_, _) => { stop.Cancel(); stop.Dispose(); };
        Loaded += async (_, _) =>
        {
            if (initial is { Count: > 0 }) Populate(initial, profile.Streams);
            else await RefreshAsync(profile.Streams);
        };
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync(Selection.Streams);

    async Task RefreshAsync(StreamChoice? previous)
    {
        if (!Refresh.IsEnabled) return;
        Refresh.IsEnabled = Apply.IsEnabled = false;
        Ready.IsEnabled = Separate.IsEnabled = Automatic.IsEnabled = false;
        Pictures.IsEnabled = Sounds.IsEnabled = false;
        Hint.Text = "Получаем список потоков без скачивания видео…";
        Result.Text = "";
        failure = null;
        IReadOnlyList<FormatTrack> fresh = [];
        try { fresh = (await read(stop.Token)).Formats; }
        catch (Exception ex)
        {
            if (stop.IsCancellationRequested) return;
            failure = ex is EngineException ? ex.Message : "Не удалось получить форматы. Обновите список или выберите профиль.";
        }
        if (stop.IsCancellationRequested) return;
        Refresh.IsEnabled = Ready.IsEnabled = Separate.IsEnabled = Automatic.IsEnabled = true;
        Pictures.IsEnabled = Sounds.IsEnabled = true;
        Populate(fresh, previous);
    }

    void Populate(IReadOnlyList<FormatTrack> items, StreamChoice? previous)
    {
        tracks = items;
        updating = true;
        int ready = tracks.Count(t => t.Video && t.Audio);
        Ready.Content = $"Готовый файл · {ready}";
        Separate.Content = $"Видео + звук · {tracks.Count(t => t.Video && !t.Audio)}";
        if (previous?.Audio != null || previous == null && ready == 0 && tracks.Any(t => t.Video))
            Separate.IsChecked = true;
        else Ready.IsChecked = true;
        updating = false;
        bool lost = previous != null && !previous.Available(tracks);
        ListTracks(lost ? null : previous, lost);
        if (lost && failure == null)
            Message($"Потоки {previous!.Selector} изменились или недоступны. Выберите другой формат.", true);
        if (Pictures.SelectedItem != null) Pictures.Focus();
        else Ready.Focus();
    }

    void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!updating) ListTracks(null, false);
    }

    void ListTracks(StreamChoice? previous, bool lost)
    {
        bool auto = Automatic.IsChecked == true;
        bool pair = Separate.IsChecked == true;
        Hint.Text = auto ? "Качество и контейнер определит профиль. Разовый выбор потоков будет сброшен."
            : !pair ? "Видео и звук в одном файле. Выбор заменит качество и контейнер только для этого задания."
            : ffmpeg ? "FFmpeg объединит потоки. Сначала предложены дорожки для исходного контейнера."
            : "Для объединения нужен FFmpeg. Пока можно выбрать готовый файл.";
        var videos = tracks.Where(t => t.Video && t.Audio != pair).ToList();
        updating = true;
        Pictures.ItemsSource = videos;
        Pictures.SelectedItem = lost || auto ? null : videos.FirstOrDefault(t => t.Id == previous?.Video.Id) ?? videos.FirstOrDefault();
        Pictures.Visibility = auto ? Visibility.Collapsed : Visibility.Visible;
        SoundRow.Height = pair ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        SoundPanel.Visibility = pair ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = auto || videos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = auto ? profile.Name + "  ·  " + profile.Description
            : failure ?? (tracks.Count == 0 ? "Нет данных о потоках. Обновите список или выберите профиль."
            : pair ? "Нет отдельных видеопотоков." : "Нет готовых файлов. Попробуйте «Видео + звук».");
        if (Pictures.SelectedItem != null) Pictures.ScrollIntoView(Pictures.SelectedItem);
        SelectSound(previous?.Audio);
    }

    void SelectSound(FormatTrack? previous)
    {
        updating = true;
        var sounds = Pictures.SelectedItem is FormatTrack { Audio: false } video
            ? StreamChoice.Sounds(video, tracks).ToList()
            : Separate.IsChecked == true ? tracks.Where(t => !t.Video && t.Audio).ToList() : [];
        Sounds.ItemsSource = sounds;
        Sounds.SelectedItem = sounds.FirstOrDefault(t => t.Id == previous?.Id) ?? sounds.FirstOrDefault();
        if (Sounds.SelectedItem != null) Sounds.ScrollIntoView(Sounds.SelectedItem);
        updating = false;
        Preview();
    }

    void Message(string text, bool error = false)
    {
        Result.Text = text;
        Result.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Ink");
    }

    void Preview()
    {
        Apply.IsEnabled = false;
        StreamChoice? choice = null;
        if (Automatic.IsChecked != true)
        {
            if (Pictures.SelectedItem is not FormatTrack video) { Message("Выберите формат видео."); return; }
            if (!video.Audio && Sounds.SelectedItem == null) { Message("Нет доступной звуковой дорожки.", true); return; }
            choice = new(video, Sounds.SelectedItem as FormatTrack);
        }
        try
        {
            Selection = profile with { Streams = choice };
            Selection.Arguments();
            Selection.CheckTools(ffmpeg);
            Message(choice == null ? "Автоматически по профилю" : $"{choice.Summary}  ·  {choice.Size}");
            Apply.IsEnabled = true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { Message(ex.Message, true); }
    }

    void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (Apply.IsEnabled) DialogResult = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }
}
