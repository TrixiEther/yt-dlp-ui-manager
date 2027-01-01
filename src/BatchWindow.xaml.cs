using Microsoft.Win32;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace YtDlpManager;

public partial class BatchWindow : Window
{
    readonly CatalogStore store;
    readonly YtDlp engine;
    List<BatchLine> lines = [];
    List<BatchRow>? rows;
    CancellationTokenSource? checking;
    bool saving;
    int revision;
    internal int Added { get; private set; }
    internal int Skipped { get; private set; }
    internal DownloadProfile SelectedProfile => (DownloadProfile)Profiles.SelectedItem;

    internal BatchWindow(CatalogStore store, YtDlp engine, string text, string root, DownloadProfile? selected, Appearance theme)
    {
        this.store = store;
        this.engine = engine;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        var profiles = store.Profiles(ProfileScope.Global);
        selected ??= profiles.Effective;
        if (!profiles.Items.Contains(selected)) profiles.Items.Insert(0, selected);
        Profiles.ItemsSource = profiles.Items;
        Profiles.SelectedItem = selected;
        Profiles.SelectionChanged += (_, _) => UpdateSummary();
        RootFolder.Text = root;
        RootFolder.TextChanged += (_, _) => UpdateSummary();
        Links.TextChanged += (_, _) => ParseInput();
        Links.Text = text;
        Loaded += (_, _) => Links.Focus();
        Closed += (_, _) => { revision++; checking?.Cancel(); };
        ShowInput();
    }

    void ShowInput()
    {
        rows = null;
        Warn("");
        Heading.Text = "Список ссылок";
        int errors = lines.Count(l => !l.Valid);
        Totals.Text = errors > 0 ? $"Ошибок — {errors}" : "";
        Hint.Text = "По одной ссылке в строке. Снимите отметки с ненужных строк. Проверка получает сведения без загрузки видео.";
        Settings.Visibility = Edit.Visibility = Visibility.Collapsed;
        Links.Visibility = Visibility.Visible;
        Entries.ItemsSource = lines;
        Action.Content = "Проверить";
        Summary.Text = $"Строк — {lines.Count}";
        Action.IsEnabled = lines.Any(l => l.Valid);
    }

    async void ParseInput()
    {
        int version = ++revision;
        Action.IsEnabled = false;
        Entries.ItemsSource = null;
        Warn("");
        Summary.Text = "Разбор ссылок…";
        await Task.Delay(150);
        if (version != revision) return;
        string text = Links.Text;
        var parsed = await Task.Run(() => BatchLine.Parse(text));
        if (version != revision) return;
        var previous = lines.Where(l => l.Valid).GroupBy(l => l.Link!)
            .ToDictionary(g => g.Key, g => new Queue<BatchLine>(g));
        foreach (var line in parsed)
            if (line.Link != null && previous.GetValueOrDefault(line.Link)?.TryDequeue(out var old) == true)
                (line.Selected, line.Choice) = (old.Selected, old.Choice);
        lines = parsed;
        ShowInput();
    }

    void Warn(string message)
    {
        Warning.Text = message;
        Warning.Visibility = message == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    void SetBusy(bool busy)
    {
        Action.IsEnabled = Links.IsEnabled = Entries.IsEnabled = Edit.IsEnabled = Settings.IsEnabled = !busy;
        Dismiss.IsEnabled = !saving;
        Dismiss.Content = checking == null ? "Закрыть" : "Остановить";
        Busy.IsIndeterminate = busy;
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) Warn("");
    }

    async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (saving || checking != null || !Action.IsEnabled) return;
        if (rows != null) { await ConfirmAsync(); return; }
        if (lines.FirstOrDefault(l => l.Selected && l.Mixed && l.Target == null) is { } mixed)
        {
            Entries.ScrollIntoView(mixed);
            Warn($"Строка {mixed.Number} содержит видео и плейлист. Выберите один вариант или снимите отметку.");
            return;
        }
        if (!lines.Any(l => l.Target != null)) { Warn("Отметьте хотя бы одну корректную ссылку."); return; }

