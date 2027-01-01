using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class ProfileWindow : Window
{
    readonly CatalogStore store;
    readonly ProfileScope scope;
    readonly DownloadJob? preview;
    readonly bool proxyConfigured;
    readonly List<DownloadProfile> saved;
    string id;
    internal DownloadProfile? Once { get; private set; }

    internal ProfileWindow(CatalogStore store, ProfileScope scope, DownloadProfile profile, DownloadJob? preview,
        string note, Appearance appearance, bool proxyConfigured)
    {
        this.store = store;
        this.scope = scope;
        this.preview = preview;
        this.proxyConfigured = proxyConfigured;
        id = profile.Id;
        saved = store.Profiles(scope).Items;
        InitializeComponent();
        new WindowTheme(this).Apply(appearance);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        PreviewNote.Text = note;
        FlagHelp.ItemsSource = ExtraFlags.Help;
        Quality.ItemsSource = DownloadProfile.Heights.Select(DownloadProfile.HeightLabel).ToArray();
        Container.ItemsSource = DownloadProfile.Containers.Select(DownloadProfile.FormatLabel).ToArray();
        Subtitles.ItemsSource = new[] { "Выключены", "Отдельные файлы", "Встроить в видео", "Встроить и оставить файлы" };
        Audio.Changed += () => VideoOptions.Visibility = Audio.Format == null ? Visibility.Visible : Visibility.Collapsed;
        LoadDraft(profile);
    }

    void LoadDraft(DownloadProfile profile)
    {
        id = profile.Id;
        ProfileName.Text = profile.Name;
        Audio.Format = profile.AudioFormat;
        Quality.SelectedIndex = Array.IndexOf(DownloadProfile.Heights, profile.MaxHeight);
        Container.SelectedIndex = Array.IndexOf(DownloadProfile.Containers, profile.Container);
        Metadata.IsChecked = profile.Metadata;
        Subtitles.SelectedIndex = Array.IndexOf(DownloadProfile.SubtitleModes, profile.Subtitles);
        Languages.Text = profile.Languages;
        AutoSubs.IsChecked = profile.AutoSubs;
        Rate.Text = profile.Rate;
        Flags.Text = profile.Flags;
        SettingsTab.IsChecked = true;
        DescribeScope();
    }

    void DescribeScope()
    {
        bool existing = saved.Any(p => p.Id == id);
        RemoveProfile.IsEnabled = saved.Count > 1 && existing;
        Message(scope.Label + ". " + (existing
            ? "Изменения затронут все списки с этим профилем. Для отдельных настроек создайте копию."
            : "Новый профиль появится в списке после сохранения."));
    }

    DownloadProfile Draft()
    {
        var item = new DownloadProfile(id, ProfileName.Text.Trim(), DownloadProfile.Heights[Quality.SelectedIndex],
            DownloadProfile.Containers[Container.SelectedIndex], Metadata.IsChecked == true,
            DownloadProfile.SubtitleModes[Subtitles.SelectedIndex],
            string.Join(",", Languages.Text.Split(',', StringSplitOptions.TrimEntries)),
            AutoSubs.IsChecked == true, Rate.Text.Trim().Replace(',', '.'), Flags.Text.Trim())
            { AudioFormat = Audio.Format };
        item.Arguments();
        return item;
    }

    void Message(string text, bool error = false)
    {
        Notice.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        Notice.Text = text;
    }

    void Subtitles_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Languages == null || AutoSubs == null) return;
        Languages.IsEnabled = AutoSubs.IsEnabled = Subtitles.SelectedIndex > 0;
    }

    void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (CommandPanel == null) return;
        SettingsPanel.Visibility = SettingsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FlagsPanel.Visibility = FlagsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CommandPanel.Visibility = CommandTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (FlagsTab.IsChecked == true) { CheckFlags(); return; }
        DescribeScope();
        if (CommandTab.IsChecked != true) return;
        PreviewPath.Text = CommandLine.Text = "";
        try
        {
            var draft = Draft();
            if (preview == null)
            {
                var args = draft.Arguments();
                CommandLine.Text = args.Length == 0 ? "Автоматический выбор yt-dlp." : string.Join(" ", args);
                Message("Без выбранного видео показаны только параметры профиля.");
                return;
            }
            var job = preview with { Profile = draft };
            PreviewPath.Text = DownloadPaths.PreviewPath(job);
            CommandLine.Text = YtDlp.PreviewCommand(job);
            Message(proxyConfigured
                ? "Внешний запуск этой команды не использует прокси и историю приложения."
                : "Предварительный просмотр. Самостоятельный запуск команды не учитывает историю приложения.");
        }
        catch (ArgumentException ex) { Message(ex.Message, true); }
    }

    void Flags_Changed(object sender, TextChangedEventArgs e)
    {
        if (FlagsTab.IsChecked == true) CheckFlags();
    }

    void CheckFlags()
    {
        try
        {
            ExtraFlags.Parse(Flags.Text);
            Message("Разделяйте флаги пробелом или переносом строки. Путь, формат и служебные параметры задаёт приложение.");
        }
        catch (ArgumentException ex) { Message(ex.Message, true); }
    }

    void Insert_Click(object sender, RoutedEventArgs e)
    {
        string flag = (string)((Button)sender).Tag;
        Flags.Text = (Flags.Text.TrimEnd() + " " + flag).TrimStart();
        Flags.Focus();
        Flags.CaretIndex = Flags.Text.Length;
    }

    string UniqueName(string original)
    {
        string basis = original.Length > 54 ? original[..54] : original;
        string name = basis;
        for (int i = 2; saved.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
            name = $"{basis} {i}";
        return name;
    }

    void New_Click(object sender, RoutedEventArgs e)
    {
        LoadDraft(new(Guid.NewGuid().ToString("N"), UniqueName("Новый профиль")));
        ProfileName.Focus();
        ProfileName.SelectAll();
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        id = Guid.NewGuid().ToString("N");
        ProfileName.Text = UniqueName("Копия · " + ProfileName.Text.Trim());
        DescribeScope();
        ProfileName.Focus();
        ProfileName.SelectAll();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        string name = saved.Single(p => p.Id == id).Name;
        if (MessageBox.Show(this, $"Удалить профиль «{name}»? Списки вернутся к унаследованным настройкам. " +
            "Задания в очереди сохранят свои параметры.", "Удалить профиль", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { store.DeleteProfile(id); DialogResult = true; }
        catch (Exception ex) { Message(ex.Message, true); }
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        try { store.SaveProfile(Draft(), scope); DialogResult = true; }
        catch (Exception ex) { Message(ex.Message, true); }
    }

    void Once_Click(object sender, RoutedEventArgs e)
    {
        try { Once = Draft(); DialogResult = true; }
        catch (ArgumentException ex) { Message(ex.Message, true); }
    }
}
