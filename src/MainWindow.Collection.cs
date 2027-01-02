using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;

namespace YtDlpManager;

public sealed class ChannelSummaryConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type type, object parameter, CultureInfo culture) =>
        values[0] is string id && values[1] is Dictionary<string, string> labels ? labels.GetValueOrDefault(id, "") : "";

    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    Dictionary<string, ChannelStats> totals = [];
    Dictionary<string, ChannelFolder> folders = [];
    readonly Dictionary<string, CancellationTokenSource> runningScans = [];
    readonly Dictionary<string, FolderPreview> previews = [];
    readonly HashSet<string> unavailable = [];
    readonly SemaphoreSlim scanSlot = new(1);
    int totalsRequest;
    string? editingChannel;
    internal bool ScanningFolders => runningScans.Count != 0;

    async void RefreshTotals()
    {
        if (closed || !storageReady) return;
        int version = ++totalsRequest;
        try
        {
            var next = await Task.Run(store.CollectionStats);
            if (version != totalsRequest || closed) return;
            totals = next;
            DisplayCollections();
        }
        catch (Exception ex) { log.Error(Area.Storage, ex); }
    }

    void DisplayCollections()
    {
        var labels = new Dictionary<string, string>();
        foreach (var (id, stats) in totals)
        {
            string hint = runningScans.ContainsKey(id) ? " · поиск…"
                : unavailable.Contains(id) ? " · нет доступа"
                : previews.TryGetValue(id, out var seen) && seen.NewCount > 0 ? $" · +{seen.NewCount}" : "";
            labels[id] = $"{stats.Saved} / {stats.Total}  ·  {stats.Percent:0.#}%{hint}";
        }
        Channels.Tag = labels;
        UpdateCollectionBar();
    }

    void UpdateCollectionBar()
    {
        CollectionBar.Visibility = listingPlaylists ? Visibility.Collapsed : Visibility.Visible;
        var id = SelectedChannel?.Id;
        CollectionButton.Visibility = id == null ? Visibility.Collapsed : Visibility.Visible;
        ChannelProgress.Visibility = id == null || ShowingChannelTab ? Visibility.Collapsed : Visibility.Visible;
        TabHint.Visibility = ShowingChannelTab ? Visibility.Visible : Visibility.Collapsed;
        if (id == null) return;
        var value = totals.GetValueOrDefault(id);
        CollectionSummary.Text = value?.Summary ?? "Считаем видео…";
        SavedProgress.Value = value?.Percent ?? 0;
        var folder = folders.GetValueOrDefault(id);
        CollectionButtonLabel.Text = runningScans.ContainsKey(id) ? "Идёт поиск…"
            : unavailable.Contains(id) ? "Нет доступа"
            : previews.TryGetValue(id, out var preview) ? $"К импорту · {preview.NewCount}"
            : folder == null ? "Папка канала" : "Сканировать";
        CollectionButton.ToolTip = folder == null ? "Привязать папку и найти скачанные видео" :
            $"{folder.Directory}\nАвтопоиск {(folder.AutoScan ? "включён" : "выключен")} · Открыть предпросмотр";
    }

    void StartCollection()
    {
        try { folders = store.ChannelFolders(); }
        catch (Exception ex)
        {
            log.Error(Area.Storage, ex);
            SetStatus("Не удалось прочитать привязки папок.", true);
        }
        RefreshTotals();
        foreach (var id in folders.Keys) ScheduleFolderScan(id);
    }

    void CancelFolderScan(string id)
    {
        if (runningScans.Remove(id, out var cts)) cts.Cancel();
        unavailable.Remove(id);
    }

    // Only the UI can commit a preview. Background scans never change the queue or download history.
    async void ScheduleFolderScan(string id)
    {
        if (closed || editingChannel == id || folders.GetValueOrDefault(id) is not { AutoScan: true } link) return;
        CancelFolderScan(id);
        previews.Remove(id);
        using var cts = new CancellationTokenSource();
        runningScans.Add(id, cts);
        DisplayCollections();
        try
        {
            await scanSlot.WaitAsync(cts.Token);
            try
            {
                var preview = await Task.Run(() => store.PreviewFolder(link.Directory, id, cts.Token), cts.Token);
                if (!closed && !cts.IsCancellationRequested && preview.NewCount != 0) previews[id] = preview;
            }
            finally { scanSlot.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || closed) return;
            unavailable.Add(id);
            log.Error(Area.Storage, ex);
        }
        finally
        {
            if (!closed && runningScans.GetValueOrDefault(id) == cts)
            {
                runningScans.Remove(id);
                DisplayCollections();
            }
        }
    }

    string SuggestedFolder(Channel channel)
    {
        try
        {
            var root = DownloadPaths.Root(Folder.Text);
            var path = Path.Combine(root, DownloadPaths.Segment(channel.Name));
            return Directory.Exists(path) ? path : root;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return ""; }
    }

    void BindOnAdd(Channel channel)
    {
        var picker = new OpenFolderDialog
        {
            Title = "Папка для поиска видео · " + channel.Name,
            InitialDirectory = SuggestedFolder(channel)
        };
        if (picker.ShowDialog(this) != true) return;
        store.SetChannelFolder(channel.Id, new(picker.FolderName, true));
        folders = store.ChannelFolders();
        UpdateCollectionBar();
        SetStatus("Автопоиск включён. После индексации откройте результаты в «Папке канала».");
    }

    void Collection_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedChannel is not { } channel) return;
        try
        {
            editingChannel = channel.Id;
            CancelFolderScan(channel.Id);
            previews.Remove(channel.Id, out var preview);
            var dialog = new CollectionWindow(store, channel, SuggestedFolder(channel), theme.Choice, preview) { Owner = this };
            dialog.ShowDialog();
            if (closed) return;
            folders = store.ChannelFolders();
            AfterPreview(dialog);
        }
        catch (Exception ex) { log.Error(Area.Storage, ex); SetStatus(ex.Message, true); }
        finally
        {
            editingChannel = null;
            if (!closed) DisplayCollections();
        }
    }

    void AfterPreview(CollectionWindow dialog)
    {
        if (!dialog.Confirmed) return;
        SyncDownloads();
        _ = CheckFilesAsync();
        int skipped = dialog.RequestedCount - dialog.Imported;
        NotifyDownloads($"Добавлено в историю — {dialog.Imported}." +
            (skipped > 0 ? $" Пропущено — {skipped}. Файлы или каталог изменились." : " Файлы остались на месте."));
    }
}
