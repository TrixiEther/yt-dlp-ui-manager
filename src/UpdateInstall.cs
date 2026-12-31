using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace YtDlpManager;

internal static class UpdateInstall
{
    internal const string Apply = "--apply-release";
    internal const string Failed = "--update-failed";
    internal const string Updated = "--updated";
    const string Helper = "apply.exe";
    static string Cache => Path.Combine(Path.GetDirectoryName(Preferences.DefaultFile)!, "updates");
    static string InstalledPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "yt-dlp-ui-manager", AppRelease.Exe);

    internal static PackageKind KindFor(string exe) =>
        string.Equals(Path.GetFullPath(exe), InstalledPath, StringComparison.OrdinalIgnoreCase)
            ? PackageKind.Msi : PackageKind.Portable;

    internal static string CreateStage(string? root = null) =>
        Directory.CreateDirectory(Path.Combine(root ?? Cache, Guid.NewGuid().ToString("N"))).FullName;

    internal static void Clean(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            if (!Guid.TryParseExact(info.Name, "N", out _) || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var file in info.EnumerateFiles())
                if (file.Name is Helper or AppRelease.Exe or AppRelease.Sums or AppRelease.Signature ||
                    file.Name.StartsWith("yt-dlp-ui-manager-", StringComparison.Ordinal) && file.Extension == ".msi")
                    file.Delete();
            info.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void CleanPrevious()
    {
        try
        {
            if (!Directory.Exists(Cache)) return;
            foreach (var directory in Directory.EnumerateDirectories(Cache)) Clean(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void CheckTarget(string path, PackageKind kind)
    {
        if (kind != KindFor(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new UpdateException("Невозможно определить способ установки.");
        if (kind == PackageKind.Msi &&
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\yt-dlp-ui-manager", "Installed", null) as string != AppRelease.Current.ToString())
            throw new UpdateException("Проверьте установку MSI и версию приложения.");
    }

    // Only the published, single-file app can be its own temporary helper.
    internal static async Task HandoffAsync(PackageProof proof, bool tray, CancellationToken token)
    {
#pragma warning disable IL3000 // An empty Location is the intentional single-file check.
        if (typeof(App).Assembly.Location.Length != 0)
            throw new UpdateException("Обновление доступно в установленной или переносной сборке.");
#pragma warning restore IL3000
        string target = Environment.ProcessPath!;
        CheckTarget(target, proof.Kind);
        var helper = Path.Combine(proof.Directory, Helper);
        var original = await Task.Run(() =>
        {
            using var image = File.OpenRead(target);
            File.Copy(target, helper);
            return Convert.ToHexStringLower(SHA256.HashData(image));
        }, token);
        using var locked = File.OpenRead(helper);
        await Task.Run(() => PackageProof.Verify(locked, original), token);
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false, WorkingDirectory = proof.Directory, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { Apply, Environment.ProcessId.ToString(), proof.Version.ToString(), tray ? "tray" : "window" }
        };
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new IOException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var input = child.StandardInput;
        if (await child.StandardOutput.ReadLineAsync(timeout.Token) != "ready")
            throw new UpdateException("Не удалось подготовить установку. Текущая версия продолжает работать.");
        token.ThrowIfCancellationRequested();
        input.WriteLine("install");
    }

    // No target path, URLs, shell commands or verification keys are accepted on the command line.
    internal static int RunHelper(string[] args)
    {
        try
        {
            if (args is not [Apply, var id, var number, "tray" or "window"] ||
                !int.TryParse(id, out int pid) || !Version.TryParse(number, out var version) ||
                version.Build < 0 || version.Revision >= 0 || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
            var helper = new FileInfo(Environment.ProcessPath!);
            var stage = helper.Directory!;
            if (helper.Name != Helper || !Guid.TryParseExact(stage.Name, "N", out _) ||
                !string.Equals(stage.Parent?.FullName, Cache, StringComparison.OrdinalIgnoreCase)) return 1;

            using var parent = Process.GetProcessById(pid);
            var target = parent.MainModule!.FileName;
            var kind = KindFor(target);
            CheckTarget(target, kind);
            var original = Hash(helper.FullName);
            if (Hash(target) != original) return 1;
            var proof = PackageProof.Read(stage.FullName, version, kind, Publisher.PublicKey);
            using var package = File.OpenRead(proof.PathToPackage);
            PackageProof.Verify(package, proof.PackageHash);
            using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            output.WriteLine("ready");
            using var input = new StreamReader(Console.OpenStandardInput());
            if (input.ReadLine() != "install" || !parent.WaitForExit(120_000)) return 1;

            bool tray = args[3] == "tray";
            var shortcut = new StartupShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Startup,
                Environment.SpecialFolderOption.DoNotVerify), target);
            return ApplyAndRestart(proof, package, target, original, tray, shortcut, InstallMsi, Restart) ? 0 : 1;
        }
        catch { return 1; }
    }

    static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    internal static ProcessStartInfo MsiCommand(string package) => new(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true,
        ArgumentList = { "/i", package, "/quiet", "/norestart", "REBOOT=ReallySuppress" }
    };

    static int InstallMsi(string package)
    {
        using var process = Process.Start(MsiCommand(package)) ?? throw new IOException();
        process.WaitForExit();
        return process.ExitCode;
    }

    internal static ProcessStartInfo RestartCommand(string exe, bool tray, bool success)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        if (tray) start.ArgumentList.Add(StartupShortcut.Argument);
        start.ArgumentList.Add(success ? Updated : Failed);
        return start;
    }

    static void Restart(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException();
        if (process.WaitForExit(2000) && process.ExitCode != 0) throw new IOException();
    }

    internal static bool ApplyAndRestart(PackageProof proof, Stream package, string target, string original,
        bool tray, StartupShortcut shortcut, Func<string, int> installMsi, Action<ProcessStartInfo> restart)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N");
        string backup = temp + ".bak";
        bool replaced = false, restarted = false;
        try
        {
            if (Hash(target) != original) return false;
            PackageProof.Verify(package, proof.PackageHash);
            if (proof.Kind == PackageKind.Msi)
            {
                bool startup = shortcut.Enabled;
                try
                {
                    if (installMsi(proof.PathToPackage) is not (0 or 3010)) throw new IOException();
                }
                finally
                {
                    if (startup && !shortcut.Exists) shortcut.Set(true);
                }
            }
            else
            {
                // Place the replacement beside the original, including on removable drives.
                using (var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    package.CopyTo(copy);
                    copy.Flush(true);
                }
                if (Hash(temp) != proof.ExeHash) throw new IOException();
                File.Replace(temp, target, backup);
                replaced = true;
            }
            using var installed = File.OpenRead(target);
            PackageProof.Verify(installed, proof.ExeHash);
            restart(RestartCommand(target, tray, true));
            restarted = true;
            return true;
        }
        catch
        {
            // MajorUpgrade runs inside the MSI transaction. Portable installs have their own rollback.
            if (replaced && File.Exists(backup)) File.Replace(backup, target, null);
            if (File.Exists(target))
            {
                using var restored = File.OpenRead(target);
                var hash = Convert.ToHexStringLower(SHA256.HashData(restored));
                if (hash == original || hash == proof.ExeHash)
                    restart(RestartCommand(target, tray, false));
            }
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
                if (replaced && restarted) File.Delete(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
