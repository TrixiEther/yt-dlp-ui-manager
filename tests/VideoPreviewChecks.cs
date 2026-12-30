using Microsoft.Data.Sqlite;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using YtDlpManager;

static partial class Program
{
    static void CheckPreviewStore(string root)
    {
        const string id = "Single_0001";
        const string json = """
            {"id":"Single_0001","title":"Первая: часть","channel":"Тест","channel_id":"UC0000000000000000000002",
             "duration":121,"upload_date":"20240229","release_date":"20240301"}
            """;
        var item = YouTube.ParseSingleVideo(json, id);
        Check(item.Video.Published == new DateOnly(2024, 2, 29) &&
              YouTube.ParseSingleVideo(json.Replace("20240229", "bad"), id).Video.Published == new DateOnly(2024, 3, 1),
              "Preview calendar date and release fallback");
        Check(YouTube.ParseSingleVideo("""{"id":"Single_0001","timestamp":1709164800}""", id).Video.Published == new DateOnly(2024, 2, 29)
            && YouTube.ParseSingleVideo("""{"id":"Single_0001","timestamp":999999999999999}""", id).Video.Published == null,
            "Preview UTC timestamp and invalid date");
        var dir = Path.Combine(root, "preview-store");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        var profile = DownloadProfile.Defaults[1];
        var draft = db.PreviewVideo(item, dir, profile);
        var expected = Path.Combine(dir, "Тест", "Без плейлиста", "Первая_ часть [Single_0001].mp4");
        Check(DownloadPaths.PreviewPath(draft) == expected && !Directory.Exists(draft.Folder) &&
            db.PreviewStateFor(item) == new PreviewState(null, false, false) && db.Jobs().Count == 0,
            "Preview uses the sanitized download template without reserving the file or ID");
        Reject<InvalidOperationException>(() => db.ConfirmVideo(item, dir, profile, follow: true),
            "Preview cannot subscribe to a new channel without explicit addition");
        Reject<ArgumentException>(() => db.ConfirmVideo(item, Path.Combine(dir, new string('a', 205)), profile, true, true),
            "Preview invalid destination rolls back subscription and channel");
        Reject<ArgumentException>(() => db.ConfirmVideo(item, dir, profile with { Flags = "--exec test" }, true, true),
            "Preview does not bypass flag restrictions");
        Check(db.Channels().Count == 0 && db.Watches().Count == 0 && db.Jobs().Count == 0, "Preview errors leave no partial changes");
        Check(db.ConfirmVideo(item, dir, profile).Added && !db.ConfirmVideo(item, dir, profile, true, true).Added &&
            db.Jobs().Count == 1 && db.Watches().Count == 0 && db.Channels().Count == 0,
            "Preview repeat confirmation does not enqueue or subscribe twice");
        var job = db.TakeNext()!;
        Check(DownloadPaths.PreviewPath(job) == expected && job.Seconds == 121 && job.Author == "Тест" &&
            job.Published == item.Video.Published && db.PreviewStateFor(item).Job?.State == DownloadState.Running,
            "Preview snapshot matches the actual queued job");
        db.Finish(job, DownloadState.Failed, error: "Тест");
        Check(db.PreviewStateFor(item).Job is { Retryable: true } && db.ConfirmVideo(item, dir, profile, true, true)
            is { Added: true, AddedChannel: not null, WatchId: not null }, "Preview explicit channel and subscription choice");
        var author = item.Author!;
        db.SavePage(new(author, [item.Video], false), default);
        db = new CatalogStore(dir);
        db.Initialize([]);
        Check(db.PreviewStateFor(item) is { InCatalog: true, Followed: true, Job.State: DownloadState.Queued }
            && db.Search(author.Id, null, "", 1).Rows.Single() == item.Video && db.Watches().Single().LastSuccess == null,
            "Preview date, author and opt-in persist without a synthetic baseline");

        var old = Path.Combine(root, "preview-v7");
        var legacy = new CatalogStore(old);
        legacy.Initialize([]);
        legacy.SaveDirectPlaylist(YouTube.ParseDirectPlaylist("""
            {"id":"PLsaved","title":"Уроки","entries":[{"id":"Single_0001","title":"Тест"}]}
            """, "PLsaved"), default);
        var playlist = legacy.Playlists(null).Single();
        legacy.Follow(playlist.Source!.Id, playlist.Id, DateTimeOffset.UtcNow);
        legacy.Enqueue([item.Video], old, playlist.Source, playlist, profile);
        using (var sql = new SqliteConnection("Data Source=" + Path.Combine(old, "catalog.db")))
        {
            sql.Open();
            using var cmd = sql.CreateCommand();
            cmd.CommandText = RestoreV7;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        legacy.Initialize([]);
        Check(legacy.Playlists(null).Single() == playlist && legacy.Watches().Single().Playlist?.Id == playlist.Id &&
            legacy.Jobs().Single() is { VideoId: id, Profile.Id: "hd", Published: null, Seconds: null } &&
            legacy.Search(playlist.Source.Id, playlist.Id, "", 10).Rows.Single().Id == id,
            "Preview v7 migration keeps direct playlist, watch, queue and profile");
    }

    static void CachePreviewCover(string directory)
    {
        const string url = "https://i.ytimg.com/vi/Single_0001/hqdefault.jpg";
        var file = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".img";
        var cache = Directory.CreateDirectory(Path.Combine(directory, "images"));
        File.Copy(Path.Combine("src", "Mascot.png"), Path.Combine(cache.FullName, file));
    }

    static void CheckPreviewKeys(SingleVideoWindow dialog)
    {
        dialog.Profiles.Focus();
        Check(dialog.Profiles.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
            FocusManager.GetFocusedElement(dialog) == dialog.RootFolder &&
            dialog.RootFolder.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
            FocusManager.GetFocusedElement(dialog) == dialog.Browse && dialog.Confirm.IsDefault && dialog.Dismiss.IsCancel,
            "Preview keyboard traversal, default confirmation and Escape");
    }

    static void OpenCard(MainWindow owner, Button button, Action<SingleVideoWindow> verify)
    {
        var edit = owner.Dispatcher.InvokeAsync(() =>
        {
            var dialog = owner.OwnedWindows.OfType<SingleVideoWindow>().Single();
            try { verify(dialog); }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        Click(button);
        if (!edit.Task.IsCompleted) throw new Exception("Preview did not open");
        edit.Task.GetAwaiter().GetResult();
    }

    static void CheckExistingCard(MainWindow owner, DownloadJob job)
    {
        owner.Transfers.Rows.UpdateLayout();
        OpenCard(owner, FindButton(owner.Transfers.Rows, "preview")!, dialog =>
        {
            Check(dialog.DisplayedJob == job.Id && !dialog.Confirm.IsVisible && !dialog.Options.IsVisible &&
                dialog.StateLabel.Text == job.Label && dialog.Target.Text == DownloadPaths.PreviewPath(job) &&
                dialog.Info.Text.Contains("29.02.2024") && dialog.Info.Text.Contains("8:12"),
                "Preview read-only card for " + job.State);
        });
    }
}
