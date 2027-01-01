using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class RuleWindow : Window
{
    readonly CatalogStore store;
    readonly Watch watch;
    readonly List<DownloadProfile> profiles;
    readonly List<Video> sample;
    readonly List<CheckBox> days = [];
    bool ready;
    internal bool SavedEnabled { get; private set; }

    internal RuleWindow(CatalogStore store, Watch watch, string root, Appearance theme)
    {
        this.store = store;
        this.watch = watch;
        var list = store.Profiles(new(watch.Source.Id, watch.Playlist?.Id ?? ""));
        profiles = list.Items;
        sample = store.Search(watch.Source.Id, watch.Playlist?.Id, "", 30).Rows;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        SourceName.Text = watch.Kind + "  /  " + watch.Name;
        var rule = watch.Rule ?? new DownloadRule(false, root, new AutoSchedule(new(23, 0), new(7, 0)));
        EnableRule.IsChecked = rule.Enabled;
        Mode.ItemsSource = new[] { "Весь день", "Ночью  ·  23:00–07:00", "Своё время" };
        var s = rule.Schedule;
        Mode.SelectedIndex = s.Start == null ? 0 : s.Start == new TimeOnly(23, 0) && s.End == new TimeOnly(7, 0) ? 1 : 2;
        if (Mode.SelectedIndex == 2)
        {
            StartTime.Text = s.Start!.Value.ToString("HH':'mm");
            EndTime.Text = s.End!.Value.ToString("HH':'mm");
        }
        foreach (string day in AutoSchedule.DayNames)
        {
            var box = new CheckBox { Content = day, IsChecked = (s.Days & (1 << days.Count)) != 0 };
            box.Click += Fields_Changed;
            Week.Children.Add(box);
            days.Add(box);
        }
        Include.Text = rule.Include;
        Exclude.Text = rule.Exclude;
        Minimum.Text = rule.MinMinutes?.ToString() ?? "";
        Maximum.Text = rule.MaxMinutes?.ToString() ?? "";
        Reserve.Text = s.ReserveGiB.ToString();
        Destination.Text = rule.Root;
        Profile.ItemsSource = profiles.Select(p => p.Caption).Prepend("Как у источника  ·  " + list.Effective.Caption).ToList();
        Profile.SelectedIndex = 1 + profiles.FindIndex(p => p.Id == rule.ProfileId);
        ready = true;
        Describe();
        Loaded += (_, _) => ProbeSpace();
    }

    void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        Times.Visibility = Mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        StartTime.IsEnabled = EndTime.IsEnabled = Mode.SelectedIndex == 2;
        if (Mode.SelectedIndex != 2 || StartTime.Text == "")
        {
            StartTime.Text = Mode.SelectedIndex == 0 ? "" : "23:00";
            EndTime.Text = Mode.SelectedIndex == 0 ? "" : "07:00";
        }
        ScheduleHint.Text = Mode.SelectedIndex == 0
            ? "Местное время. Начатые загрузки продолжатся после полуночи."
            : "Местное время. Отметьте дни начала загрузок. Начатый ролик скачается до конца.";
        Describe();
    }

    void EveryDay_Click(object sender, RoutedEventArgs e)
    {
        foreach (var box in days) box.IsChecked = true;
        Describe();
    }

    void Fields_Changed(object sender, RoutedEventArgs e)
    {
        if (sender == Destination && ready) Space.Text = "Место проверяется на диске назначения.";
        Describe();
    }

    static int? Minutes(string value) => string.IsNullOrWhiteSpace(value) ? null :
        int.TryParse(value, out int n) ? n : throw new ArgumentException("Введите длительность в целых минутах.");

    DownloadRule Draft()
    {
        int mask = 0;
        for (int i = 0; i < days.Count; i++)
            if (days[i].IsChecked == true) mask |= 1 << i;
        var schedule = new AutoSchedule(Mode.SelectedIndex == 0 ? null : AutoSchedule.ParseTime(StartTime.Text),
            Mode.SelectedIndex == 0 ? null : AutoSchedule.ParseTime(EndTime.Text), mask,
            int.TryParse(Reserve.Text, out int reserve) ? reserve : 0);
        var rule = new DownloadRule(EnableRule.IsChecked == true, DownloadPaths.Root(Destination.Text), schedule,
            Include.Text.Trim(), Exclude.Text.Trim(), Minutes(Minimum.Text), Minutes(Maximum.Text),
            Profile.SelectedIndex > 0 ? profiles[Profile.SelectedIndex - 1].Id : null);
        rule.Validate();
        return rule;
    }

    void Status(string text, bool error = false)
    {
        Message.Text = text;
        Message.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
    }

    void Describe()
    {
        if (!ready) return;
        try
        {
            var rule = Draft();
            Preview.Text = sample.Count == 0 ? "В списке пока нет видео" : $"В первых {sample.Count} видео совпадений — {sample.Count(rule.Matches)}";
            Status(rule.Enabled ? "В очередь попадут только новые поступления после первой проверки."
                : watch.Automatic ? "Ожидающие автозагрузки отменятся. Текущая завершится."
                : "Чтобы запустить автозагрузку, отметьте «Включить».");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            Preview.Text = "";
            Status(ex.Message, true);
        }
    }

    void Destination_Blur(object sender, RoutedEventArgs e) => ProbeSpace();

    async void ProbeSpace()
    {
        string path = Destination.Text;
        if (!Path.IsPathFullyQualified(path)) return;
        var bytes = await Task.Run(() => DiskSpace.Available(path));
        if (Destination.Text != path) return;
        Space.Text = bytes.HasValue
            ? $"Свободно {bytes.Value / (double)AutoSchedule.GiB:0.##} ГиБ. Для старта нужен резерв и ещё 256 МиБ."
            : "Диск недоступен. Задания будут ждать подключения.";
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка автозагрузки" };
        if (Directory.Exists(Destination.Text)) dialog.InitialDirectory = Destination.Text;
        if (dialog.ShowDialog(this) != true) return;
        Destination.Text = dialog.FolderName;
        ProbeSpace();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DownloadRule rule;
            try { rule = Draft(); }
            catch (Exception ex) when ((ex is ArgumentException or IOException or NotSupportedException)
                && EnableRule.IsChecked != true && watch.Automatic)
            {
                rule = watch.Rule! with { Enabled = false };
            }
            store.SaveRule(watch.Id, rule);
            SavedEnabled = rule.Enabled;
            DialogResult = true;
        }
        catch (Exception ex) { Status(ex.Message, true); }
    }
}
