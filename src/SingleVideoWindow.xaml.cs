using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace YtDlpManager;

public partial class SingleVideoWindow : Window
{
    readonly CatalogStore store;
    readonly SingleVideo item;
    readonly YtDlp? engine;
    readonly Appearance appearance;
    IReadOnlyList<FormatTrack> formats;
    StreamChoice? streams;
    internal DownloadProfile ProfileForJob => SelectedProfile with { Streams = streams, AudioFormat = Audio.Format };
    readonly DownloadJob? retryAudio;
    readonly DispatcherTimer previewDelay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    readonly bool inCatalog;
    bool confirming;
    internal PreviewResult Result { get; private set; } = new(false);
    internal bool Added => Result.Added;
    internal DownloadProfile SelectedProfile => (DownloadProfile)Profiles.SelectedItem;
    internal long? DisplayedJob { get; private set; }
    internal string VideoId => item.Video.Id;

    internal SingleVideoWindow(CatalogStore store, SingleVideo item, string root, DownloadProfile? selected,
        Thumbnails images, Appearance theme, DownloadJob? existing = null, YtDlp? engine = null,
        DownloadJob? retryAudio = null)
    {
        this.store = store;
        this.item = item;
        formats = item.Formats;
        this.engine = engine;
        this.retryAudio = retryAudio;
        appearance = theme;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        var video = item.Video;
        DataContext = video;
        Author.Text = video.Author ?? "Автор не указан";
        Info.Text = string.Join("  ·  ", new[] { video.LiveStatus == "was_live" ? video.Detail : null, video.Duration, video.Published?.ToString("dd.MM.yyyy") }
            .Where(s => !string.IsNullOrEmpty(s)));
        Info.Visibility = Info.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Loaded += (_, _) =>
        {
            if (DisplayedJob != null) Dismiss.Focus();
            else if (retryAudio != null) Audio.Formats.Focus();
            else Profiles.Focus();
            images.Show(Cover);
        };
        Closed += (_, _) => previewDelay.Stop();
        if (existing != null)
        {
            ShowJob(existing);
            return;
        }

        var state = store.PreviewStateFor(item);
        if (state.Job is { Active: true } or { State: DownloadState.Completed })
        {
            ShowJob(state.Job);
            return;
        }
        StateLabel.Text = state.Job == null ? "Не скачано" : $"В истории · {state.Job.Label}";
        inCatalog = state.InCatalog;
        AddChannel.Visibility = !inCatalog && item.Author != null ? Visibility.Visible : Visibility.Collapsed;
        FollowChannel.Visibility = !state.Followed && item.Author != null ? Visibility.Visible : Visibility.Collapsed;
        FollowChannel.IsEnabled = inCatalog;
        bool shorts = item.Playlist is { IsShorts: true };
        bool broadcasts = item.Playlist is { IsStreams: true };
        if (shorts) FollowChannel.Content = "Отслеживать Shorts автора";
        if (broadcasts) FollowChannel.Content = "Отслеживать эфиры автора";
        ChannelHint.Text = item.Author == null ? "Канал автора не определён. Доступна разовая загрузка."
            : broadcasts && state.Followed ? "Эфиры этого канала уже отслеживаются."
            : broadcasts ? "Подписка на готовые записи действует отдельно. Первая проверка пройдёт без уведомлений и скачивания."
            : shorts && state.Followed ? "Shorts этого канала уже отслеживаются."
            : shorts ? "Подписка на Shorts действует отдельно. Первая проверка пройдёт без уведомлений и скачивания."
            : state.Followed ? "Канал автора уже отслеживается."
            : inCatalog ? "Канал автора уже есть в каталоге." : "Канал и подписка добавляются только по вашему выбору.";

        var profiles = store.Profiles(ProfileScope.Global);
        selected ??= profiles.Effective;
        if (!profiles.Items.Contains(selected)) profiles.Items.Insert(0, selected);
        Profiles.ItemsSource = profiles.Items;
        Formats.IsEnabled = engine != null;
        Profiles.SelectedItem = selected;
        Audio.Format = selected.AudioFormat;
        if (retryAudio != null)
        {
            Profiles.IsEnabled = RootFolder.IsEnabled = Browse.IsEnabled = Audio.OnlyAudio.IsEnabled = false;
            AuthorActions.Visibility = Visibility.Collapsed;
        }
        RootFolder.Text = root;
        Profiles.SelectionChanged += (_, _) =>
        {
            Audio.Format = SelectedProfile.AudioFormat;
            Preview();
        };
        Audio.Changed += () =>
        {
            if (Audio.Format != null) streams = null;
            Preview();
        };
        RootFolder.TextChanged += (_, _) =>
        {
            previewDelay.Stop();
            Confirm.IsEnabled = false;
            TargetLabel.Text = "Проверяем путь…";
            AutoHint.Visibility = Visibility.Collapsed;
            Target.Text = "";
            previewDelay.Start();
        };
        previewDelay.Tick += (_, _) => Preview();
        Preview();
    }

