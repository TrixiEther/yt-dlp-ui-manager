using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtDlpManager;

internal enum PackageKind { Portable, Msi }

internal sealed record AppRelease(Version Version, string Notes, PackageKind Kind, long Size, bool Signed)
{
    internal const string Exe = "yt-dlp-ui-manager.exe";
    internal const string Sums = "SHA256SUMS.txt";
    internal const string Signature = Sums + ".sig";
    internal const int MaxPackage = 512 * 1024 * 1024;
    internal static Version Current => Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));
    internal static string Msi(Version version) => $"yt-dlp-ui-manager-{version}-x64.msi";
    internal string Package => Kind == PackageKind.Msi ? Msi(Version) : Exe;

    internal static AppRelease? Latest(Stream response, Version current, PackageKind kind)
    {
        using var json = JsonDocument.Parse(response);
        AppRelease? latest = null;
        foreach (var release in json.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            string tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!tag.StartsWith('v') || !Version.TryParse(tag.AsSpan(1), out var version) ||
                version.Build < 0 || version.Revision >= 0 || tag != "v" + version ||
                version <= (latest?.Version ?? current)) continue;
            long Size(string name) => release.GetProperty("assets").EnumerateArray()
                .Where(a => a.GetProperty("name").GetString() == name && a.GetProperty("state").GetString() == "uploaded")
                .Select(a => a.GetProperty("size").GetInt64()).SingleOrDefault();
            var notes = release.TryGetProperty("body", out var body) ? body.GetString()?.Trim() : null;
            latest = new(version, string.IsNullOrEmpty(notes) ? "Описание выпуска отсутствует." : notes, kind,
                Size(kind == PackageKind.Msi ? Msi(version) : Exe),
                Size(Sums) is > 0 and <= 1024 && Size(Signature) is > 0 and <= 512);
        }
        return latest;
    }
}

internal sealed class UpdateException(string message) : Exception(message);

internal sealed record PackageProof(string Directory, Version Version, PackageKind Kind, string ExeHash, string PackageHash)
{
    internal string PathToPackage => Path.Combine(Directory, Kind == PackageKind.Msi ? AppRelease.Msi(Version) : AppRelease.Exe);

    // The signed bytes bind both packages to the same tag, including the versionless portable EXE.
    internal static PackageProof Read(string directory, Version version, PackageKind kind, string publicKey)
    {
        if (version <= AppRelease.Current) throw new UpdateException("Нужна более новая версия приложения.");
        byte[] ReadSmall(string name, int maximum)
        {
            using var input = File.OpenRead(Path.Combine(directory, name));
            if (input.Length <= 0 || input.Length > maximum) throw new UpdateException("Некорректный файл подписи.");
            var bytes = new byte[input.Length];
            input.ReadExactly(bytes);
            return bytes;
        }
        var sums = ReadSmall(AppRelease.Sums, 1024);
        var signature = ReadSmall(AppRelease.Signature, 512);
        if (!Publisher.Verify(publicKey, sums, signature))
            throw new UpdateException("Подпись издателя не подтверждена. Установка заблокирована.");

        var parts = Encoding.ASCII.GetString(sums).Split('\n');
        string Hash(int index, string name)
        {
            if (parts.Length != 3 || parts[2] != "" || parts[index].Length != 66 + name.Length ||
                parts[index][64..] != "  " + name || !Regex.IsMatch(parts[index][..64], "^[a-f0-9]{64}$"))
                throw new UpdateException("Список файлов не соответствует выбранной версии.");
            return parts[index][..64];
        }
        var msi = Hash(0, AppRelease.Msi(version));
        var exe = Hash(1, AppRelease.Exe);
        return new(directory, version, kind, exe, kind == PackageKind.Msi ? msi : exe);
    }

    internal static void Verify(Stream file, string expected)
    {
        if (file.Length is <= 0 or > AppRelease.MaxPackage || Convert.ToHexStringLower(SHA256.HashData(file)) != expected)
            throw new UpdateException("Контрольная сумма SHA-256 не совпадает. Установка заблокирована.");
        file.Position = 0;
    }
}

internal sealed class ReleaseClient(Func<HttpClient> createClient, string publicKey)
{
    const string Project = "TrixiEther/yt-dlp-ui-manager";
    const string Api = "https://api.github.com/repos/" + Project + "/releases?per_page=100";
    const string Download = "https://github.com/" + Project + "/releases/download/v";

    public async Task<AppRelease?> CheckAsync(PackageKind kind, CancellationToken token)
    {
        using var client = createClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var stream = new MemoryStream();
        await Fetch(client, new Uri(Api), stream, 4_000_000, null, timeout.Token).ConfigureAwait(false);
        stream.Position = 0;
        return AppRelease.Latest(stream, AppRelease.Current, kind);
    }

    internal async Task<PackageProof> DownloadAsync(AppRelease release, string directory, IProgress<int> progress,
        CancellationToken token)
    {
        if (!release.Signed) throw new UpdateException("У выпуска нет подписанного списка файлов. Установка заблокирована.");
        if (release.Size is <= 0 or > AppRelease.MaxPackage)
            throw new UpdateException("Для этого выпуска нет подходящего пакета.");
        using var client = createClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        async Task Get(string name, long limit, IProgress<int>? report = null)
        {
            // Derive every destination from the fixed repository, never from release notes or asset URLs.
            var url = new Uri($"{Download}{release.Version}/{name}");
            await using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, true);
            await Fetch(client, url, file, limit, report, timeout.Token).ConfigureAwait(false);
            if (report != null && file.Length != limit) throw new UpdateException("Пакет получен не полностью.");
        }
        try
        {
            await Get(AppRelease.Sums, 1024).ConfigureAwait(false);
            await Get(AppRelease.Signature, 512).ConfigureAwait(false);
            var proof = PackageProof.Read(directory, release.Version, release.Kind, publicKey);
            await Get(release.Package, release.Size, progress).ConfigureAwait(false);
            using var file = File.OpenRead(proof.PathToPackage);
            PackageProof.Verify(file, proof.PackageHash);
            return proof;
        }
        catch
        {
            UpdateInstall.Clean(directory);
            throw;
        }
    }

    static async Task Fetch(HttpClient client, Uri url, Stream target, long limit, IProgress<int>? report, CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.Host is not ("api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new UpdateException("GitHub перенаправил запрос на неизвестный адрес.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("yt-dlp-ui-manager");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                url = new Uri(url, response.Headers.Location ?? throw new InvalidDataException());
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
                throw new UpdateException("Некорректный ответ GitHub.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] buffer = new byte[65536];
            int last = -1;
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromSeconds(45));
                int read = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (target.Length + read > limit) throw new UpdateException("Размер ответа превышает ожидаемый.");
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                int percent = (int)(100 * target.Length / limit);
                if (last != percent) report?.Report(last = percent);
            }
            if (response.Content.Headers.ContentLength is long length && target.Length != length)
                throw new UpdateException("Ответ GitHub получен не полностью.");
            return;
        }
        throw new UpdateException("Слишком много перенаправлений GitHub.");
    }
}
