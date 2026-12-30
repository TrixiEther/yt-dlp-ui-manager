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
        Render((Rows.SelectedItem as DownloadJob)?.Id);
    }

    internal void Report(Transfer transfer)
    {
        Speed.Text = transfer.Message;
        Progress.IsIndeterminate = !transfer.Percent.HasValue;
        Progress.Value = transfer.Percent ?? 0;
    }

    internal void Select(bool history, long? jobId = null)
    {
        HistoryTab.IsChecked = history;
        QueueTab.IsChecked = !history;
        Render(jobId);
        if (Rows.SelectedItem is DownloadJob selected) Rows.ScrollIntoView(selected);
    }

    void Render(long? jobId = null)
    {
        bool history = HistoryTab.IsChecked == true;
        var rows = history ? jobs.Where(j => !j.Active).OrderByDescending(j => j.Ended).ThenByDescending(j => j.Id)
            : jobs.Where(j => j.Active).OrderByDescending(j => j.State == DownloadState.Running)
                .ThenBy(j => j.Schedule != null).ThenBy(j => j.Id);
        var visible = rows.ToList();
        Rows.ItemsSource = visible;
        if (jobId != null) Rows.SelectedItem = visible.Find(j => j.Id == jobId);
        Empty.Visibility = Rows.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyIcon.Text = history ? "\uE81C" : "\uE896";
        EmptyTitle.Text = history ? "История пока пуста" : "Очередь пуста";
        EmptyHint.Text = history ? "Здесь появятся результаты загрузок. Ранее сохранённые видео можно найти по ID в имени файла."
            : "Вставьте ссылку на видео в поле сверху или выберите ролики в каталоге.";
    }

    void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action } button)
            Requested?.Invoke(action, button.DataContext as DownloadJob);
    }

    void Switch_Click(object sender, RoutedEventArgs e) => Render();
}
