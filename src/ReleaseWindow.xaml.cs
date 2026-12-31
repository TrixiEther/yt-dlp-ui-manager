using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace YtDlpManager;

public partial class ReleaseWindow : Window
{
    readonly AppUpdates updates;
    readonly Func<bool> save;
    bool confirmed;

    internal ReleaseWindow(AppUpdates updates, Func<bool> save, Appearance theme, bool manual)
    {
        this.updates = updates;
        this.save = save;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Kind.Text = updates.Kind == PackageKind.Msi ? "Установленная · MSI" : "Переносная · EXE";
        updates.Changed += Render;
        Closed += (_, _) => updates.Changed -= Render;
        Loaded += async (_, _) =>
        {
            Check.Focus();
            if (manual) await updates.CheckAsync(true);
        };
        Render();
    }

    void Render()
    {
        var release = updates.Available;
        Versions.Text = $"Текущая версия  {AppRelease.Current}" +
            (release != null ? $"     ·     Доступна  {release.Version}" : "");
        Notes.Text = release?.Notes ?? "Здесь появится описание нового стабильного выпуска с GitHub.";
        BackgroundCheck.IsChecked = updates.Options.Background;
        Automatic.IsEnabled = updates.Options.Background;
        Automatic.IsChecked = updates.Options.Automatic;
        Status.Text = updates.Status;
        Status.SetResourceReference(TextBlock.ForegroundProperty, updates.Error ? "Error" : "Ink");
        Progress.Visibility = updates.Busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = updates.Busy && !updates.Percent.HasValue;
        Progress.Value = updates.Percent ?? 0;
        Check.IsEnabled = !updates.Busy && updates.Pending == null;
        Later.Content = updates.Busy ? "Отменить" : release == null ? "Закрыть" : "Позже";
        Install.Content = updates.Pending != null ? "Продолжить" : updates.Error && release?.Signed == true ? "Повторить" : "Обновить";
        Install.IsEnabled = !updates.Busy && release is { Signed: true, Size: > 0 and <= AppRelease.MaxPackage };
    }

    void Options_Click(object sender, RoutedEventArgs e)
    {
        var previous = updates.Options;
        updates.Configure(new(BackgroundCheck.IsChecked == true, Automatic.IsChecked == true));
        if (save()) return;
        updates.Configure(previous);
        Status.Text = "Не удалось сохранить параметры обновлений.";
        Status.SetResourceReference(TextBlock.ForegroundProperty, "Error");
    }

    async void Check_Click(object sender, RoutedEventArgs e) => await updates.CheckAsync(true);

    async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (updates.Busy || !Install.IsEnabled) return;
        if (updates.Pending == null) await updates.DownloadAsync();
        if (updates.Pending != null && IsVisible)
        {
            confirmed = true;
            Close();
        }
    }

    void Later_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!confirmed && (updates.Busy || updates.Available != null)) updates.Later();
        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Later_Click(this, e);
        }
        if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }
}
