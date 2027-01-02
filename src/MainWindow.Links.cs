using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace YtDlpManager;

public partial class MainWindow
{
    YouTubeLink? inputLink;
    bool exactVideoSearch, readingVideo;

    void LinkInput_Changed(object sender, TextChangedEventArgs e)
    {
        inputLink = YouTube.ParseLink(ChannelInput.Text);
        bool channel = inputLink?.Kind == LinkKind.Channel;
        bool choice = inputLink?.Playlist != null;
        LinkChoices.Visibility = choice ? Visibility.Visible : Visibility.Collapsed;
        AddButton.Visibility = choice ? Visibility.Collapsed : Visibility.Visible;
        AddButton.IsEnabled = ChannelInput.IsEnabled && inputLink != null;
        (AddLabel.Text, AddSymbol.Text) = inputLink?.Kind switch
        {
            LinkKind.Channel => ("Добавить канал", "\uE710"),
            LinkKind.Playlist => ("Открыть плейлист", "\uE8FD"),
            null => ("Продолжить", "\uE72A"),
            _ => ("Открыть видео", "\uE768")
        };
        ScanOnAdd.Visibility = channel ? Visibility.Visible : Visibility.Collapsed;
        if (!channel) ScanOnAdd.IsChecked = false;

        string hint = inputLink switch
        {
            null when string.IsNullOrWhiteSpace(ChannelInput.Text) => "",
            null when ChannelInput.Text.Trim().Any(char.IsWhiteSpace) => "Введите одну ссылку или @имя без пробелов.",
            null => "Проверьте ссылку YouTube или введите @имя канала.",
            { Kind: LinkKind.Channel } => "",
            { Playlist: not null } => "В ссылке есть видео и плейлист. Что открыть?",
            { Kind: LinkKind.Playlist } => $"Плейлист  ·  {inputLink.Id}",
            { Kind: LinkKind.Shorts } => $"Shorts  ·  {inputLink.Id}",
            { Kind: LinkKind.Live } => $"Трансляция  ·  {inputLink.Id}",
            _ => $"Видео  ·  {inputLink.Id}"
        };
        if (inputLink is { Playlist: null, Kind: LinkKind.Video or LinkKind.Shorts or LinkKind.Live } link &&
            byVideo.TryGetValue(link.Id, out var job))
        {
            hint += $"  ·  {job.Label}" + (job.IsAudio ? "  ·  " + DownloadProfile.FormatLabel(job.AudioFormat!) : "");
            AddLabel.Text = job.Active ? "К очереди" : "В историю";
        }
        ShowLinkHint(hint, inputLink == null);
    }

    void ShowLinkHint(string text, bool error = false)
    {
        LinkHint.Text = text;
        LinkHint.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        LinkHint.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
    }

