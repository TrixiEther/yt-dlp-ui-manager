using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class CollectionWindow : Window
{
    internal sealed class Row(MediaMatch match, string directory)
    {
        public MediaMatch Match => match;
        public bool Marked { get; set; } = match.CanImport;
        public string RelativePath => Path.GetRelativePath(directory, match.FilePath);
        public string Detail => !match.CanImport ? match.Reason :
            match.Bytes < 104858 ? "< 0,1 МБ" : $"{match.Bytes / 1048576d:0.#} МБ";
    }

    readonly CatalogStore store;
    readonly Channel? channel;
    readonly string initial;
    string? directory;
    List<Row> candidates = [];
    CancellationTokenSource? active;
    bool closeRequested;
    internal FolderPreview? Preview { get; private set; }
    internal int Imported { get; private set; }
    internal bool Confirmed { get; private set; }
    internal bool IsBusy => active != null;

    internal CollectionWindow(CatalogStore store, Channel? channel, string initial, Appearance theme,
        FolderPreview? preview = null)
    {
        this.store = store;
        this.channel = channel;
        this.initial = initial;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        ChannelName.Text = channel?.Name ?? "Все видео";
        if (channel != null)
        {
            var link = store.ChannelFolders().GetValueOrDefault(channel.Id);
            directory = link?.Directory;
            Automatic.IsChecked = link?.AutoScan == true;
            Hint.Text = "Поиск по ID среди видео канала, включая подпапки. Папка новых загрузок не изменится.";
        }
        else
        {
            directory = initial;
            Automatic.Visibility = Choose.Visibility = Visibility.Collapsed;
            Hint.Text = "Поиск по ID во всех подпапках. Включает ролики, которых ещё нет в каталоге.";
        }
        UpdateFolder();
        if (preview != null && directory == preview.Directory && preview.ChannelId == channel?.Id)
            ShowPreview(preview);
    }

    void UpdateFolder()
    {
        ScanButton.Content = "Сканировать";
        FolderName.Text = directory ?? "Папка не привязана";
        Choose.Content = directory == null ? "Привязать папку" : "Изменить";
        Unlink.Visibility = directory != null && channel != null ? Visibility.Visible : Visibility.Collapsed;
        Automatic.IsEnabled = ScanButton.IsEnabled = directory != null;
        Preview = null;
        Matches.ItemsSource = null;
        candidates.Clear();
        Filters.Visibility = Visibility.Collapsed;
        Empty.Text = directory == null ? "Привяжите папку с видео канала, чтобы найти файлы по YouTube ID." : "";
        Message("История изменится только после подтверждения. Файлы останутся на месте.");
        UpdateSelection();
    }

    void Message(string text, bool error = false)
    {
        Note.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        Note.Text = text;
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (directory != null && Preview == null) await ScanAsync();
    }

    async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Папка с видео канала", InitialDirectory = directory ?? initial };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            store.SetChannelFolder(channel!.Id, new(picker.FolderName, Automatic.IsChecked == true));
            directory = picker.FolderName;
            UpdateFolder();
            await ScanAsync();
        }
        catch (Exception ex) { Message(ex.Message, true); }
    }

    void Unlink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            store.SetChannelFolder(channel!.Id, null);
            directory = null;
            Automatic.IsChecked = false;
            UpdateFolder();
        }
        catch (Exception ex) { Message(ex.Message, true); }
    }

    void Automatic_Click(object sender, RoutedEventArgs e)
    {
        try { store.SetChannelFolder(channel!.Id, new(directory!, Automatic.IsChecked == true)); }
        catch (Exception ex) { Automatic.IsChecked = !Automatic.IsChecked; Message(ex.Message, true); }
    }

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (active != null) active.Cancel();
        else await ScanAsync();
    }

    async Task RunAsync(string message, Func<CancellationToken, Task> work)
    {
        if (active != null) return;
        using var cts = new CancellationTokenSource();
        active = cts;
        FolderPanel.IsEnabled = Filters.IsEnabled = Matches.IsEnabled = ApplyButton.IsEnabled = false;
        Busy.IsIndeterminate = true;
        Busy.Visibility = Visibility.Visible;
        ScanButton.Content = "Остановить";
        Message(message);
        try { await work(cts.Token); }
        catch (OperationCanceledException) { Message("Операция отменена."); }
        catch (Exception ex) { Message(ex.Message, true); }
        finally
        {
            active = null;
            Busy.IsIndeterminate = false;
            Busy.Visibility = Visibility.Hidden;
            ScanButton.Content = Preview == null ? "Сканировать" : "Повторить поиск";
            FolderPanel.IsEnabled = Filters.IsEnabled = Matches.IsEnabled = true;
            UpdateSelection();
            if (closeRequested) Close();
        }
    }

    Task ScanAsync() => RunAsync("Сканируем папку и подпапки…", async token =>
    {
        var result = await Task.Run(() => store.PreviewFolder(directory!, channel?.Id, token), token);
        token.ThrowIfCancellationRequested();
        ShowPreview(result);
    });

    void ShowPreview(FolderPreview result)
    {
        Preview = result;
        candidates = result.Files.Where(x => x.CanImport).Select(x => new Row(x, result.Directory)).ToList();
        Filters.Visibility = Visibility.Visible;
        FileCount.Text = $"Всего файлов · {result.Files.Count}";
        ScanButton.Content = "Повторить поиск";
        Category.ItemsSource = new[]
        {
            new { Kind = MatchKind.New, Label = $"К импорту · {result.NewCount}" },
            new { Kind = MatchKind.Protected, Label = $"В истории или очереди · {result.Files.Count(x => x.Kind == MatchKind.Protected)}" },
            new { Kind = MatchKind.Outside, Label = $"Вне канала · {result.Files.Count(x => x.Kind == MatchKind.Outside)}" },
            new { Kind = MatchKind.Skipped, Label = $"Пропущено · {result.Files.Count(x => x.Kind == MatchKind.Skipped)}" }
        }.Where(entry => entry.Kind != MatchKind.Outside || channel != null).ToList();
        Category.SelectedIndex = 0;
        ShowCategory();
        Message("Проверьте выбранные видео. Импорт добавит отметки в историю без перемещения файлов.");
    }

    void Category_Changed(object sender, SelectionChangedEventArgs e) => ShowCategory();

    void ShowCategory()
    {
        if (Preview == null || Category.SelectedValue is not MatchKind kind) return;
        Matches.ItemsSource = kind == MatchKind.New ? candidates :
            Preview.Files.Where(x => x.Kind == kind).Select(x => new Row(x, Preview.Directory)).ToList();
        Empty.Text = Matches.Items.Count > 0 ? "" : kind == MatchKind.New
            ? "Новых совпадений нет. Проверьте остальные категории и наличие [ID] перед расширением файла."
            : "В этой категории нет файлов.";
        UpdateSelection();
    }

    void Mark_Click(object sender, RoutedEventArgs e) => UpdateSelection();
    void ToggleAll_Click(object sender, RoutedEventArgs e)
    {
        bool mark = candidates.Any(row => !row.Marked);
        foreach (var row in candidates) row.Marked = mark;
        Matches.Items.Refresh();
        UpdateSelection();
    }

    void UpdateSelection()
    {
        int count = candidates.Count(x => x.Marked);
        bool show = Category.SelectedIndex == 0 && candidates.Count > 0;
        ToggleAll.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleAll.Content = count == candidates.Count ? "Снять выделение" : "Выбрать все";
        ApplyButton.IsEnabled = active == null && show && count > 0;
        ApplyButton.Content = count == 0 || !show ? "Добавить в историю" : $"Добавить в историю · {count}";
    }

    async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (Preview == null || !ApplyButton.IsEnabled) return;
        var result = Preview;
        var ids = candidates.Where(r => r.Marked).Select(r => r.Match.VideoId!).ToHashSet();
        await RunAsync("Проверяем файлы и обновляем историю…", async token =>
        {
            Imported = await Task.Run(() => store.Import(result, ids, token), token);
            Confirmed = true;
            Preview = null;
            closeRequested = true;
        });
    }

    internal int RequestedCount => candidates.Count(x => x.Marked);
    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (active == null) return;
        e.Cancel = closeRequested = true;
        active.Cancel();
    }
}
