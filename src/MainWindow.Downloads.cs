using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;

namespace YtDlpManager;

public sealed class DownloadLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type type, object parameter, CultureInfo culture) =>
        values[0] is string id && values[1] is Dictionary<string, DownloadJob> jobs && jobs.TryGetValue(id, out var job)
            ? job.Label : "";

    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    DownloadQueue? queue;
    readonly Dictionary<long, FileState> fileStates = [];
    Dictionary<string, DownloadJob> byVideo = [];
    List<DownloadJob> jobs = [];
    long? runningJob;
    int fileCheck;

    void StartDownloads()
    {
        try
        {
            if (engine != null)
            {
                queue = new DownloadQueue(store, Path.GetDirectoryName(settingsFile)!, engine.DownloadAsync) { Log = log };
                queue.Changed += SyncDownloads;
                queue.Faulted += error => NotifyDownloads(error, true);
                queue.Progress += value =>
                {
                    Transfers.Report(value);
                    MiniSpeed.Text = value.Message;
                    MiniProgress.IsIndeterminate = value.Percent == null;
                    MiniProgress.Value = value.Percent ?? 0;
                };
                queue.Start();
            }
            else SyncDownloads();
            _ = CheckFilesAsync();
        }
        catch (IOException ex)
        {
            log.Error(Area.Queue, ex);
            SyncDownloads();
            NotifyDownloads("Очередь недоступна. Проверьте, не открыто ли второе окно приложения.", true);
        }
        catch (Exception ex) { log.Error(Area.Queue, ex); NotifyDownloads(ex.Message, true); }
    }

    void NotifyDownloads(string message, bool error = false)
    {
        Transfers.Note.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        Transfers.Note.Text = message;
        if (operation == null) SetStatus(message, error);
    }

    void SyncDownloads()
    {
        if (closed) return;
        var previous = runningJob;
        runningJob = queue?.Current?.Id;
        var oldSaved = jobs.Count(j => j.State == DownloadState.Completed);
        jobs = store.Jobs();
        bool changed = oldSaved != jobs.Count(j => j.State == DownloadState.Completed);
        RenderDownloads();
        if (changed)
        {
            foreach (var id in previews.Where(pair => pair.Value.Files.Any(m => m.CanImport &&
                byVideo.GetValueOrDefault(m.VideoId!) is { State: DownloadState.Completed })).Select(p => p.Key).ToList())
                previews.Remove(id);
            RefreshTotals();
            if (!listingPlaylists && HideSaved.IsChecked == true) RenderCatalog(preserve: true);
        }
        if (previous != null && previous != runningJob && jobs.Find(j => j.Id == previous) is { } finished)
        {
            if (finished.CanOpen)
            {
                completedPath = finished.FilePath;
                NotifyDownloads("Сохранено — " + Path.GetFileName(completedPath));
                if (operation == null) ShowButton.Visibility = Visibility.Visible;
            }
            else if (finished.NetworkDue is { } due && finished.Active)
                NotifyDownloads($"{finished.Error} Повтор {finished.NetworkAttempts}/3 в {due.ToLocalTime():HH:mm}.", true);
            else if (finished.RetryAt != null && finished.Active)
                NotifyDownloads($"{finished.Error} Следующая проверка в {finished.RetryAt.Value.ToLocalTime():HH:mm}.", true);
            else if (finished.Error != null) NotifyDownloads("Ошибка загрузки. " + finished.Error, true);
            else if (finished.State == DownloadState.Cancelled) NotifyDownloads("Загрузка отменена.");
        }
    }

    void RenderDownloads()
    {
        bool paused = queue?.Paused == true;
        var rows = jobs.Select(j => fileStates.TryGetValue(j.Id, out var state)
            ? j with { Availability = state } : j).ToList();
        byVideo = rows.GroupBy(j => j.VideoId).ToDictionary(g => g.Key,
            g => g.FirstOrDefault(j => j.Active) ?? g.FirstOrDefault(j => j.State == DownloadState.Completed) ?? g.First());
        foreach (var dialog in OwnedWindows.OfType<SingleVideoWindow>())
        {
            var match = dialog.DisplayedJob is long id ? rows.Find(j => j.Id == id) : byVideo.GetValueOrDefault(dialog.VideoId);
            if (match != null && (dialog.DisplayedJob != null || match.Active || match.State == DownloadState.Completed))
                dialog.ShowJob(match);
        }
        Videos.Tag = byVideo;
        int count = rows.Count(j => j.Active);
        QueueCount.Text = (count > 0 ? $"   {count}" : "") + (paused ? "   Ⅱ" : "");
        MiniTransfer.Visibility = queue?.Current != null ? Visibility.Visible : Visibility.Collapsed;
        if (queue?.Current is { } current && !Equals(MiniTransfer.Tag, current.Id))
        {
            MiniTransfer.Tag = current.Id;
            MiniName.Text = current.Title;
            MiniSpeed.Text = "Подготовка…";
            MiniProgress.IsIndeterminate = true;
        }
        Transfers.Update(rows.Select(j => byVideo[j.VideoId].Id == j.Id ? j : j with { IsCurrentAttempt = false }).ToList(),
            paused, queue != null);
        UpdateDownloadAction();
    }

    async Task CheckFilesAsync()
    {
        int version = ++fileCheck;
        var saved = jobs.Where(j => j.FilePath != null).ToList();
        var results = await Task.Run(() => saved.ToDictionary(j => j.Id, j => DownloadPaths.Inspect(j.FilePath!)));
        if (version != fileCheck || closed) return;
        foreach (var item in results) fileStates[item.Key] = item.Value;
        RenderDownloads();
    }

    void UpdateDownloadAction()
    {
        var video = SelectedVideo;
        int count = Videos.SelectedItems.Count;
        var job = video == null || count != 1 ? null : byVideo.GetValueOrDefault(video.Id);
        bool existing = job is { Active: true } or { State: DownloadState.Completed };
        DownloadLabel.Text = job switch
        {
            { Active: true } => "К очереди",
            { CanOpen: true } => "Открыть файл",
            { State: DownloadState.Completed } => "В историю",
            _ when count > 1 => $"В очередь · {count}",
            _ => "Предпросмотр"
        };
        DownloadIcon.Text = existing ? "\uE8A7" : "\uE896";
        DownloadButton.IsEnabled = operation == null && filtering == null && !searchDelay.IsEnabled &&
            (existing || (queue != null && Videos.SelectedItems.Cast<Video>().Any(v => v.CanDownload)));
        Destination.Text = existing ? (job!.IsAudio != (ActiveProfile?.AudioFormat != null)
            ? DownloadJob.SharedId + "  " : "") + job.Location : video == null ? "" :
            $"→  {SelectedSource?.Name ?? (count > 1 ? "Канал автора" : video.Author ?? "Канал автора")}  /  {currentPlaylist?.Title ?? "Без плейлиста"}";
    }

    void Download_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (SelectedVideo == null || !DownloadButton.IsEnabled) return;
            if (Videos.SelectedItems.Count == 1 && byVideo.GetValueOrDefault(SelectedVideo.Id) is { } known)
            {
                if (known.Active) { ShowDownloads(false); return; }
                if (known.State == DownloadState.Completed)
                {
                    if (known.CanOpen) OpenSaved(known, false);
                    else ShowDownloads(true);
                    return;
                }
            }
            if (queue == null) return;
            if (Videos.SelectedItems.Count == 1)
            {
                PreviewSingle(new SingleVideo(SelectedVideo, SelectedSource, currentPlaylist), fromLink: false);
                return;
            }
            var chosen = Videos.SelectedItems.Cast<Video>().Select(v => v.Id).ToHashSet();
            var root = DownloadPaths.Root(Folder.Text);
            var profile = oneTimeProfile == null ? ActiveProfile : oneTimeProfile with { Name = "Разовые настройки" };
            if (profile != null) YtDlp.CheckTools(profile);
            var (added, skipped) = store.Enqueue(videos.Where(v => chosen.Contains(v.Id)), root, SelectedSource, currentPlaylist, profile);
            if (added > 0 && oneTimeProfile != null) LoadProfiles();
            Folder.Text = root;
            Save();
            SyncDownloads();
            NotifyDownloads($"Добавлено в очередь — {added}." + (skipped > 0 ? $" Пропущено — {skipped} (дубликаты или эфиры). " + DownloadJob.SharedId : "")
                + (queue.Paused ? " Очередь на паузе." : ""));
            queue.Wake();
        }
        catch (Exception ex) { NotifyDownloads(ex.Message, true); }
    }

    void Downloads_Click(object sender, RoutedEventArgs e)
    {
        if (Transfers.IsVisible) ShowLibrary();
        else ShowDownloads(!jobs.Any(j => j.Active) && jobs.Count > 0);
    }

    void Channels_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Transfers.IsVisible || Subscriptions.IsVisible) ShowLibrary();
    }

    void ShowLibrary()
    {
        Subscriptions.Visibility = Visibility.Collapsed;
        NewsButton.SetResourceReference(BackgroundProperty, showingNews ? "Soft" : "Sidebar");
        Transfers.Visibility = Visibility.Collapsed;
        LibraryPane.Visibility = LibraryFooter.Visibility = Visibility.Visible;
        DownloadsButton.SetResourceReference(BackgroundProperty, "Sidebar");
        AllVideosButton.SetResourceReference(BackgroundProperty, SelectedChannel == null && !ShowingDirect && !showingNews ? "Soft" : "Sidebar");
        DirectButton.SetResourceReference(BackgroundProperty, ShowingDirect ? "Soft" : "Sidebar");
    }

    void ShowDownloads(bool history, long? jobId = null)
    {
        Subscriptions.Visibility = Visibility.Collapsed;
        NewsButton.SetResourceReference(BackgroundProperty, "Sidebar");
        LibraryPane.Visibility = LibraryFooter.Visibility = Visibility.Collapsed;
        Transfers.Visibility = Visibility.Visible;
        DownloadsButton.SetResourceReference(BackgroundProperty, "Soft");
        DirectButton.SetResourceReference(BackgroundProperty, "Sidebar");
        AllVideosButton.SetResourceReference(BackgroundProperty, "Sidebar");
        Transfers.Select(history, jobId);
        NotifyDownloads(queue == null ? "Обработчик очереди недоступен."
            : queue.Paused ? "Очередь на паузе. Нажмите «Продолжить»."
            : jobs.Any(j => j.Active && j.Schedule != null) ? "Сначала идут ручные загрузки. Автоматические стартуют по местному времени при достаточном месте на диске."
            : "Задания выполняются по одному. Одинаковые ID пропускаются.",
            queue == null);
        _ = CheckFilesAsync();
    }

    void OpenSaved(DownloadJob job, bool reveal)
    {
        var path = job.FilePath!;
        var state = DownloadPaths.Inspect(path);
        if (state != FileState.Present)
        {
            fileStates[job.Id] = state;
            RenderDownloads();
            ShowDownloads(true);
            NotifyDownloads(state == FileState.Missing ? "Файл не найден. Укажите его расположение или скачайте заново."
                : "Диск недоступен. Подключите его и проверьте файлы.", true);
            return;
        }
        Open(SavedFileAction(job, reveal));
    }

    internal static ProcessStartInfo SavedFileAction(DownloadJob job, bool reveal)
    {
        var path = job.FilePath ?? throw new InvalidDataException("Путь к файлу не получен.");
        DownloadPaths.CheckMedia(path, job);
        return reveal ? new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            : new ProcessStartInfo(path) { UseShellExecute = true };
    }

    async void TransferAction(string action, DownloadJob? job)
    {
        try
        {
            switch (action)
            {
                case "back": ShowLibrary(); break;
                case "preview" when job != null:
                    var saved = store.Search(null, null, job.VideoId, 1, exactId: true).Rows.FirstOrDefault();
                    var video = new Video(job.VideoId, job.Title, job.Seconds ?? saved?.Seconds, job.Thumbnail ?? saved?.Thumbnail,
                        null, null, job.Author ?? saved?.Author) { Published = job.Published ?? saved?.Published };
                    new SingleVideoWindow(store, new SingleVideo(video), job.Root, job.Profile,
                        thumbnails, theme.Choice, job) { Owner = this }.ShowDialog();
                    break;
                case "pause" when queue != null:
                    queue.SetPaused(!queue.Paused);
                    NotifyDownloads(queue.Paused ? "Пауза. Текущее задание завершится, следующие будут ждать." : "Очередь возобновлена.");
                    break;
                case "cancel" when job != null && queue != null:
                    queue.Cancel(job);
                    NotifyDownloads("Задание отменено.");
                    break;
                case "stop" when queue?.Current != null:
                    queue.Cancel(queue.Current);
                    break;
                case "retry" or "replace" or "formats" when job != null && queue != null:
                    if (action == "replace" && MessageBox.Show(this,
                        $"Скачать «{job.Title}» заново? Убедитесь, что файл не был перемещён.",
                        "Файл отсутствует", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    DownloadProfile? selected = null;
                    if (action == "formats" && job.IsAudio)
                    {
                        if (!job.Retryable) return;
                        var item = new SingleVideo(new Video(job.VideoId, job.Title, job.Seconds, job.Thumbnail,
                            null, null, job.Author) { Published = job.Published });
                        var audioCard = new SingleVideoWindow(store, item, job.Root, job.Profile, thumbnails,
                            theme.Choice, retryAudio: job) { Owner = this };
                        if (audioCard.ShowDialog() != true) return;
                        selected = audioCard.ProfileForJob;
                    }
                    else if (action == "formats")
                    {
                        if (!job.Retryable || engine == null) return;
                        var formats = new FormatWindow(job.Title, job.Profile ?? DownloadProfile.Best, theme.Choice,
                            token => engine.ReadSingleAsync(job.VideoId, token), YtDlp.Locate("ffmpeg.exe") != null, retry: true)
                            { Owner = this };
                        if (formats.ShowDialog() != true) return;
                        selected = formats.Selection;
                    }
                    store.Retry(job, action == "replace", selected);
                    SyncDownloads();
                    Transfers.Select(false);
                    queue.Wake();
                    NotifyDownloads("Задание добавлено в очередь.");
                    break;
                case "check":
                    SyncDownloads();
                    await CheckFilesAsync();
                    NotifyDownloads("Наличие файлов проверено.");
                    break;
                case "open" or "show" when job != null:
                    OpenSaved(job, action == "show");
                    break;
                case "locate" when job != null:
                    var dialog = new OpenFileDialog { Title = "Укажите файл для «" + job.Title + "»",
                        Filter = job.AudioFormat is { } audio ? $"Аудио|*.{audio}"
                            : "Видео|*.mp4;*.webm;*.mkv;*.mov;*.avi;*.m4v;*.flv;*.3gp;*.ts;*.mpg;*.mpeg" };
                    if (dialog.ShowDialog(this) != true) return;
                    store.Relink(job, dialog.FileName);
                    fileCheck++;
                    fileStates.Remove(job.Id);
                    SyncDownloads();
                    NotifyDownloads("Путь к файлу обновлён.");
                    break;
                case "import":
                    ImportDownloads();
                    break;
                default: NotifyDownloads("Для этого действия требуется активный обработчик очереди.", true); break;
            }
        }
        catch (Exception ex) { NotifyDownloads(ex.Message, true); }
    }

    void ImportDownloads()
    {
        var picker = new OpenFolderDialog { Title = "Найти ролики с [ID] в имени файла" };
        if (Directory.Exists(Folder.Text)) picker.InitialDirectory = Folder.Text;
        if (picker.ShowDialog(this) != true) return;
        var dialog = new CollectionWindow(store, null, picker.FolderName, theme.Choice) { Owner = this };
        dialog.ShowDialog();
        if (closed || !dialog.Confirmed) return;
        Transfers.Select(true);
        AfterPreview(dialog);
    }
}
