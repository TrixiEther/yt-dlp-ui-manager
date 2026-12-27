using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class DownloadPanel : UserControl
{
    internal event Action<string, DownloadJob?>? Requested;
    internal Thumbnails? Images { get; set; }
    IReadOnlyList<DownloadJob> jobs = [];

    public DownloadPanel() => InitializeComponent();

    void Thumbnail_Loaded(object sender, RoutedEventArgs e) => Images?.Show((Image)sender);
    void Thumbnail_Changed(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { IsLoaded: true } image) Images?.Show(image);
    }

    internal void Update(IReadOnlyList<DownloadJob> items, bool paused, bool canManage)
    {
        jobs = items;
        int active = jobs.Count(j => j.Active);
        QueueTab.Content = $"Очередь  {active}";
        HistoryTab.Content = $"История  {jobs.Count - active}";
        Pause.Content = paused ? "Продолжить" : "Пауза";
        Pause.IsEnabled = canManage;
        Pause.ToolTip = paused ? "Возобновить очередь" : "Приостановить следующие задания. Текущая загрузка завершится.";
        var current = items.FirstOrDefault(j => j.State == DownloadState.Running);
        Now.Visibility = current == null ? Visibility.Collapsed : Visibility.Visible;
        if (current != null && !Equals(Now.Tag, current.Id))
        {
            Now.Tag = current.Id;
            NowTitle.Text = current.Title;
            Report(new Transfer("Подготовка загрузки…", null));
        }
        Render();
    }

    internal void Report(Transfer transfer)
    {
        Speed.Text = transfer.Message;
        Progress.IsIndeterminate = !transfer.Percent.HasValue;
        Progress.Value = transfer.Percent ?? 0;
    }

    internal void Select(bool history)
    {
        HistoryTab.IsChecked = history;
        QueueTab.IsChecked = !history;
        Render();
    }

    void Render()
    {
        bool history = HistoryTab.IsChecked == true;
        var rows = history ? jobs.Where(j => !j.Active).OrderByDescending(j => j.Ended).ThenByDescending(j => j.Id)
            : jobs.Where(j => j.Active).OrderByDescending(j => j.State == DownloadState.Running)
                .ThenBy(j => j.Schedule != null).ThenBy(j => j.Id);
        Rows.ItemsSource = rows.ToList();
        Empty.Visibility = Rows.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyIcon.Text = history ? "\uE81C" : "\uE896";
        EmptyTitle.Text = history ? "История пока пуста" : "Очередь пуста";
        EmptyHint.Text = history ? "Здесь появятся результаты загрузок. Ранее сохранённые видео можно найти по ID в имени файла."
            : "Выберите видео в каталоге. Чтобы добавить несколько сразу, используйте Ctrl или Shift.";
    }

    void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action } button)
            Requested?.Invoke(action, button.DataContext as DownloadJob);
    }

    void Switch_Click(object sender, RoutedEventArgs e) => Render();
}
