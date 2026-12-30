using System.Windows;

namespace YtDlpManager;

public partial class MainWindow
{
    List<Playlist> directPlaylists = [];
    bool ShowingDirect => currentPlaylist?.Source != null || listingPlaylists && SelectedChannel == null;

    void ReloadDirectPlaylists()
    {
        directPlaylists = store.Playlists(null);
        DirectCount.Text = $"  {directPlaylists.Count}";
        DirectButton.Visibility = directPlaylists.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (currentPlaylist?.Source != null && directPlaylists.Find(p => p.Id == currentPlaylist.Id) is { } updated)
        {
            currentPlaylist = updated;
            ChannelTitle.Text = updated.Title;
            UpdateDirectDetails();
        }
    }

    void UpdateDirectDetails()
    {
        var source = currentPlaylist?.Source;
        RemoveDirect.Visibility = source == null ? Visibility.Collapsed : Visibility.Visible;
        DirectOwner.Text = source == null ? "" : source.Owner is { } owner ? $"Владелец · {owner}" : "Плейлист по ссылке";
    }

    void OpenDirect(Playlist playlist)
    {
        SelectChannel(null, playlist: playlist);
        SetStatus("Плейлист открыт из локального каталога.");
        Save();
    }

    async Task FetchDirectAsync(string id, bool adding)
    {
        if (engine == null)
        {
            ShowLinkHint("Для первого открытия плейлиста нужен yt-dlp. Проверьте установку утилиты.", true);
            return;
        }
        ShowLibrary();
        await RunAsync("Получаем видео плейлиста…", async token =>
        {
            var scan = await engine.ReadPlaylistAsync(id, token);
            await Task.Run(() => store.SaveDirectPlaylist(scan, token), token);
            ReloadDirectPlaylists();
            if (adding)
            {
                HideSaved.IsChecked = false;
                OpenDirect(directPlaylists.Single(p => p.Id == id));
                ChannelInput.Clear();
            }
            else RenderCatalog(preserve: true);
            SetStatus($"Плейлист сохранён. Доступно видео — {scan.Videos.Count}.");
        });
        if (adding && !closed && !closeAfterCancel && ChannelInput.Text.Length != 0) ChannelInput.Focus();
    }

    void RemoveDirect_Click(object sender, RoutedEventArgs e)
    {
        if (currentPlaylist is not { Source: { } source } playlist || MessageBox.Show(this,
            $"Убрать «{playlist.Title}» из каталога? Подписка и ожидающие автозагрузки отменятся. История и скачанные файлы сохранятся.",
            "Убрать плейлист", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            if (CurrentWatch is { } watch) monitor?.Cancel(watch.Id);
            store.Remove(source.Id);
            ReloadDirectPlaylists();
            SelectChannel(null, directList: directPlaylists.Count > 0);
            SyncDownloads();
            SetStatus("Плейлист убран из каталога.");
            Save();
        }
        catch (Exception ex) { log.Error(Area.Storage, ex); SetStatus("Не удалось убрать плейлист из каталога.", true); }
    }
}
