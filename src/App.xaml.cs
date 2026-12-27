using System.Windows;

namespace YtDlpManager;

public partial class App : Application
{
    EventWaitHandle? activate;
    RegisteredWaitHandle? listener;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\YtDlpManager." + user, out bool first);
        if (!first)
        {
            activate.Set();
            Shutdown();
            return;
        }
        var window = new MainWindow();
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
