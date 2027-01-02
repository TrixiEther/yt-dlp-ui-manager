using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace YtDlpManager;

public partial class MainWindow : Window
{
    readonly ObservableCollection<Channel> channels = [];
    readonly ObservableCollection<Video> videos = [];
    readonly Thumbnails thumbnails;
    readonly ProxyStore proxies;
    readonly DiagnosticLog log;
    CancellationTokenSource? filtering;
    int catalogTotal;
    readonly CatalogStore store = null!;
    readonly System.Windows.Threading.DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    CatalogIndexer? indexer;
    Playlist? currentPlaylist;
    bool ShowingChannelTab => currentPlaylist is { IsChannelTab: true };
    bool ShowingStreams => currentPlaylist is { IsStreams: true };
    bool ShowingShorts => currentPlaylist is { IsShorts: true };
    bool listingPlaylists, rendering, storageReady, closed;
    YtDlp? engine;
    CancellationTokenSource? operation;
    bool updatingChannels, closeAfterCancel, stoppingQueue;
    readonly string settingsFile;
    readonly WindowTheme theme;
    readonly string? settingsWarning;
    int limit = YouTube.PageSize;
    string? completedPath;

    Channel? SelectedChannel => Channels.SelectedItem as Channel;
    CatalogSource? SelectedSource => (CatalogSource?)SelectedChannel ?? currentPlaylist?.Source;
    bool HasCatalog => channels.Count > 0 || directPlaylists.Count > 0;
    Video? SelectedVideo => Videos.SelectedItem as Video;

    public MainWindow() : this(Preferences.DefaultFile, enableTray: true) { }

