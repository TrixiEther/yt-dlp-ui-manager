using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using YtDlpManager;

static partial class Program
{
    static void CheckBatchStore(string root)
    {
        var lines = BatchLine.Parse("  @example \r\n\r--exec\nyoutu.be/Single_0001?list=PLdirect\u2028  ");
        var mixed = lines.Last();
        Check(lines.Count == 3 && lines[0].Target?.Kind == LinkKind.Channel && lines[1].Number == 3 &&
            !lines[1].Valid && !lines[1].Selected && mixed.Mixed && mixed.Target == null,
            "Batch line numbers, whitespace, invalid input and ambiguous link");
        mixed.Choice = 2;
        Check(mixed.Target?.Url == YouTube.PlaylistUrl("PLdirect"), "Batch explicit playlist choice");
        mixed.Choice = 1;
        Check(mixed.Target is { Playlist: null, Kind: LinkKind.Video }, "Batch explicit video drops the list");

        var dir = Path.Combine(root, "batch-store");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        var profile = DownloadProfile.Defaults[1];
        var first = new SingleVideo(new("Single_0001", "Лёд", null, null, null, null));
        var second = new SingleVideo(first.Video with { Id = "single_0001" });
        var live = new SingleVideo(first.Video with { Id = "Single_0002", LiveStatus = "is_live" });
        Reject<ArgumentException>(() => db.EnqueueBatch([first], dir, profile with { Flags = "--exec test" }),
            "Batch enforces profile restrictions");
        var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            db.EnqueueBatch([first, second, first, live], dir, profile))).ToArray();
        Task.WaitAll(attempts);
        Check(attempts.Sum(t => t.Result) == 2 && db.Jobs().Count == 2 &&
            db.Jobs().All(j => j.Profile == profile && j.Root == dir), "Batch concurrent confirmation and case-sensitive IDs");
        var running = db.TakeNext()!;
        Check(db.BatchHistory()[running.VideoId] == "В очереди", "Batch running download is protected");
        db.Finish(running, DownloadState.Failed);
        var completed = db.TakeNext()!;
        string path = Path.Combine(dir, "Лёд.mp4");
        File.WriteAllText(path, "fixture");
        db.Finish(completed, DownloadState.Completed, path);
        var history = db.BatchHistory();
        Check(history[completed.VideoId] == "Скачано" && history[running.VideoId].Contains("истории") &&
            db.EnqueueBatch([first, second], dir, profile) == 0, "Batch skips history, including manual retries");
    }

    static async Task CheckBatchWindow(string root)
    {
        var dir = Path.Combine(root, "batch-ui");
        var db = new CatalogStore(dir);
        db.Initialize([]);
        db.Paused = true;
        string config = Path.Combine(dir, "settings.json");
        var initial = Path.Combine(Path.GetPathRoot(root)!, "Видео");
        new Preferences(null, null, initial, Appearance.Original, false).Save(config);
        var ui = new MainWindow(config) { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        static async Task Until(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            while (!ready()) await Task.Delay(25, timeout.Token);
        }
        async Task<BatchWindow> PasteList(string text)
        {
            var data = new DataObject(DataFormats.UnicodeText, text);
            var paste = new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText);
            ui.ChannelInput.SelectAll();
            ui.ChannelInput.RaiseEvent(paste);
            Check(paste.CommandCancelled, "Batch paste intercepts all lines before single-line truncation");
            await Until(() => ui.OwnedWindows.OfType<BatchWindow>().Any(w => w.Action.IsEnabled));
            var dialog = ui.OwnedWindows.OfType<BatchWindow>().Single();
            dialog.UpdateLayout();
            return dialog;
        }
        try
        {
            ui.Show();
            await WaitForIdle(ui);
            var dialog = await PasteList("youtu.be/Single_0007\nyoutu.be/Single_0004\nyoutu.be/Single_0001");
            Click(dialog.Action);
            await Until(() => dialog.Summary.Text.Contains("строку 2"));
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            dialog.RaiseEvent(escape);
            await Until(() => dialog.Settings.IsVisible);
            Check(escape.Handled && dialog.Heading.Text.Contains("остановлена") && dialog.Summary.Text.EndsWith("1")
                && dialog.Entries.Items.Cast<BatchRow>().Count(r => r.Status.Contains("отменена")) == 2
                && db.Jobs().Count == 0, "Batch Escape cancels the active process, retains completed rows and skips the rest");
            Click(dialog.Edit);
            Check(dialog.Links.Text.Contains("Single_0004") && dialog.Entries.Items.Count == 3, "Batch back to original input");
            dialog.Close();

            ui.ChannelInput.Text = "@example";
            dialog = await PasteList("""
                youtube.com/playlist?list=PLdirect
                youtu.be/Single_0001?list=PLoverlap
                youtube.com/shorts/Single_0001
                youtube.com/playlist?list=PLoverlap
                not a link
                youtu.be/Single_0003
                youtube.com/channel/UC0000000000000000000002
                youtu.be/Single_0004
                """);
            ListBoxItem Container(int index)
            {
                dialog.Entries.ScrollIntoView(dialog.Entries.Items[index]);
                dialog.UpdateLayout();
                return (ListBoxItem)dialog.Entries.ItemContainerGenerator.ContainerFromIndex(index);
            }
            Check(dialog.Entries.Items.Count == 8 && ui.ChannelInput.Text == "" && !ui.ScanOnAdd.IsVisible &&
                  !ui.AddButton.IsEnabled && db.Jobs().Count == 0,
                "Batch paste has no implicit single-link action or writes");
            Click(dialog.Action);
            Check(dialog.Warning.Text.Contains("Строка 2") && !dialog.Busy.IsVisible, "Batch requires a mixed link choice");
            Child<ComboBox>(Container(1))!.SelectedIndex = 1;
            Child<CheckBox>(Container(7))!.IsChecked = false;
            Check(!dialog.Warning.IsVisible && dialog.Totals.Text.Contains('1'), "Batch correction clears the choice warning");
            Snapshot(dialog, root, "batch-input");
            Click(dialog.Action);
            await Until(() => dialog.Settings.IsVisible);
            var rows = dialog.Entries.Items.Cast<BatchRow>().ToList();
            Check(dialog.Totals.Text == "Ошибок — 2   ·   Повторов — 3", "Batch summary includes errors below the fold");
            Check(rows.Count(r => r.Selected) == 1 && rows.Single(r => r.Selected).Number == 2 &&
                  rows.Count(r => r.Available) == 5 && rows.Count(r => r.Status.Contains("Повтор")) == 3 &&
                  rows.Any(r => r.Number == 5 && r.Error) && rows.Any(r => r.Number == 6 && r.Error && r.Status.Contains("временно")) &&
                  rows.Any(r => r.Number == 7 && r.Available && !r.Selected) && rows.Last().Status == "Исключено" &&
                  rows.Any(r => r.Status.Contains("Запланировано") && !r.Available) && db.Jobs().Count == 0,
                  "Batch partial success after network failure, two overlapping playlists, Shorts, channel, premiere and exclusions");
            Check(dialog.Action.IsEnabled && dialog.RootFolder.Text == initial && dialog.SelectedProfile == DownloadProfile.Best,
                  "Batch shows profile and root before confirmation");
            Click(FindButton(Container(0), "All")!);
            Check(dialog.Summary.Text.EndsWith("3"), "Batch explicit group selection updates job count");
            var toggle = Child<CheckBox>(Container(1))!;
            Check(toggle.IsChecked == true, "Batch group selection checks the individual controls");
            toggle.IsChecked = false;
            Click(toggle);
            Check(dialog.Summary.Text.EndsWith("2"), "Batch excludes a single video from the group");
            foreach (var theme in Enum.GetValues<Appearance>())
            {
                new WindowTheme(dialog).Apply(theme);
                dialog.UpdateLayout();
                Check(dialog.Action.IsVisible && dialog.Entries.ActualHeight > 90, "Batch preview " + theme);
            }
            Snapshot(dialog, root, "batch-selection");
            ((FrameworkElement)dialog.Content).LayoutTransform = new ScaleTransform(1.5, 1.5);
            dialog.UpdateLayout();
            Check(dialog.Entries.ActualHeight > 65 && dialog.RootFolder.ActualWidth > 60 && dialog.Action.ActualWidth >= 118,
                "Batch options, job count and list at 150% scaling");
            Snapshot(dialog, root, "batch-zoom");
            dialog.RootFolder.Text = "relative";
            Check(!dialog.Action.IsEnabled, "Batch invalid folder blocks confirmation");
            string target = Path.Combine(dir, "output");
            dialog.RootFolder.Text = target;
            dialog.Profiles.SelectedIndex = 1;
            var chosen = rows.Where(r => r.Selected).Select(r => r.Item!).ToArray();
            db.Enqueue([chosen.Single(i => i.Playlist == null).Video], initial, null, null);
            Click(dialog.Action);
            Click(dialog.Action);
            await Until(() => !dialog.IsVisible && ui.Transfers.IsVisible);
            var stored = db.Jobs();
            Check(stored.Count == 2 && dialog.Added == 1 && dialog.Skipped == 1 &&
                  stored[0].Playlist == "Путешествие к звёздам" && stored[0].Profile == DownloadProfile.Defaults[1] &&
                  stored[0].Folder == Path.Combine(target, "Мир науки", "Путешествие к звёздам") &&
                  db.EnqueueBatch(chosen, target, dialog.SelectedProfile) == 0,
                  "Batch concurrent enqueue, double click, profile, playlist destination and repeat confirmation");
            Check(ui.Folder.Text == initial && db.Channels().Count == 0 && db.Watches().Count == 0 &&
                  db.Playlists(null).Count == 0 && db.Paused, "Batch leaves catalog, subscriptions, defaults and pause untouched");
            ui.ChannelInput.Text = "youtu.be/Single_0001";
            var open = ui.Dispatcher.InvokeAsync(() => Click(ui.BatchButton));
            await Until(() => ui.OwnedWindows.OfType<BatchWindow>().Any(w => w.Action.IsEnabled));
            dialog = ui.OwnedWindows.OfType<BatchWindow>().Single();
            Check(dialog.Links.Text == ui.ChannelInput.Text, "Batch button preserves the current link");
            dialog.Links.AppendText("\nyoutube.com/playlist?list=PLdirect");
            await Until(() => dialog.Action.IsEnabled && dialog.Entries.Items.Count == 2);
            Click(dialog.Action);
            await Until(() => dialog.Settings.IsVisible);
            Check(!dialog.Action.IsEnabled && dialog.Entries.Items.Cast<BatchRow>().Count(r => r.Status.Contains("В очереди")) == 2,
                "Batch repeated direct link and playlist member already queued");
            var selectable = Container(2);
            var space = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Space)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            selectable.RaiseEvent(space);
            Check(space.Handled && dialog.Action.IsEnabled && Child<CheckBox>(selectable)!.IsChecked == true,
                "Batch keyboard selection enables confirmation");
            dialog.Close();
            await open;
            Check(db.Jobs().Count == 2, "Batch closing a checked list makes no changes");
        }
        finally
        {
            foreach (var open in ui.OwnedWindows.OfType<BatchWindow>().ToArray()) open.Close();
            ui.Close();
        }
    }
}
