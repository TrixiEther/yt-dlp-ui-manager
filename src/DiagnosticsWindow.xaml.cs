using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class DiagnosticsWindow : Window
{
    readonly DiagnosticLog log;
    readonly StartupShortcut shortcut;
    readonly string engine;
    readonly ProxyStore proxies;
    readonly Appearance appearance;
    List<LogEntry> shown = [];
    internal bool OpenReleases { get; private set; }

    internal DiagnosticsWindow(DiagnosticLog log, StartupShortcut shortcut, string engine, Appearance theme, ProxyStore proxies)
    {
        this.log = log;
        this.shortcut = shortcut;
        this.engine = engine;
        this.proxies = proxies;
        appearance = theme;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        VersionText.Text = "yt-dlp-ui-manager  " + typeof(App).Assembly.GetName().Version!.ToString(3);
        try { RunAtLogin.IsChecked = shortcut.Enabled; }
        catch (Exception ex) { log.Error(Area.Startup, ex); RunAtLogin.IsEnabled = false; }
        ExplainStartup();
        Refresh();
    }

    void ExplainStartup()
    {
        StartupHint.Text = !RunAtLogin.IsEnabled ? "Windows не разрешила прочитать ярлык автозапуска."
            : RunAtLogin.IsChecked == true ? "Ярлык создан для этого пользователя. Не перемещайте EXE после включения."
            : shortcut.Exists ? "В автозагрузке есть другой ярлык с этим именем. Проверьте его перед включением."
            : "Программа сможет проверять подписки и скачивать видео по расписанию после входа.";
    }

    void RunAtLogin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool enabled = RunAtLogin.IsChecked == true;
            shortcut.Set(enabled);
            log.Write(Area.Startup, enabled ? Activity.Enabled : Activity.Disabled);
            ExplainStartup();
        }
        catch (Exception ex)
        {
            log.Error(Area.Startup, ex);
            RunAtLogin.IsChecked = RunAtLogin.IsChecked != true;
            StartupHint.Text = ex is InvalidOperationException ? ex.Message : "Не удалось изменить ярлык. Проверьте доступ к папке автозагрузки.";
        }
        Refresh();
    }

    void Dependency(string text, bool ok)
    {
        var item = new TextBlock { Text = (ok ? "✓  " : "×  ") + text, FontSize = 13, Margin = new Thickness(0, 0, 22, 0) };
        item.SetResourceReference(ForegroundProperty, ok ? "Ink" : "Error");
        Dependencies.Children.Add(item);
    }

    void Refresh()
    {
        ProxyStatus.Text = proxies.Saved switch
        {
            null => "Ошибка настроек · запросы заблокированы",
            { Enabled: true } p => $"{p.Protocol}  ·  {p.Host}  ·  {p.Port}",
            _ => "Выключен"
        };
        ProxyStatus.SetResourceReference(TextBlock.ForegroundProperty, proxies.Saved == null ? "Error" : "Muted");
        Dependencies.Children.Clear();
        Dependency(engine, engine.StartsWith("yt-dlp  ", StringComparison.Ordinal));
        foreach (var name in new[] { "FFmpeg", "FFprobe", "Deno" })
            Dependency(name, YtDlp.Locate(name + ".exe") != null);
        shown = log.Recent().Where(row => Warnings.IsChecked != true || row.Warning).ToList();
        Heading.Text = $"Диагностика  ·  {shown.Count}";
        Rows.ItemsSource = shown;
        Export.IsEnabled = shown.Count > 0;
        Empty.Text = shown.Count != 0 ? "" : Warnings.IsChecked == true ? "Проблем не найдено" : "В журнале ещё нет событий";
        Notice.Text = log.Unavailable ? "Журнал недоступен. Проверьте свободное место и права на запись."
            : "Последние 300 событий. Журнал хранится на этом ПК без ссылок, путей и названий видео.";
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    void Releases_Click(object sender, RoutedEventArgs e)
    {
        OpenReleases = true;
        DialogResult = false;
    }

    void Proxy_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ProxyWindow(proxies, appearance) { Owner = this };
        if (dialog.ShowDialog() == true) Refresh();
    }

    internal void ExportTo(string path) => File.WriteAllLines(path, shown.Select(entry => entry.Line()).Prepend(VersionText.Text));

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { Filter = "Текстовый файл|*.txt", FileName = $"yt-dlp-ui-manager-{DateTime.Now:yyyyMMdd-HHmm}.txt" };
        if (picker.ShowDialog(this) != true) return;
        try { ExportTo(picker.FileName); Notice.Text = "Журнал сохранён."; }
        catch (Exception ex) { log.Error(Area.Storage, ex); Notice.Text = "Не удалось сохранить файл. Выберите другую папку."; }
    }

    void Exit_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
