using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class AudioOptions : UserControl
{
    internal event Action? Changed;

    public AudioOptions()
    {
        InitializeComponent();
        Formats.ItemsSource = DownloadProfile.AudioFormats.Select(DownloadProfile.FormatLabel).ToArray();
        Formats.SelectedIndex = 0;
        OnlyAudio.Checked += (_, _) => Refresh();
        OnlyAudio.Unchecked += (_, _) => Refresh();
        Formats.SelectionChanged += (_, _) => Refresh();
        Refresh();
    }

    internal string? Format
    {
        get => OnlyAudio.IsChecked == true ? DownloadProfile.AudioFormats[Formats.SelectedIndex] : null;
        set
        {
            Formats.SelectedIndex = Math.Max(0, Array.IndexOf(DownloadProfile.AudioFormats, value));
            OnlyAudio.IsChecked = value != null;
        }
    }

    void Refresh()
    {
        Formats.Visibility = Hint.Visibility = Format == null ? Visibility.Collapsed : Visibility.Visible;
        Hint.Text = Format switch
        {
            "m4a" => "Исходная дорожка M4A без конвертации. FFmpeg нужен только для встраивания данных.",
            "mp3" => "Конвертация в MP3, 192 кбит/с. Нужны FFmpeg и FFprobe.",
            "opus" => "Файл .opus в контейнере Ogg. Конвертация только для других кодеков. Нужны FFmpeg и FFprobe.",
            _ => ""
        };
        Changed?.Invoke();
    }
}
