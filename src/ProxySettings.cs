using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace YtDlpManager;

internal enum ProxyKind { Http, Socks5 }

internal sealed record ProxySettings(bool Enabled, ProxyKind Kind, string Host, int Port,
    string Username = "", string Password = "")
{
    public static readonly ProxySettings Off = new(false, ProxyKind.Http, "", 8080);
    public string Protocol => Kind == ProxyKind.Http ? "HTTP" : "SOCKS5";
    public override string ToString() => Enabled ? Protocol : "Выкл.";

    public ProxySettings Validate()
    {
        if (!Enum.IsDefined(Kind)) throw new ArgumentException("Выберите HTTP или SOCKS5.");
        if (Port is < 1 or > 65535) throw new ArgumentException("Введите порт от 1 до 65535.");
        if (Host == null || Username == null || Password == null) throw new ArgumentException("Проверьте параметры прокси.");
        if (this == Off) return Off;
        const string hint = "Введите только имя сервера или IP-адрес. Порт укажите отдельно.";
        string host = Host.Trim();
        if (host.StartsWith('[') && host.EndsWith(']') && host.Contains(':')) host = host[1..^1];
        if (host.Length == 0 || host.IndexOfAny(['%', '[', ']']) >= 0) throw new ArgumentException(hint);
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                host != address.ToString()) throw new ArgumentException(hint);
            host = address.ToString();
        }
        else
        {
            try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host).ToLowerInvariant(); }
            catch (ArgumentException) { throw new ArgumentException(hint); }
            if (host.Length > 253 || host.All(c => char.IsAsciiDigit(c) || c == '.') ||
                host.Split('.').Any(part => part.Length is 0 or > 63 || part[0] == '-' || part[^1] == '-' ||
                    part.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                throw new ArgumentException(hint);
        }
        if (Username.Length != 0 || Password.Length != 0)
        {
            if (string.IsNullOrWhiteSpace(Username) || Password.Length == 0)
                throw new ArgumentException("Для авторизации нужны логин и пароль.");
            if (Username.Any(char.IsControl) || Password.Any(char.IsControl) ||
                Kind == ProxyKind.Http && Username.Contains(':'))
                throw new ArgumentException("Проверьте символы в логине и пароле. Для HTTP в логине нельзя использовать двоеточие.");
            if (Kind == ProxyKind.Socks5 && (Encoding.UTF8.GetByteCount(Username) > 255 || Encoding.UTF8.GetByteCount(Password) > 255))
                throw new ArgumentException("Для SOCKS5 логин и пароль должны занимать до 255 байт каждый.");
        }
        return this with { Host = host };
    }

    string Server => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    // yt-dlp reads shlex tokens from stdin. Keep the target there too, so no download can
    // start if it fails to read the configuration. SOCKS5h delegates DNS to the proxy.
    internal string InputFor(string url)
    {
        if (!Enabled || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || url.Any(char.IsControl) || url.Contains('\''))
            throw new EngineException(Problem.ProxySettings);
        string scheme = Kind == ProxyKind.Http ? "http" : "socks5h";
        string auth = Username.Length == 0 ? "" : Uri.EscapeDataString(Username) + ":" + Uri.EscapeDataString(Password) + "@";
        return $"--proxy '{scheme}://{auth}{Server}'\n'{url}'\n";
    }

    public HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            MaxConnectionsPerServer = 4, AllowAutoRedirect = false, UseCookies = false
        };
        if (Enabled)
        {
            string scheme = Kind == ProxyKind.Http ? "http" : "socks5";
            var proxy = new WebProxy(new Uri($"{scheme}://{Server}"));
            if (Username.Length != 0) proxy.Credentials = new NetworkCredential(Username, Password);
            handler.Proxy = proxy;
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 3_000_000 };
    }
}

// One immutable snapshot per process launch. Null means the encrypted file could not
// be opened. It must never be treated as an explicit choice to bypass the proxy.
internal sealed class ProxyStore
{
    readonly string file;
    volatile ProxySettings? current;
    public ProxySettings? Saved => current;
    public ProxySettings Current => current ?? throw new EngineException(Problem.ProxySettings);

    public ProxyStore(string directory)
    {
        file = Path.Combine(directory, "proxy.dat");
        try
        {
            byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
            try { current = JsonSerializer.Deserialize<ProxySettings>(clear)?.Validate(); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { current = ProxySettings.Off; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException)
        {
            current = null;
        }
    }

    public void Save(ProxySettings settings)
    {
        var validated = settings.Validate();
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(validated);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, file, overwrite: true);
            current = validated;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