        using var request = new CancellationTokenSource();
        checking = request;
        SetBusy(true);
        Dismiss.Focus();
        Summary.Text = "Проверка…";
        var progress = new Progress<int>(n =>
        {
            if (checking == request && !request.IsCancellationRequested) Summary.Text = $"Проверяем строку {n}…";
        });
        try
        {
            rows = await Task.Run(() => BatchLinks.CheckAsync(lines, engine, store, progress, request.Token));
        }
        catch (Exception ex)
        {
            Summary.Text = $"Строк — {lines.Count}";
            Warn(Failures.Describe(Failures.From(ex)));
        }
        finally
        {
            checking = null;
            SetBusy(false);
        }
        if (!IsVisible || rows == null) return;
        Entries.ItemsSource = rows;
        Links.Visibility = Visibility.Collapsed;
        Settings.Visibility = Edit.Visibility = Visibility.Visible;
        Heading.Text = request.IsCancellationRequested ? "Проверка остановлена" : "Выберите видео";
        Totals.Text = $"Ошибок — {rows.Count(r => r.Error)}   ·   Повторов — {rows.Count(r => r.State == BatchStatus.Duplicate)}";
        Hint.Text = "Отметьте нужные ролики вручную. Каналы и подписки не добавляются. " + DownloadJob.SharedId;
        Action.Content = "В очередь";
        UpdateSummary();
        Entries.Focus();
    }

    void UpdateSummary()
    {
        if (rows == null || saving) return;
        int count = rows.Count(r => r.Selected && r.Available);
        Summary.Text = $"Заданий — {count}";
        Action.IsEnabled = count > 0;
        try
        {
            DownloadPaths.Root(RootFolder.Text);
            YtDlp.CheckTools(SelectedProfile);
            Warn("");
        }
        catch (InvalidOperationException ex)
        {
            Warn(ex.Message);
            Action.IsEnabled = false;
        }
        catch (Exception)
        {
            Warn("Укажите полный путь к корневой папке.");
            Action.IsEnabled = false;
        }
    }

    async Task ConfirmAsync()
    {
        var items = rows!.Where(r => r.Selected && r.Available).Select(r => r.Item!).ToArray();
        if (items.Length == 0) return;
        var profile = SelectedProfile;
        var root = RootFolder.Text;
        saving = true;
        SetBusy(true);
        try
        {
            Added = await Task.Run(() => store.EnqueueBatch(items, root, profile));
            Skipped = items.Length - Added;
        }
        catch (Exception ex)
        {
            saving = false;
            SetBusy(false);
            Warn(ex is ArgumentException ? ex.Message : Failures.Describe(Failures.From(ex)));
            return;
        }
        saving = false;
        if (IsVisible) DialogResult = true;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Корневая папка для выбранных видео" };
        if (dialog.ShowDialog(this) == true) RootFolder.Text = dialog.FolderName;
    }

    void Select_Click(object sender, RoutedEventArgs e) => UpdateSummary();

    void Input_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { IsLoaded: true } && rows == null) Warn("");
    }

    void Group_Click(object sender, RoutedEventArgs e)
    {
        if (rows == null || sender is not Button { DataContext: BatchRow group } button) return;
        foreach (var row in rows.Where(r => r.Number == group.Number && r.Available))
            row.Selected = button.Tag != null;
        UpdateSummary();
    }

    void Edit_Click(object sender, RoutedEventArgs e)
    {
        ShowInput();
        Links.Focus();
    }

    void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (checking == null) Close();
        else
        {
            Summary.Text = "Останавливаем…";
            Dismiss.IsEnabled = false;
            checking.Cancel();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (saving) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true;
        if (e.Key == Key.Escape && !Profiles.IsDropDownOpen && e.OriginalSource is not ComboBox { IsDropDownOpen: true })
        {
            e.Handled = true;
            if (!saving && !e.IsRepeat) Dismiss_Click(this, e);
        }
        base.OnPreviewKeyDown(e);
    }

    void Entries_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.OriginalSource is not ListBoxItem item) return;
        e.Handled = true;
        if (item.Content is BatchRow { Available: true } row) row.Selected = !row.Selected;
        else if (item.Content is BatchLine { Valid: true } line)
        {
            line.Selected = !line.Selected;
            Warn("");
        }
        else return;
        UpdateSummary();
    }
}
