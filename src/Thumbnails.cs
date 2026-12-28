using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace YtDlpManager;

internal sealed class Thumbnails(string directory, ProxyStore proxies) : IDisposable
{
    readonly object gate = new();
    HttpClient? client;
    ProxySettings? active;
    bool disposed;

    HttpClient Client()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var settings = proxies.Current;
            if (client != null && ReferenceEquals(active, settings)) return client;
            client?.Dispose();
            client = settings.CreateClient();
            active = settings;
            return client;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            client?.Dispose();
        }
    }

    readonly Dictionary<string, Task<BitmapSource?>> images = [];
    readonly SemaphoreSlim slots = new(4);

    public async void Show(Image image)
    {
        image.Source = null;
        var item = image.DataContext;
        string? url = item switch
        {
            Channel channel => channel.Avatar,
            Video video => video.Thumbnail,
            Playlist playlist => playlist.Thumbnail,
            DownloadJob job => job.Thumbnail,
            _ => null
        };
        if (url == null) return;
        if (!images.TryGetValue(url, out var task))
        {
            if (images.Count >= 150) images.Remove(images.Keys.First());
            images[url] = task = Task.Run(() => FetchAsync(url, item is Channel ? 112 : 300));
        }
        var bitmap = await task;
        if (bitmap == null) images.Remove(url);
        if (ReferenceEquals(image.DataContext, item)) image.Source = bitmap;
    }

    static BitmapSource Decode(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = width;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    async Task<BitmapSource?> FetchAsync(string url, int width)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
            || !(uri.Host.EndsWith(".ytimg.com", StringComparison.OrdinalIgnoreCase)
                 || uri.Host is "yt3.googleusercontent.com" or "yt3.ggpht.com")) return null;

        var file = Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".img");
        await slots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (File.Exists(file))
            {
                try { return Decode(await File.ReadAllBytesAsync(file).ConfigureAwait(false), width); }
                catch (Exception) { /* Refetch an incomplete or damaged image. */ }
            }
            var bytes = await Client().GetByteArrayAsync(uri).ConfigureAwait(false);
            var image = Decode(bytes, width);
            try
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return image;
        }
        catch (Exception) { return null; } // Leave initials or the default cover visible.
        finally { slots.Release(); }
    }
}
