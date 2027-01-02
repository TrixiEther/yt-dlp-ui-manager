using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace YtDlpManager;

internal readonly record struct ProfileScope(string ChannelId, string PlaylistId)
{
    public static ProfileScope Global => new("", "");
    public bool IsGlobal => ChannelId == "";
    public string Label => IsGlobal ? "Общий профиль" : PlaylistId == "" ? "Профиль канала"
        : PlaylistId == Playlist.ShortsId ? "Профиль Shorts" : PlaylistId == Playlist.StreamsId ? "Профиль эфиров" : "Профиль плейлиста";
}

internal sealed record ProfileList(List<DownloadProfile> Items, DownloadProfile? Inherited, DownloadProfile? Selected)
{
    public DownloadProfile Effective => Selected ?? Inherited ?? Items[0];
}

internal sealed partial class CatalogStore
{
    static void CreateProfiles(SqliteTransaction tx)
    {
        Execute(tx, """
            ALTER TABLE Downloads ADD COLUMN ProfileJson TEXT;
            CREATE TABLE Profiles(Id TEXT PRIMARY KEY, NameKey TEXT UNIQUE NOT NULL, Body TEXT NOT NULL);
            CREATE TABLE ProfileSelections(
                ChannelId TEXT NOT NULL, PlaylistId TEXT NOT NULL,
                ProfileId TEXT NOT NULL REFERENCES Profiles(Id) ON DELETE CASCADE,
                PRIMARY KEY(ChannelId, PlaylistId)
            );
            PRAGMA user_version=3;
            """);
        foreach (var item in DownloadProfile.Defaults) WriteProfile(tx, item);
        SelectProfile(tx, ProfileScope.Global, DownloadProfile.Best.Id);
    }

    static void WriteProfile(SqliteTransaction tx, DownloadProfile item)
    {
        if (item.Streams != null) throw new ArgumentException("Выбор потоков действует только для одного задания.");
        item.Arguments();
        try
        {
            Execute(tx, """
                INSERT INTO Profiles(Id,NameKey,Body) VALUES($id,$name,$body)
                ON CONFLICT(Id) DO UPDATE SET NameKey=excluded.NameKey,Body=excluded.Body
                """, ("$id", item.Id), ("$name", item.Name.Trim().ToUpperInvariant()),
                ("$body", JsonSerializer.Serialize(item)));
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
        {
            throw new ArgumentException("Профиль с таким названием уже есть.", ex);
        }
    }

    public ProfileList Profiles(ProfileScope scope)
    {
        using var db = Open();
        var items = new List<DownloadProfile>();
        using (var cmd = Command(db, "SELECT Body FROM Profiles ORDER BY rowid"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) items.Add(JsonSerializer.Deserialize<DownloadProfile>(r.GetString(0))!);

        DownloadProfile? Assigned(ProfileScope key)
        {
            using var cmd = Command(db, """
                SELECT ProfileId FROM ProfileSelections WHERE ChannelId=$channel AND PlaylistId=$playlist
                """, ("$channel", key.ChannelId), ("$playlist", key.PlaylistId));
            var id = cmd.ExecuteScalar() as string;
            return items.Find(item => item.Id == id);
        }

        var global = Assigned(ProfileScope.Global) ?? items[0];
        if (scope.IsGlobal) return new(items, null, global);
        var parent = scope.PlaylistId == "" ? global : Assigned(new(scope.ChannelId, "")) ?? global;
        return new(items, parent, Assigned(scope));
    }

    static void SelectProfile(SqliteTransaction tx, ProfileScope scope, string? id)
    {
        if (id == null)
            Execute(tx, "DELETE FROM ProfileSelections WHERE ChannelId=$c AND PlaylistId=$p",
                ("$c", scope.ChannelId), ("$p", scope.PlaylistId));
        else
            Execute(tx, "INSERT OR REPLACE INTO ProfileSelections VALUES($c,$p,$id)",
                ("$c", scope.ChannelId), ("$p", scope.PlaylistId), ("$id", id));
    }

    public void SetProfile(ProfileScope scope, string? id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        SelectProfile(tx, scope, id);
        tx.Commit();
    }

    public void SaveProfile(DownloadProfile item, ProfileScope scope)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        WriteProfile(tx, item);
        SelectProfile(tx, scope, item.Id);
        tx.Commit();
    }

    public void DeleteProfile(string id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var used = Command(tx, """
            SELECT 1 FROM Watches WHERE json_extract(RuleJson,'$.Enabled')=1
            AND json_extract(RuleJson,'$.ProfileId')=$id LIMIT 1
            """, ("$id", id));
        if (used.ExecuteScalar() != null)
            throw new InvalidOperationException("Профиль выбран для автозагрузки. Сначала измените правило подписки.");
        Execute(tx, "DELETE FROM Profiles WHERE Id=$id AND (SELECT COUNT(*) FROM Profiles)>1", ("$id", id));
        using var changed = Command(tx, "SELECT changes()");
        if ((long)changed.ExecuteScalar()! != 1) throw new InvalidOperationException("Нужно оставить хотя бы один профиль.");
        tx.Commit();
    }
}
