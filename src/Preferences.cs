using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YtDlpManager;

internal sealed record Preferences([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<Channel>? Channels, string? SelectedId, string Folder, Appearance Theme = Appearance.System, bool CloseToTray = true,
    UpdateOptions? Updates = null)
{
    public static readonly string DefaultFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YtDlpManager", "settings.json");

    public static Preferences Load(string path)
    {
        if (File.Exists(path))
        {
            var data = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path));
            if (data?.Folder is not null
                && (data.Channels == null || data.Channels.All(c => c?.Id != null && YouTube.IsChannelId(c.Id) && !string.IsNullOrWhiteSpace(c.Name))))
                return data;
            throw new InvalidDataException("Не удалось прочитать список каналов.");
        }
        return Empty();
    }

    public static Preferences Empty()
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return new(null, null, folder);
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }
}
