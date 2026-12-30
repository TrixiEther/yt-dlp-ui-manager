using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace YtDlpManager;

public partial class SingleVideoWindow : Window
{
    readonly CatalogStore store;
    readonly SingleVideo item;
    readonly DispatcherTimer previewDelay = new() { Interval = TimeSpan.FromMilliseconds(240) };
    internal bool Added { get; private set; }
    internal DownloadProfile SelectedProfile => (DownloadProfile)Profiles.SelectedItem;

    internal SingleVideoWindow(CatalogStore store, SingleVideo item, string root, DownloadProfile? selected,
        Thumbnails images, Appearance theme)
    {
        this.store = store;
        this.item = item;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        var video = item.Video;
        DataContext = video;
        Author.Text = video.Author ?? "Неизвестный канал";
        Info.Text = video.Duration.Length > 0 ? $"{video.Duration}  ·  {video.Id}" : video.Id;
        Loaded += (_, _) =>
        {
            Profiles.Focus();
            images.Show(Cover);
        };

        var profiles = store.Profiles(ProfileScope.Global);
        selected ??= profiles.Effective;
        if (!profiles.Items.Contains(selected)) profiles.Items.Insert(0, selected);
        Profiles.ItemsSource = profiles.Items;
        Profiles.SelectedItem = selected;
        RootFolder.Text = root;
        RootFolder.TextChanged += (_, _) =>
        {
            previewDelay.Stop();
            TargetLabel.Text = "Проверяем путь…";
            Target.Text = "";
            previewDelay.Start();
        };
        previewDelay.Tick += (_, _) => Preview();
        Closed += (_, _) => previewDelay.Stop();
        Preview();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Holding Enter in the link field must not also confirm the download.
        if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }

    void Preview()
    {
        previewDelay.Stop();
        try
        {
            var job = store.PreviewJob(item.Video, RootFolder.Text, item.Author, null);
            TargetLabel.Text = "Видео сохранится в папке";
            Target.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            Target.Text = job.Folder;
        }
        catch (Exception ex) { Error(ex.Message); }
    }

    void Error(string text)
    {
        TargetLabel.Text = "Проверьте параметры загрузки";
        Target.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        Target.Text = text;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для скачанного видео" };
        if (Directory.Exists(RootFolder.Text)) dialog.InitialDirectory = RootFolder.Text;
        if (dialog.ShowDialog(this) == true) RootFolder.Text = dialog.FolderName;
    }

    void Confirm_Click(object sender, RoutedEventArgs e)
    {
        previewDelay.Stop();
        try
        {
            // Enqueue rechecks the ID in the same transaction as the insert. An automatic
            // job may have arrived while the user was choosing a folder or profile.
            Added = store.Enqueue([item.Video], RootFolder.Text, item.Author, null, SelectedProfile).Added == 1;
            DialogResult = true;
        }
        catch (Exception ex) { Error(ex.Message); }
    }
}