    internal MainWindow(string settingsFile, Func<bool>? systemIsDark = null, bool enableTray = false, ScanSource? scanSource = null,
        bool startInTray = false, StartupShortcut? shortcut = null, bool checkReleases = false,
        bool? restartResult = null, ReleaseClient? releaseClient = null)
    {
        this.enableTray = enableTray;
        this.shortcut = shortcut ?? StartupShortcut.CurrentUser();
        this.scanSource = scanSource;
        this.settingsFile = settingsFile;
        var directory = Path.GetDirectoryName(settingsFile)!;
        log = new DiagnosticLog(Path.Combine(directory, "logs"));
        log.Write(Area.App, Activity.Open);
        proxies = new ProxyStore(directory);
        thumbnails = new Thumbnails(Path.Combine(directory, "images"), proxies);
        InitializeComponent();
        if (startInTray && enableTray)
        {
            pendingTrayStart = true;
            ShowInTaskbar = ShowActivated = false;
            Opacity = 0;
        }
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SizeChanged += (_, _) =>
        {
            bool compact = ActualHeight < 670;
            ThemeLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            Branding.Height = compact ? 48 : 84;
            Mascot.Width = Mascot.Height = compact ? 40 : 64;
            AllVideosButton.Height = DirectButton.Height = NewsButton.Height = DownloadsButton.Height = compact ? 30 : 40;
            ChannelsHeader.Margin = compact ? new(22, 7, 22, 5) : new(22, 16, 22, 12);
        };
        Channels.ItemsSource = channels;
        Videos.ItemsSource = videos;
        theme = new WindowTheme(this, systemIsDark);
        Preferences settings;
        try { settings = Preferences.Load(settingsFile); }
        catch (Exception ex)
        {
            log.Error(Area.Storage, ex);
            settingsWarning = ex.Message;
            // Don't replace an unreadable user configuration with empty settings.
            if (File.Exists(settingsFile))
            {
                try { File.Copy(settingsFile, settingsFile + ".invalid-" + DateTime.UtcNow.Ticks); }
                catch (Exception backupError)
                {
                    settingsWarning += Environment.NewLine + backupError.Message;
                    return;
                }
            }
            settings = Preferences.Empty();
        }
        updates = new AppUpdates(releaseClient ?? new ReleaseClient(() => proxies.Current.CreateClient(), Publisher.PublicKey),
            UpdateInstall.KindFor(Environment.ProcessPath!), settings.Updates ?? new(), Path.Combine(directory, "updates"));
        this.checkReleases = checkReleases;
        this.restartResult = restartResult;
        var choice = settings.Theme switch
        {
            Appearance.Light => LightChoice,
            Appearance.Dark => DarkChoice,
            Appearance.Original => OriginalChoice,
            _ => SystemChoice
        };
        theme.Apply((Appearance)choice.Tag);
        choice.IsChecked = true;
        Folder.Text = settings.Folder;
        KeepInTray.IsChecked = settings.CloseToTray;
        Transfers.Images = thumbnails;
        Transfers.Requested += TransferAction;
        searchDelay.Tick += (_, _) => { searchDelay.Stop(); RenderCatalog(); };
        try
        {
            store = new CatalogStore(directory);
            if (settings.Channels is { Count: > 0 } && !File.Exists(settingsFile + ".v02.bak"))
                File.Copy(settingsFile, settingsFile + ".v02.bak");
            store.Initialize(settings.Channels ?? []);
            log.Write(Area.Storage, Activity.Ready);
            foreach (var channel in store.Channels()) channels.Add(channel);
            ReloadDirectPlaylists();
            storageReady = true;
            var direct = directPlaylists.FirstOrDefault(p => p.Source!.Id == settings.SelectedId);
            var selected = settings.SelectedId == "*" || direct != null ? null :
                channels.FirstOrDefault(c => c.Id == settings.SelectedId) ?? channels.FirstOrDefault();
            SelectChannel(selected, playlist: direct);
            if (settings.Channels != null) Save();
        }
        catch (Exception ex)
        {
            log.Error(Area.Storage, ex);
            storageReady = false;
            settingsWarning = "Не удалось открыть локальный каталог. " + ex.Message;
        }
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: Appearance choice } || theme.Choice == choice) return;
        theme.Apply(choice);
        Save();
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (started) return;
        started = true;
        if (settingsWarning != null || !storageReady) RevealStartup();
        if (settingsWarning != null)
            MessageBox.Show(this, settingsWarning, "Локальные данные", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (!storageReady)
        {
            NewsButton.IsEnabled = ProfileBar.IsEnabled = DownloadsButton.IsEnabled = ChannelInput.IsEnabled = AddButton.IsEnabled = Channels.IsEnabled = AllVideosButton.IsEnabled = false;
            SetStatus(settingsWarning ?? "Каталог недоступен.", true);
            return;
        }

        await RunAsync("Проверка yt-dlp…", async token =>
        {
            var client = new YtDlp { Log = log, Proxies = proxies };
            var version = await client.VersionAsync(token);
            engine = client;
            log.Write(Area.Engine, Activity.Ready);
            EngineLabel.Text = "yt-dlp  " + version;
            EngineDot.SetResourceReference(Shape.FillProperty, "Ink");
            SetStatus("Вставьте ссылку на видео, плейлист или канал.");
        }, cancellable: false, area: Area.Engine);
        if (engine == null)
        {
            EngineDot.SetResourceReference(Shape.FillProperty, "Error");
            EngineLabel.Text = "yt-dlp недоступен";
        }
        else if (!closeAfterCancel)
        {
            indexer = new CatalogIndexer(store, engine) { Log = log };
            indexer.Progress += message =>
            {
                IndexPanel.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                IndexLabel.Text = message;
            };
            indexer.Changed += IndexChanged;
            indexer.Indexed += ScheduleFolderScan;
            indexer.Failed += message => { if (!closed && operation == null) SetStatus(message, true); };
            var incomplete = store.IncompleteChannels();
            foreach (var channel in channels.Where(c => incomplete.Contains(c.Id)).ToArray())
                _ = indexer.EnqueueAsync(channel);
            if (!HasCatalog) ChannelInput.Focus();
            else SetStatus("Локальный каталог открыт.");
        }
        if (!closeAfterCancel && !closed)
        {
            StartDownloads();
            StartCollection();
            StartTracking();
            if (proxies.Saved == null)
            {
                log.Write(Area.Engine, Activity.Fail, Problem.ProxySettings);
                SetStatus(Failures.Describe(Problem.ProxySettings), true);
                RevealStartup();
            }
            if (pendingTrayStart)
            {
                if (tray != null && engine != null) Hide();
                RevealStartup();
            }
            StartReleases();
        }
    }

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (stoppingQueue || preparingUpdate) { e.Cancel = true; return; }
        if (!exitRequested && tray != null && KeepInTray.IsChecked == true)
        {
            e.Cancel = true;
            HideInTray();
            return;
        }
        if (queue?.Current != null && !closeAfterCancel && MessageBox.Show(this,
                "Приостановить загрузку и закрыть приложение? Задания сохранятся в очереди.",
                "Загрузка не завершена", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            exitRequested = false;
            e.Cancel = true;
            return;
        }
        exitRequested = true;
        if (operation != null)
        {
            e.Cancel = true;
            closeAfterCancel = true;
            operation.Cancel();
            return;
        }
        updateTimer.Stop();
        StopReleases();
        var monitorStop = monitor?.StopAsync() ?? Task.CompletedTask;
        if (!monitorStop.IsCompleted || queue != null && !queue.Idle.IsCompleted)
        {
            e.Cancel = true;
            stoppingQueue = true;
            IsEnabled = false;
            try { await Task.WhenAll(monitorStop, queue?.StopAsync() ?? Task.CompletedTask); }
            finally
            {
                stoppingQueue = false;
                _ = Dispatcher.InvokeAsync(Close);
            }
            return;
        }
        foreach (var search in runningScans.Values.ToArray()) search.Cancel();
        tray?.Dispose();
        tray = null;
        queue?.Dispose();
        thumbnails.Dispose();
        closed = true;
        filtering?.Cancel();
        log.Write(Area.App, Activity.Close);
        searchDelay.Stop();
        indexer?.CancelAll();
        Save();
    }

    void Save() => SavePreferences();

    bool SavePreferences()
    {
        if (!storageReady) return false;
        try
        {
            new Preferences(null, SelectedSource?.Id ?? "*", Folder.Text.Trim(), theme.Choice,
                KeepInTray.IsChecked == true, updates.Options).Save(settingsFile);
            return true;
        }
        catch (Exception ex)
        {
            log.Error(Area.Storage, ex);
            SetStatus("Не удалось сохранить настройки. " + ex.Message, true);
            return false;
        }
    }

    void SelectChannel(Channel? channel, bool feed = false, string? videoId = null, Playlist? playlist = null,
        bool directList = false)
    {
        showingNews = feed;
        updatingChannels = true;
        Channels.SelectedItem = channel;
        if (channel != null) Channels.ScrollIntoView(channel);
        updatingChannels = false;
        ChannelCount.Text = channels.Count.ToString();
        NoChannels.Visibility = channels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool showCatalog = HasCatalog || feed;
        Welcome.Visibility = showCatalog ? Visibility.Collapsed : Visibility.Visible;
        Catalog.Visibility = showCatalog ? Visibility.Visible : Visibility.Collapsed;
        UnreadOnly.Visibility = ReadAll.Visibility = CheckFeed.Visibility = SubscriptionsButton.Visibility =
            feed ? Visibility.Visible : Visibility.Collapsed;
        ChannelTabs.Visibility = channel == null ? Visibility.Collapsed : Visibility.Visible;
        ShowSection(playlist != null || directList, playlist, videoId);
        ShowLibrary();
    }

    void ShowSection(bool playlists, Playlist? playlist = null, string? videoId = null)
    {
        listingPlaylists = playlists && playlist == null;
        currentPlaylist = playlist;
        LoadProfiles();
        VideosTab.IsChecked = !playlists;
        ShortsTab.IsChecked = ShowingShorts;
        StreamsTab.IsChecked = ShowingStreams;
        PlaylistsTab.IsChecked = playlists && !ShowingChannelTab;
        PlaylistBack.Visibility = playlist != null && !ShowingChannelTab ? Visibility.Visible : Visibility.Collapsed;
        ChannelTitle.Text = showingNews ? "Новые видео" : ShowingChannelTab ? SelectedChannel!.Name : playlist?.Title ?? SelectedChannel?.Name ??
            (listingPlaylists ? "Плейлисты" : "Все видео");
        UpdateDirectDetails();
        SearchBox.Tag = listingPlaylists ? (SelectedChannel == null ? "Поиск по названию или владельцу" : "Поиск плейлистов")
            : ShowingStreams ? "Поиск эфиров" : ShowingShorts ? "Поиск по Shorts" : "Поиск по названию или автору";
        SearchBox.Text = videoId ?? "";
        exactVideoSearch = videoId != null;
        searchDelay.Stop();
        limit = YouTube.PageSize;
        UpdateCollectionBar();
        RefreshTracking();
        RenderCatalog();
    }

    void IndexChanged(string id)
    {
        if (closed) return;
        var old = channels.FirstOrDefault(c => c.Id == id);
        if (old == null) return;
        RefreshTotals();
        var selected = SelectedChannel;
        var channel = store.Channels().Single(c => c.Id == id);
        if (channel != old)
        {
            updatingChannels = true;
            channels[channels.IndexOf(old)] = channel;
            if (selected == old) Channels.SelectedItem = channel;
            updatingChannels = false;
            if (selected == old && (currentPlaylist == null || ShowingChannelTab)) ChannelTitle.Text = channel.Name;
        }
        if (selected == null || (selected == old && currentPlaylist == null)) RenderCatalog(preserve: true);
    }

    async void RenderCatalog(bool preserve = false, bool more = false)
    {
        if (!storageReady || rendering) return;
        filtering?.Cancel();
        filtering = null;
        using var request = new CancellationTokenSource();
        try
        {
            var query = SearchBox.Text.Trim();
            var channel = SelectedSource;
            int total;
            PlaylistList.Visibility = listingPlaylists ? Visibility.Visible : Visibility.Collapsed;
            Videos.Visibility = listingPlaylists ? Visibility.Collapsed : Visibility.Visible;
            RefreshButton.Visibility = channel != null ? Visibility.Visible : Visibility.Collapsed;
            var previousIds = preserve ? Videos.SelectedItems.Cast<Video>().Select(v => v.Id).ToHashSet() : [];
            var oldCount = videos.Count;
            if (listingPlaylists)
            {
                rendering = true;
                videos.Clear();
                var lists = (channel == null ? directPlaylists : store.Playlists(channel.Id)).Where(p =>
                    p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Source?.Owner?.Contains(query, StringComparison.OrdinalIgnoreCase) == true).ToList();
                total = lists.Count;
                PlaylistList.ItemsSource = lists;
                if (lists.Count != 0 && !preserve) PlaylistList.ScrollIntoView(lists[0]);
                MoreButton.Visibility = Visibility.Collapsed;
                VideoCount.Text = total.ToString();
            }
            else
            {
                string? playlist = currentPlaylist?.Id;
                bool feed = showingNews, unread = UnreadOnly.IsChecked == true, hide = HideSaved.IsChecked == true;
                bool exactId = exactVideoSearch;
                int offset = more ? oldCount : 0, page = limit - offset;
                int? cached = more ? catalogTotal : null;
                VideoResults Read() => store.Search(channel?.Id, playlist, query, page, feed, unread, hide,
                    offset, cached, request.Token, exactId);
                VideoResults results;
                if (query.Length > 0 || hide)
                {
                    filtering = request;
                    DownloadButton.IsEnabled = MoreButton.IsEnabled = false;
                    results = await Task.Run(Read, request.Token);
                    if (request.IsCancellationRequested || closed) return;
                    filtering = null;
                }
                else results = Read();
                rendering = true;
                catalogTotal = results.Total;
                total = results.Total;
                // Avoid resetting the scroll position while the rest of the catalog is being indexed.
                if (more || !videos.SequenceEqual(results.Rows))
                {
                    if (!more) videos.Clear();
                    foreach (var video in results.Rows) videos.Add(video);
                }
                var first = more && oldCount < videos.Count ? videos[oldCount] : videos.FirstOrDefault(v => v.CanDownload);
                var keep = videos.Where(v => previousIds.Contains(v.Id)).ToList();
                Videos.SelectedItem = keep.FirstOrDefault() ?? first ?? videos.FirstOrDefault();
                foreach (var video in keep.Skip(1))
                    if (!Videos.SelectedItems.Contains(video)) Videos.SelectedItems.Add(video);
                if (SelectedVideo != null && !preserve) Videos.ScrollIntoView(SelectedVideo);
                MoreButton.Visibility = total > videos.Count ? Visibility.Visible : Visibility.Collapsed;
                MoreButton.Content = $"Показать ещё {Math.Min(YouTube.PageSize, total - videos.Count)}  ↓";
                VideoCount.Text = ShowingStreams ? $"Эфиры · {total}" : ShowingShorts ? $"{total} Shorts" : $"{total} видео";
            }
            EmptyPage.Text = total > 0 ? "" : query.Length > 0 ? "Ничего не найдено. Измените запрос."
                : showingNews ? FeedHint()
                : !listingPlaylists && HideSaved.IsChecked == true ? "Нет видео без отметки о скачивании. Снимите фильтр «Не скачано»."
                : listingPlaylists && channel == null ? "Добавьте плейлист по ссылке."
                : listingPlaylists ? store.State(channel!.Id).HasPlaylists ? "У канала нет публичных плейлистов." : "Список плейлистов ещё не загружен."
                : ShowingStreams ? store.TabLoaded(channel!.Id, Playlist.StreamsId) ? "У канала пока нет доступных эфиров." : "Нажмите «Обновить», чтобы загрузить список эфиров."
                : ShowingShorts ? store.TabLoaded(channel!.Id, Playlist.ShortsId) ? "У канала пока нет доступных Shorts." : "Нажмите «Обновить», чтобы загрузить Shorts."
                : currentPlaylist != null ? "В плейлисте нет доступных видео." : "В каталоге пока нет видео.";
            UpdateControls();
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            log.Error(Area.Catalog, ex);
            SetStatus("Не удалось прочитать каталог. " + ex.Message, true);
        }
        finally
        {
            if (filtering == request) filtering = null;
            rendering = false;
        }
    }

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        exactVideoSearch = false;
        if (!storageReady) return;
        filtering?.Cancel();
        limit = YouTube.PageSize;
        DownloadButton.IsEnabled = MoreButton.IsEnabled = false;
        searchDelay.Stop();
        searchDelay.Start();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (readingVideo && e.Key == Key.Escape && operation != null)
        {
            e.Handled = true;
            Cancel_Click(this, e);
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SearchBox.IsVisible && SearchBox.IsEnabled)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) SearchBox.Clear();
        if (e.Key is Key.Enter or Key.Escape)
        {
            searchDelay.Stop();
            RenderCatalog();
            e.Handled = true;
        }
    }

    void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    void UpdateControls()
    {
        bool ready = operation == null;
        ChannelInput.IsEnabled = LinkChoices.IsEnabled = Channels.IsEnabled = Videos.IsEnabled = ready;
        AddButton.IsEnabled = ready && inputLink != null;
        ProfileBar.IsEnabled = BrowseButton.IsEnabled = Folder.IsEnabled = ready;
        MoreButton.IsEnabled = ready && filtering == null && !searchDelay.IsEnabled;
        AllVideosButton.IsEnabled = ready && HasCatalog;
        DirectButton.IsEnabled = ready;
        ChannelTabs.IsEnabled = PlaylistList.IsEnabled = PlaylistBack.IsEnabled = SearchBox.IsEnabled = ready;
        RefreshButton.IsEnabled = ready && engine != null;
        CollectionBar.IsEnabled = ScanOnAdd.IsEnabled = ready;
        DownloadsButton.IsEnabled = ready && storageReady;
        NewsButton.IsEnabled = FollowButton.IsEnabled = ready && storageReady;
        UpdateDownloadAction();
        Bar.Visibility = CancelButton.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.IsEnabled = true;
    }

    void SetStatus(string text, bool error = false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        Status.Text = text;
        ShowButton.Visibility = Visibility.Collapsed;
    }

    async Task RunAsync(string initial, Func<CancellationToken, Task> work, bool cancellable = true, Area area = Area.Catalog)
    {
        if (operation != null) return;
        using var current = new CancellationTokenSource();
        operation = current;
        searchDelay.Stop();
        UpdateControls();
        if (!cancellable) CancelButton.Visibility = Visibility.Collapsed;
        SetStatus(initial);
        Bar.IsIndeterminate = true;
        try { await work(current.Token); if (area != Area.Engine) log.Write(area, Activity.Complete); }
        catch (OperationCanceledException) { log.Write(area, Activity.Cancel); SetStatus("Операция отменена."); }
        catch (Exception ex) { log.Error(area, ex); SetStatus(ex.Message, true); }
        finally
        {
            operation = null;
            UpdateControls();
            if (closeAfterCancel) _ = Dispatcher.InvokeAsync(Close);
        }
    }

    void Channels_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingChannels) return;
        if (SelectedChannel is not { } channel)
        {
            if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is Channel previous) SelectChannel(previous);
            return;
        }
        SelectChannel(channel);
        Save();
        SetStatus("Видео канала из локального каталога.");
    }

    void AllVideos_Click(object sender, RoutedEventArgs e)
    {
        SelectChannel(null);
        Save();
        SetStatus("Все видео из добавленных каналов и открытых плейлистов.");
        SearchBox.Focus();
    }

    void VideosTab_Click(object sender, RoutedEventArgs e)
    {
        ShowSection(false);
        SetStatus("Выберите ролик для скачивания.");
    }

    async void ChannelTab_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedChannel is not { } channel) return;
        var tab = sender == StreamsTab ? Playlist.Streams(channel.Id) : Playlist.Shorts(channel.Id);
        ShowSection(true, tab);
        if (store.TabLoaded(channel.Id, tab.Id)) SetStatus($"{tab.Title} открыты из локального каталога.");
        else if (engine == null) SetStatus("Для загрузки списка нужен yt-dlp.", true);
        else if (CurrentWatch is { } watch) CheckNow(watch.Id);
        else await RefreshTabAsync(channel, tab);
    }

    Task RefreshTabAsync(Channel channel, Playlist tab) => RunAsync($"Получаем список «{tab.Title}»…", async token =>
    {
        if (videos.Count == 0) EmptyPage.Text = $"Загружаем список «{tab.Title}»…";
        try
        {
            var items = await StreamRecordings.ReadTabAsync(store, engine!, channel, tab, token);
            await Task.Run(() => store.ReplaceVideos(channel, tab, items, token), token);
            ScheduleFolderScan(channel.Id);
            SetStatus(items.Count == 0 ? "Список пока пуст." : $"{tab.Title} сохранены в каталоге · {items.Count}");
        }
        finally { RenderCatalog(preserve: true); }
    });

    async void CheckStream_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Video video } || operation != null) return;
        if (engine == null) { SetStatus("Для проверки нужен yt-dlp.", true); return; }
        await RunAsync("Проверяем готовность записи…", async token =>
        {
            var result = await engine.ReadSingleAsync(video.Id, token, includePending: true, expectStream: ShowingStreams);
            token.ThrowIfCancellationRequested();
            store.UpdateStreamStatus(result.Video);
            RenderCatalog(preserve: true);
            SetStatus(result.Video.UnavailableReason ?? "Видео готово. Выберите его для скачивания.");
        });
    }

    async void PlaylistsTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender == DirectButton || currentPlaylist?.Source != null)
        {
            SelectChannel(null, directList: true);
            SetStatus("Плейлисты, добавленные по ссылке. Выберите плейлист, чтобы открыть его видео.");
            return;
        }
        if (SelectedChannel is not { } channel) return;
        ShowSection(true);
        SetStatus("Выберите плейлист, чтобы открыть его видео.");
        if (engine != null && !store.State(channel.Id).HasPlaylists && indexer?.Contains(channel.Id) != true)
            await RefreshPlaylistsAsync(channel);
    }

    async void OpenPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Playlist playlist }) return;
        if (playlist.Source != null)
        {
            OpenDirect(playlist);
            return;
        }
        if (SelectedChannel is not { } channel) return;
        ShowSection(true, playlist);
        if (playlist.Count == null && engine == null) SetStatus("Для первого открытия плейлиста нужен yt-dlp.", true);
        else if (playlist.Count == null) await RefreshPlaylistAsync(channel, playlist);
        else SetStatus("Плейлист открыт из локального каталога.");
    }

    async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (!listingPlaylists && CurrentWatch is { } watch && monitor != null)
        {
            CheckNow(watch.Id);
            if (currentPlaylist == null && SelectedChannel is { } owner && indexer?.Contains(owner.Id) != true)
                await RefreshPlaylistsAsync(owner);
            return;
        }
        if (currentPlaylist is { Source: not null } direct)
        {
            await FetchDirectAsync(direct.Id, adding: false);
            return;
        }
        if (SelectedChannel is not { } channel) return;
        if (currentPlaylist is { IsChannelTab: true } tab) await RefreshTabAsync(channel, tab);
        else if (currentPlaylist != null) await RefreshPlaylistAsync(channel, currentPlaylist);
        else if (listingPlaylists) await RefreshPlaylistsAsync(channel);
        else await LoadChannelAsync(channel.Url, false);
    }

    Task RefreshPlaylistsAsync(Channel channel) => RunAsync("Получаем плейлисты канала…", async token =>
    {
        var lists = await engine!.ReadPlaylistsAsync(channel, token);
        await Task.Run(() => store.SavePlaylists(channel.Id, lists, token), token);
        RenderCatalog();
        SetStatus("Список плейлистов сохранён.");
    });

    Task RefreshPlaylistAsync(Channel channel, Playlist playlist) => RunAsync("Получаем видео плейлиста…", async token =>
    {
        if (playlist.Count == null) EmptyPage.Text = "Загружаем список видео…";
        var progress = new Progress<int>(n =>
        {
            if (operation?.Token == token) SetStatus($"Получено видео — {n}");
        });
        try
        {
            var items = await engine!.ReadVideosAsync(channel, playlist, progress, token);
            await Task.Run(() => store.ReplaceVideos(channel, playlist, items, token), token);
        }
        finally { RenderCatalog(); }
        SetStatus("Плейлист сохранён в каталоге.");
    });

    void More_Click(object sender, RoutedEventArgs e)
    {
        limit += YouTube.PageSize;
        RenderCatalog(more: true);
    }

    void StopIndex_Click(object sender, RoutedEventArgs e)
    {
        indexer?.CancelAll();
        IndexPanel.Visibility = Visibility.Collapsed;
        if (operation == null) SetStatus("Индексация остановлена. Нажмите «Обновить», чтобы повторить.");
    }

    Task LoadChannelAsync(string url, bool add) => RunAsync("Получаем видео с YouTube…", async token =>
    {
        if (engine == null) throw new InvalidOperationException("Нет доступа к yt-dlp. Проверьте установку утилиты.");
        var page = add ? await engine.ReadInitialPageAsync(url, token) : await engine.ReadPageAsync(url, token);
        token.ThrowIfCancellationRequested();
        indexer?.Cancel(page.Channel.Id);
        await Task.Run(() => store.SavePage(page, token), token);
        var channel = store.Channels().Single(c => c.Id == page.Channel.Id);
        var old = channels.FirstOrDefault(c => c.Id == channel.Id);
        updatingChannels = true;
        if (old == null) channels.Add(channel);
        else channels[channels.IndexOf(old)] = channel;
        SelectChannel(channel);
        bool bind = add && ScanOnAdd.IsChecked == true;
        if (add)
        {
            ChannelInput.Clear();
            ScanOnAdd.IsChecked = false;
        }
        SetStatus(page.Videos.Count == 0 ? "Обычных видео пока нет. Откройте Shorts, эфиры или плейлисты канала."
            : "Выберите ролик или откройте Shorts, эфиры или плейлисты канала.");
        Save();
        RefreshTotals();
        try { if (bind) BindOnAdd(channel); }
        finally { if (indexer != null) _ = indexer.EnqueueAsync(channel, refreshPlaylists: true); }
    });

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedChannel is not { } channel || MessageBox.Show(this,
            $"Убрать «{channel.Name}» и его плейлисты из каталога? Ожидающие автозагрузки отменятся. Скачанные файлы останутся на диске.",
            "Убрать канал", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        indexer?.Cancel(channel.Id);
        foreach (var watch in watches.Where(w => w.Source.Id == channel.Id)) monitor?.Cancel(watch.Id);
        try { store.Remove(channel.Id); }
        catch (Exception ex) { SetStatus(ex.Message, true); return; }
        CancelFolderScan(channel.Id);
        previews.Remove(channel.Id);
        folders.Remove(channel.Id);
        RefreshTotals();
        updatingChannels = true;
        channels.Remove(channel);
        SelectChannel(channels.FirstOrDefault());
        SyncDownloads();
        SetStatus("Канал убран из списка.");
        Save();
    }

    void Videos_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || operation != null) return;
        UpdateControls();
        if (SelectedVideo != null) SetStatus(SelectedVideo.CanDownload
            ? "Чтобы выбрать несколько видео, удерживайте Ctrl или Shift." : SelectedVideo.UnavailableReason + " Нажмите «Обновить».");
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для скачанных видео" };
        if (Directory.Exists(Folder.Text)) dialog.InitialDirectory = Folder.Text;
        if (dialog.ShowDialog(this) != true) return;
        Folder.Text = dialog.FolderName;
        Save();
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        SetStatus("Отменяем операцию…");
        operation?.Cancel();
    }

    void Watch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Video video })
            Open(new ProcessStartInfo(video.Url) { UseShellExecute = true });
    }

    void Show_Click(object sender, RoutedEventArgs e)
    {
        if (completedPath == null || !File.Exists(completedPath)) { SetStatus("Файл не найден.", true); return; }
        Open(new ProcessStartInfo("explorer.exe", $"/select,\"{completedPath}\""));
    }

    void Open(ProcessStartInfo start)
    {
        try { Process.Start(start)?.Dispose(); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    void Thumbnail_Loaded(object sender, RoutedEventArgs e) => thumbnails.Show((Image)sender);
    void Thumbnail_Changed(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { IsLoaded: true } image) thumbnails.Show(image);
    }
}
