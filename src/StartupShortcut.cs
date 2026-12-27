using System.IO;
using System.Runtime.InteropServices;

namespace YtDlpManager;

internal sealed class StartupShortcut(string directory, string executable)
{
    internal const string Argument = "--tray";
    readonly string file = Path.Combine(directory, "yt-dlp-ui-manager.lnk");

    internal static StartupShortcut CurrentUser() =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify),
            Environment.ProcessPath!);

    public bool Exists => File.Exists(file);

    public bool Enabled => Exists && Access(write: false);

    // Use the Windows Shell link format. Only an explicit user toggle writes to Startup.
    public void Set(bool enable)
    {
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("Папка автозагрузки Windows недоступна.");
        if (Exists && !Enabled)
            throw new InvalidOperationException("Одноимённый ярлык уже ведёт к другому файлу. Проверьте папку автозагрузки Windows.");
        if (!enable)
        {
            if (Exists) File.Delete(file);
            return;
        }
        if (!File.Exists(executable) || Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для автозапуска откройте приложение через его EXE-файл.");
        Directory.CreateDirectory(directory);
        Access(write: true);
        if (!Enabled) throw new IOException("Не удалось проверить ярлык автозапуска.");
    }

    bool Access(bool write)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(file);
            try
            {
                if (write)
                {
                    link.TargetPath = executable;
                    link.Arguments = Argument;
                    link.WorkingDirectory = Path.GetDirectoryName(executable)!;
                    link.Description = "yt-dlp-ui-manager";
                    link.Save();
                }
                return string.Equals((string)link.TargetPath, executable, StringComparison.OrdinalIgnoreCase)
                    && (string)link.Arguments == Argument;
            }
            finally { Marshal.ReleaseComObject(link); }
        }
        finally { Marshal.ReleaseComObject(shell); }
    }
}
