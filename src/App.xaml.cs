using System.Windows;

namespace YtDlpManager;

public partial class App : Application
{
    EventWaitHandle? activate;
    RegisteredWaitHandle? listener;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == UpdateInstall.Apply)
        {
            Shutdown(UpdateInstall.RunHelper(e.Args));
            return;
        }
        bool toTray = e.Args.Contains(StartupShortcut.Argument, StringComparer.OrdinalIgnoreCase);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\YtDlpManager." + user, out bool first);
        if (!first)
        {
            if (!toTray) activate.Set();
            Shutdown();
            return;
        }
        UpdateInstall.CleanPrevious();
        bool? result = e.Args.Contains(UpdateInstall.Failed) ? false : e.Args.Contains(UpdateInstall.Updated) ? true : null;
        var window = new MainWindow(Preferences.DefaultFile, enableTray: true, startInTray: toTray,
            checkReleases: true, restartResult: result);
        MainWindow = window;
        SessionEnding += (_, _) => window.EndSession();
        listener = ThreadPool.RegisterWaitForSingleObject(activate,
            (_, _) => Dispatcher.InvokeAsync(window.RestoreWindow), null, Timeout.Infinite, false);
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        activate?.Dispose();
        base.OnExit(e);
    }
}
