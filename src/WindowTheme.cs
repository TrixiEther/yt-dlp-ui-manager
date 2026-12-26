using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;

namespace YtDlpManager;

[JsonConverter(typeof(JsonStringEnumConverter<Appearance>))]
internal enum Appearance { System, Light, Dark, Original }

internal sealed class WindowTheme
{
    readonly Window window;
    readonly Func<bool> systemIsDark;
    ResourceDictionary? palette;
    Appearance activePalette;

    public Appearance Choice { get; private set; }

    public WindowTheme(Window window, Func<bool>? systemIsDark = null)
    {
        this.window = window;
        this.systemIsDark = systemIsDark ?? WindowsUsesDarkApps;
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            HwndSource.FromHwnd(handle)?.AddHook(OnWindowMessage);
            ApplyCaption(handle);
        };
    }

    public void Apply(Appearance choice)
    {
        Choice = choice;
        var effective = choice == Appearance.System
            ? (systemIsDark() ? Appearance.Dark : Appearance.Light)
            : choice;
        if (palette != null && effective == activePalette) return;

        var next = new ResourceDictionary
        {
            Source = new Uri($"/yt-dlp-ui-manager;component/Themes/{effective}.xaml", UriKind.Relative)
        };
        var dictionaries = window.Resources.MergedDictionaries;
        dictionaries.Add(next);
        if (palette != null) dictionaries.Remove(palette);
        palette = next;
        activePalette = effective;
        ApplyCaption(new WindowInteropHelper(window).Handle);
    }

    nint OnWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int WmSettingChange = 0x001A, WmThemeChanged = 0x031A;
        if (Choice == Appearance.System && message is WmSettingChange or WmThemeChanged)
            window.Dispatcher.InvokeAsync(() => Apply(Choice));
        return 0;
    }

    static bool WindowsUsesDarkApps()
    {
        const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        try { return Registry.GetValue(key, "AppsUseLightTheme", 1) is 0; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException
                                   or System.IO.IOException) { return false; }
    }

    void ApplyCaption(nint handle)
    {
        if (handle == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985)) return;
        const int useImmersiveDarkMode = 20;
        int enabled = activePalette == Appearance.Dark ? 1 : 0;
        DwmSetWindowAttribute(handle, useImmersiveDarkMode, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
