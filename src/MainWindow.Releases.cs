using System.Windows;
using System.Windows.Threading;

namespace YtDlpManager;

public partial class MainWindow
{
    readonly AppUpdates updates = null!;
    readonly bool checkReleases;
    readonly bool? restartResult;
    readonly DispatcherTimer releaseTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly CancellationTokenSource releaseStop = new();
    bool preparingUpdate, handedOff;

    void StartReleases()
    {
        updates.Changed += ReleaseChanged;
        updates.Notify += message =>
        {
            if (closed || exitRequested) return;
            SetStatus(message, updates.Error);
            if (!IsVisible)
            {
                try { tray?.NotifyRelease(message, () => { RestoreWindow(); ShowReleases(false); }); }
                catch (Exception ex) { log.Error(Area.App, ex); }
            }
        };
        releaseTimer.Tick += (_, _) => TryRelease();
        if (checkReleases) releaseTimer.Start();
        if (restartResult is bool success) updates.RestartResult(success);
        else if (checkReleases) TryRelease();
    }

    void StopReleases()
    {
        releaseTimer.Stop();
        releaseStop.Cancel();
        updates?.Stop(handedOff);
    }

    void ReleaseChanged()
    {
        if (exitRequested || closed) return;
        ReleaseButton.Visibility = updates.Available != null || updates.Error ? Visibility.Visible : Visibility.Collapsed;
        ReleaseButton.Content = updates.Pending != null ? "Обновление готово" :
            updates.Error ? "Проверить обновления" : $"Обновить до {updates.Available?.Version}";
        releaseTimer.Interval = updates.Pending != null ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(1);
        if (updates.Pending != null) releaseTimer.Start();
        if (queue != null && queue.HoldForUpdate && updates.Pending == null)
        {
            queue.HoldForUpdate = false;
            queue.Wake();
        }
    }

    void Release_Click(object sender, RoutedEventArgs e) => ShowReleases(false);

    void ShowReleases(bool manual)
    {
        if (closed || exitRequested || preparingUpdate || !IsEnabled || OwnedWindows.Count != 0) return;
        if (!storageReady)
        {
            SetStatus("Обновления недоступны. Проверьте доступ к настройкам и каталогу, затем перезапустите приложение.", true);
            return;
        }
        var dialog = new ReleaseWindow(updates, SavePreferences, theme.Choice, manual) { Owner = this };
        dialog.ShowDialog();
        if (updates.Pending != null) TryRelease();
    }

    async void TryRelease()
    {
        if (closed || exitRequested || preparingUpdate) return;
        if (updates.Pending is not { } package)
        {
            if (checkReleases) await updates.CheckIfDue(DateTimeOffset.UtcNow);
            return;
        }
        if (!IsEnabled || OwnedWindows.Count != 0 || operation != null || runningScans.Count != 0) return;
        if (queue != null)
        {
            queue.HoldForUpdate = true;
            if (queue.Current != null || !queue.Idle.IsCompleted) return;
        }
        preparingUpdate = true;
        IsEnabled = false;
        try
        {
            if (!SavePreferences()) throw new UpdateException("Сначала сохраните настройки приложения.");
            await UpdateInstall.HandoffAsync(package, !IsVisible && tray != null, releaseStop.Token);
            handedOff = true;
        }
        catch (Exception ex)
        {
            updates.Failure(ex);
            IsEnabled = true;
        }
        finally { preparingUpdate = false; }
        if (handedOff)
        {
            exitRequested = true;
            Close();
        }
    }
}
