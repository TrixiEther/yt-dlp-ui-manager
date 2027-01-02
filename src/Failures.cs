using System.IO;
using System.Net.Http;
using System.Net.Sockets;

namespace YtDlpManager;

internal sealed class EngineException(Problem problem) : InvalidOperationException(Failures.Describe(problem))
{
    public Problem Problem { get; } = problem;
}

internal static class Failures
{
    public static Problem From(Exception ex) => ex switch
    {
        EngineException engine => engine.Problem,
        TimeoutException => Problem.Timeout,
        HttpRequestException { StatusCode: { } code } => Classify($"HTTP Error {(int)code}"),
        HttpRequestException or SocketException => Problem.Connection,
        FileNotFoundException => Problem.Missing,
        DiskWaitException or IOException or UnauthorizedAccessException => Problem.Disk,
        Microsoft.Data.Sqlite.SqliteException => Problem.Database,
        InvalidDataException => Problem.Incomplete,
        _ => Problem.Other
    };

    public static Problem Classify(string reason, bool usingProxy = false)
    {
        bool Has(params string[] variants) => variants.Any(s => reason.Contains(s, StringComparison.OrdinalIgnoreCase));
        if (usingProxy)
        {
            if (Has("HTTP Error 407", "407 Proxy", "Proxy Authentication", "SOCKS5 authentication",
                "authentication methods were rejected", "invalid password", "SOCKS5 auth"))
                return Problem.ProxyAuth;
            if (Has("ProxyError", "proxy error", "proxy connection", "tunnel connection failed",
                "SOCKS server failure", "Socks5Error", "cannot connect to proxy"))
                return Problem.ProxyConnection;
            return Classify(reason) switch
            {
                Problem.Connection or Problem.Timeout or Problem.Dns => Problem.ProxyConnection,
                Problem.Other => Problem.ProxyRequest,
                var other => other
            };
        }
        if (Has("HTTP Error 429", "Too Many Requests", "rate limited")) return Problem.RateLimit;
        if (Has("HTTP Error 401", "HTTP Error 403", "Sign in", "Private video", "members-only")) return Problem.Access;
        if (Has("certificate verify failed", "CERTIFICATE_VERIFY_FAILED", "certificate has expired")) return Problem.Certificate;
        if (Has("Requested format is not available")) return Problem.Format;
        if (Has("does not have a streams tab", "does not have a live tab")) return Problem.NoStreamsTab;
        if (Has("does not have a shorts tab")) return Problem.NoShortsTab;
        if (Has("does not have a videos tab")) return Problem.NoVideosTab;
        if (Has("Failed to resolve", "getaddrinfo", "NameResolutionError", "name resolution", "no such host")) return Problem.Dns;
        if (Has("timed out", "timeout error", "TimeoutError", "HTTP Error 408", "WinError 10060")) return Problem.Timeout;
        if (Has("HTTP Error 500", "HTTP Error 502", "HTTP Error 503", "HTTP Error 504", "Service Unavailable")) return Problem.Service;
        if (Has("connection reset", "connection aborted", "connection refused", "remote end closed", "network is unreachable",
            "failed to establish a new connection", "WinError 10054", "WinError 10051", "IncompleteRead", "connection broken"))
            return Problem.Connection;
        if (Has("Incomplete data received", "Giving up after")) return Problem.Incomplete;
        return Problem.Other;
    }

    public static bool Temporary(Problem p) => p is Problem.Connection or Problem.Dns or Problem.Timeout or Problem.Service;
    public static string Describe(Problem p) => p switch
    {
        Problem.ProxySettings => "Не удалось прочитать параметры прокси. Откройте настройки и сохраните их заново.",
        Problem.ProxyAuth => "Прокси отклонил авторизацию. Проверьте логин и пароль и повторите попытку.",
        Problem.ProxyConnection => "Нет соединения через прокси. Проверьте тип, адрес, порт и данные входа и повторите попытку.",
        Problem.ProxyRequest => "Запрос через прокси не выполнен. Проверьте настройки подключения и доступность видео.",
        Problem.Dns => "Не удалось определить адрес сервера. Проверьте подключение и DNS.",
        Problem.Timeout => "Сервер не ответил вовремя. Проверьте подключение.",
        Problem.Connection => "Соединение прервано. Проверьте доступ в интернет.",
        Problem.Service => "Сервис временно недоступен. Попробуйте позже.",
        Problem.RateLimit => "YouTube ограничил частоту запросов. Сделайте перерыв.",
        Problem.Access => "YouTube ограничил доступ. Проверьте доступность видео и версию yt-dlp.",
        Problem.Certificate => "Не удалось проверить сертификат. Проверьте дату и время Windows.",
        Problem.Format => "Формат недоступен или изменился. В истории нажмите «Выбрать формат».",
        Problem.AudioMissing => "Нет подходящей звуковой дорожки. Если нет исходной M4A, нажмите «Выбрать формат» и попробуйте MP3 или Opus.",
        Problem.AudioProcessing => "Не удалось обработать аудио. Проверьте FFmpeg, FFprobe и свободное место на диске.",
        Problem.NoStreamsTab => "У канала нет вкладки «Эфиры». Локальные данные сохранены.",
        Problem.NoShortsTab => "У канала нет вкладки Shorts. Локальные данные сохранены.",
        Problem.NoVideosTab => "На канале нет вкладки «Видео».",
        Problem.Incomplete => "Получен неполный ответ. Предыдущий каталог сохранён.",
        Problem.Disk => "Проверьте доступ к папке и свободное место.",
        Problem.Database => "Ошибка локальной базы SQLite.",
        Problem.Missing => "Файл или программа не найдены.",
        _ => "Операция завершилась с ошибкой."
    };

    public static async Task<T> ReadWithRetry<T>(Func<Task<T>> read, CancellationToken token, DiagnosticLog? log,
        Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await read().ConfigureAwait(false); }
            catch (EngineException ex) when (attempt < 2 && Temporary(ex.Problem))
            {
                log?.Write(Area.Engine, Activity.Retry, ex.Problem);
                await (wait ?? Task.Delay)(TimeSpan.FromSeconds(attempt == 0 ? 2 : 6), token).ConfigureAwait(false);
            }
        }
    }
}
