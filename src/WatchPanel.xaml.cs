using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class WatchPanel : UserControl
{
    internal event Action<string, Watch>? Requested;
    internal event Action<Watch, int, bool>? Changed;

    public WatchPanel() => InitializeComponent();

    internal void Update(List<Watch> items, long? checking)
    {
        Heading.Text = $"Подписки  ·  {items.Count}";
        Rows.ItemsSource = items.Select(w => w with { Checking = checking == w.Id }).ToList();
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Row_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action, DataContext: Watch watch }) Requested?.Invoke(action, watch);
    }

    void Interval_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { IsLoaded: true, DataContext: Watch watch, SelectedIndex: >= 0 } picker &&
            picker.SelectedIndex != watch.IntervalIndex && (picker.IsDropDownOpen || picker.IsKeyboardFocusWithin))
            Changed?.Invoke(watch, Watch.Intervals[picker.SelectedIndex], watch.Notify);
    }

    void Notify_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: Watch watch } toggle)
            Changed?.Invoke(watch, watch.Minutes, toggle.IsChecked == true);
    }
}