    internal void ShowJob(DownloadJob job)
    {
        if (job.VideoId != VideoId || confirming) return;
        previewDelay.Stop();
        DisplayedJob = job.Id;
        Options.Visibility = AuthorActions.Visibility = Confirm.Visibility = Visibility.Collapsed;
        Dismiss.Content = "Закрыть";
        StateLabel.Text = job.Label;
        JobProfile.Text = job.Imported && !job.IsAudio ? "Добавлено с диска" : job.ProfileLabel;
        if (job.Active || job.State == DownloadState.Completed)
            JobProfile.Text += "  " + DownloadJob.SharedId;
        JobProfile.Visibility = JobProfile.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPath(job);
    }

    void ChannelChoice_Changed(object sender, RoutedEventArgs e)
    {
        FollowChannel.IsEnabled = inCatalog || AddChannel.IsChecked == true;
        if (!FollowChannel.IsEnabled) FollowChannel.IsChecked = false;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Holding Enter in the link field must not also confirm the download.
        if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }

    void Preview()
    {
        previewDelay.Stop();
        if (DisplayedJob != null || Profiles.SelectedItem == null) return;
        try
        {
            ProfileInfo.Visibility = streams == null ? Visibility.Visible : Visibility.Collapsed;
            FormatInfo.Text = streams == null ? "Автоматически по профилю" : $"{streams.Summary}  ·  {streams.Size}";
            var profile = ProfileForJob;
            ProfileInfo.Text = profile.Description;
            VideoOptions.Visibility = profile.AudioFormat == null ? Visibility.Visible : Visibility.Collapsed;
            YtDlp.CheckTools(profile);
            if (retryAudio == null) ShowPath(store.PreviewVideo(item, RootFolder.Text, profile));
            else
            {
                profile.Arguments();
                ShowPath(retryAudio with { Profile = profile });
            }
            Confirm.IsEnabled = true;
        }
        catch (Exception ex) { Error(ex.Message); }
    }

    void ShowPath(DownloadJob job)
    {
        TargetLabel.Text = job.FilePath == null ? "Предполагаемый путь" : "Путь из истории";
        Target.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        Target.Text = DownloadPaths.PreviewPath(job);
        AutoHint.Visibility = job.FilePath == null && job.Profile?.OutputContainer is null or "auto"
            ? Visibility.Visible : Visibility.Collapsed;
    }

    void Error(string text)
    {
        Confirm.IsEnabled = false;
        TargetLabel.Text = "Проверьте параметры загрузки";
        AutoHint.Visibility = Visibility.Collapsed;
        Target.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        Target.Text = text;
    }

    void Formats_Click(object sender, RoutedEventArgs e)
    {
        if (engine == null || DisplayedJob != null || confirming || Audio.Format != null) return;
        var dialog = new FormatWindow(item.Video.Title, ProfileForJob, appearance,
            token => engine.ReadSingleAsync(VideoId, token), YtDlp.Locate("ffmpeg.exe") != null, formats)
            { Owner = this };
        var applied = dialog.ShowDialog() == true;
        formats = dialog.Tracks;
        if (!applied || DisplayedJob != null) return;
        streams = dialog.Selection.Streams;
        Preview();
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для загрузки" };
        if (Directory.Exists(RootFolder.Text)) dialog.InitialDirectory = RootFolder.Text;
        if (dialog.ShowDialog(this) == true) RootFolder.Text = dialog.FolderName;
    }

    void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (confirming || DisplayedJob != null || !Confirm.IsEnabled) return;
        confirming = true;
        try
        {
            if (retryAudio == null)
                Result = store.ConfirmVideo(item, RootFolder.Text, ProfileForJob,
                    AddChannel.IsChecked == true, FollowChannel.IsChecked == true);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            confirming = false;
            Error(ex.Message);
        }
    }
}