    void LinkInput_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        var trimmed = text.Trim();
        if (trimmed.ReplaceLineEndings("\n").Contains('\n'))
        {
            e.CancelCommand();
            if (ChannelInput.SelectionLength == ChannelInput.Text.Length) ChannelInput.Clear();
            // Finish the paste event before opening a modal window. Never submit the first line alone.
            Dispatcher.InvokeAsync(() => OpenBatch(text));
            return;
        }
        if (trimmed != text)
            e.DataObject = new DataObject(DataFormats.UnicodeText, trimmed);
    }

    void Batch_Click(object sender, RoutedEventArgs e) => OpenBatch(ChannelInput.Text);

    void OpenBatch(string text)
    {
        if (closed || operation != null || !storageReady) return;
        if (queue == null || engine == null)
        {
            ShowLinkHint("Очередь недоступна. Проверьте установку yt-dlp и перезапустите приложение.", true);
            return;
        }
        try
        {
            var once = oneTimeProfile is { } profile ? profile with { Name = "Разовые настройки" } : null;
            var dialog = new BatchWindow(store, engine, text, Folder.Text, once ?? ActiveProfile, theme.Choice) { Owner = this };
            if (dialog.ShowDialog() != true || closed) return;
            if (dialog.Added > 0 && dialog.SelectedProfile == once) LoadProfiles();
            ChannelInput.Clear();
            SyncDownloads();
            if (dialog.Added > 0) queue.Wake();
            ShowDownloads(false);
            NotifyDownloads($"Добавлено в очередь — {dialog.Added}." +
                (dialog.Skipped > 0 ? $" Уже в очереди или истории — {dialog.Skipped}." : "") +
                (queue.Paused ? " Очередь на паузе." : ""));
        }
        catch (Exception ex)
        {
            log.Error(Area.Queue, ex);
            ShowLinkHint("Проверьте очередь и повторите попытку.", true);
        }
    }

    async void LinkBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true;
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ChannelInput.Clear();
            ChannelInput.Focus();
        }
        else if (e.Key == Key.Enter && e.OriginalSource == ChannelInput)
        {
            e.Handled = true;
            if (inputLink?.Playlist != null) VideoOnly.Focus();
            else if (inputLink != null) await OpenLinkAsync(inputLink);
        }
    }

    async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (inputLink == null) return;
        if (inputLink.Playlist is { } playlist)
        {
            if (sender == WholePlaylist) await OpenLinkAsync(playlist);
            else if (sender == VideoOnly) await OpenLinkAsync(inputLink);
        }
        else if (sender == AddButton) await OpenLinkAsync(inputLink);
    }

    async Task OpenLinkAsync(YouTubeLink link)
    {
        if (operation != null || !storageReady) return;
        if (link.Kind == LinkKind.Channel)
        {
            await LoadChannelAsync(link.Url, true);
            return;
        }

        // Drop the alternate destination and tracking parameters before any lookup.
        ChannelInput.Text = link.Kind switch
        {
            LinkKind.Shorts => "https://www.youtube.com/shorts/" + link.Id,
            LinkKind.Live => "https://www.youtube.com/live/" + link.Id,
            _ => link.Url
        };
        ChannelInput.SelectAll();
        ChannelInput.Focus();
        try
        {
            if (link.Kind == LinkKind.Playlist)
            {
                if (store.FindPlaylist(link.Id) is not { } found)
                {
                    await FetchDirectAsync(link.Id, adding: true);
                    return;
                }
                HideSaved.IsChecked = false;
                if (found.Playlist.Source != null) OpenDirect(found.Playlist);
                else
                {
                    SelectChannel(channels.Single(c => c.Id == found.ChannelId), playlist: found.Playlist);
                    SetStatus(found.Playlist.Count == null
                        ? "Чтобы получить видео этого плейлиста, нажмите «Обновить»."
                        : "Плейлист открыт из локального каталога.");
                }
            }
            else
            {
                if (ShowLinkedJob(link.Id)) return;
                var shortsChannel = store.ShortsChannel(link.Id);
                bool shorts = link.Kind == LinkKind.Shorts || shortsChannel != null;
                var clip = store.Search(null, null, link.Id, 1, exactId: true).Rows.FirstOrDefault();
                if (clip == null || link.Kind == LinkKind.Live || !clip.CanDownload || clip.LiveStatus == "was_live")
                {
                    await OpenSingleVideoAsync(link.Id, shorts, link.Kind == LinkKind.Live || clip?.LiveStatus == "was_live");
                    return;
                }
                if (shorts && queue != null)
                {
                    ShowLibrary();
                    var owner = shortsChannel ?? clip.AuthorChannel;
                    PreviewSingle(new SingleVideo(clip, owner, owner == null ? null : Playlist.Shorts(owner.Id)), fromLink: true);
                    return;
                }
                HideSaved.IsChecked = false;
                SelectChannel(null, videoId: link.Id);
                SetStatus("Видео найдено в локальном каталоге.");
            }
            ChannelInput.Clear();
        }
        catch (Exception ex)
        {
            log.Error(Area.Catalog, ex);
            ShowLinkHint("Не удалось открыть ссылку. Повторите попытку.", true);
        }
    }

    bool ShowLinkedJob(string id, bool added = false)
    {
        if (!byVideo.TryGetValue(id, out var job)) return false;
        ChannelInput.Clear();
        ShowDownloads(!job.Active, job.Id);
        string message = added ? (job.IsAudio ? "Аудио добавлено в очередь." : "Видео добавлено в очередь.")
            : job.Active ? "Уже в очереди. " + DownloadJob.SharedId
            : job.Retryable ? "Предыдущая попытка не завершена. Для новой загрузки нажмите «Повторить»."
            : "Уже есть в истории. " + DownloadJob.SharedId;
        NotifyDownloads(message + (job.Active && queue?.Paused == true ? " Очередь на паузе." : ""));
        return true;
    }

    async Task OpenSingleVideoAsync(string id, bool shorts, bool expectStream)
    {
        if (engine == null || queue == null)
        {
            ShowLinkHint("Очередь недоступна. Проверьте установку yt-dlp и перезапустите приложение.", true);
            return;
        }

        ShowLibrary();
        SingleVideo? item = null;
        readingVideo = true;
        try
        {
            await RunAsync("Получаем сведения о видео…  Esc — отменить", async token =>
            {
                var result = await engine.ReadSingleAsync(id, token, includePending: true, expectStream: expectStream);
                token.ThrowIfCancellationRequested();
                if (!result.Video.CanDownload || result.Video.LiveStatus == "was_live")
                {
                    store.UpdateStreamStatus(result.Video);
                    RenderCatalog(preserve: true);
                }
                item = result;
            });
        }
        finally { readingVideo = false; }
        if (closed || closeAfterCancel) return;
        if (item == null)
        {
            AddLabel.Text = "Повторить";
            AddSymbol.Text = "\uE72C";
            ChannelInput.Focus();
            return;
        }
        if (ShowLinkedJob(id)) return;
        if (item.Video.UnavailableReason is { } reason)
        {
            ShowLinkHint($"{item.Video.Detail}  ·  {item.Video.Title}");
            SetStatus(reason);
            AddLabel.Text = "Обновить";
            AddSymbol.Text = "\uE72C";
            ChannelInput.Focus();
            return;
        }
        if (item.Video.LiveStatus == "was_live" && item.Author is { } owner)
            item = item with { Playlist = Playlist.Streams(owner.Id) };
        else if (shorts && item.Author is { } author) item = item with { Playlist = Playlist.Shorts(author.Id) };
        PreviewSingle(item, fromLink: true);
    }

    void PreviewSingle(SingleVideo item, bool fromLink)
    {
        if (queue == null) return;
        var once = oneTimeProfile is { } profile ? profile with { Name = "Разовые настройки" } : null;
        var dialog = new SingleVideoWindow(store, item, Folder.Text, once ?? ActiveProfile, thumbnails, theme.Choice, engine: engine)
            { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            if (dialog.DisplayedJob == null) SetStatus("Добавление видео отменено.");
            if (fromLink) ChannelInput.Focus();
            return;
        }
        if (dialog.Added && dialog.SelectedProfile == once) LoadProfiles();
        if (dialog.Result.AddedChannel is { } channel)
        {
            channels.Add(channel);
            SelectChannel(channel);
            RefreshTotals();
            if (indexer != null) _ = indexer.EnqueueAsync(channel);
        }
        if (dialog.Result.WatchId is { } watch)
        {
            RefreshTracking();
            ScheduleChecks(false, watch);
        }
        SyncDownloads();
        if (dialog.Added) queue.Wake();
        if (fromLink) ShowLinkedJob(item.Video.Id, dialog.Added);
        else SetStatus(dialog.Added ? "Задание добавлено в очередь." : "Уже в очереди или истории. " + DownloadJob.SharedId);
    }
}
