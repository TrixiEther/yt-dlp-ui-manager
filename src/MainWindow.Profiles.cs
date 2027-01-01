using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class MainWindow
{
    sealed record ProfileOption(DownloadProfile Profile, string Caption, bool Inherited = false)
    {
        public override string ToString() => Caption;
    }

    ProfileScope Scope => new(SelectedSource?.Id ?? "", currentPlaylist?.Id ?? "");
    DownloadProfile? oneTimeProfile;
    bool updatingProfiles;
    DownloadProfile? ActiveProfile => (ProfilePicker.SelectedItem as ProfileOption)?.Profile;

    void LoadProfiles(DownloadProfile? once = null)
    {
        updatingProfiles = true;
        try
        {
            var scope = Scope;
            var saved = store.Profiles(scope);
            oneTimeProfile = once;
            List<ProfileOption> options = [];
            if (once != null) options.Add(new(once, "Один раз · " + once.Name));
            if (saved.Inherited is { } inherited)
            {
                string parent = scope.PlaylistId == "" || SelectedSource is PlaylistSource ? "Общий" : "Как у канала";
                options.Add(new(inherited, parent + " · " + inherited.Name, true));
            }
            options.AddRange(saved.Items.Select(p => new ProfileOption(p, p.Name)));
            ProfileScopeLabel.Text = scope.Label;
            ProfilePicker.ItemsSource = options;
            ProfilePicker.SelectedIndex = once != null || saved.Selected == null ? 0
                : options.FindIndex(o => !o.Inherited && o.Profile.Id == saved.Selected.Id);
            ProfileSummary.Text = ActiveProfile?.Description;
            UpdateDownloadAction();
            ProfilePicker.ToolTip = ProfilePicker.SelectedItem + Environment.NewLine + ProfileSummary.Text + Environment.NewLine +
                (scope.IsGlobal ? "Используется везде, где не задан свой профиль." : "Выбор сохраняется для этого списка.");
        }
        finally { updatingProfiles = false; }
    }

    void Profile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updatingProfiles || !storageReady || ProfilePicker.SelectedItem is not ProfileOption choice) return;
        try
        {
            store.SetProfile(Scope, choice.Inherited ? null : choice.Profile.Id);
            LoadProfiles();
            SetStatus($"{Scope.Label} — {choice.Profile.Name}. {choice.Profile.Description}");
        }
        catch (Exception ex) { SetStatus("Не удалось выбрать профиль. " + ex.Message, true); }
    }

    void EditProfile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var profile = ActiveProfile;
            if (profile == null) return;
            var selected = Videos.SelectedItems.Cast<Video>().Where(v => v.CanDownload).Select(v => v.Id).ToHashSet();
            var first = videos.FirstOrDefault(v => selected.Contains(v.Id) &&
                (!byVideo.TryGetValue(v.Id, out var job) || job.Retryable));
            DownloadJob? preview = null;
            string note = "Для просмотра команды выберите в каталоге видео, доступное для скачивания.";
            if (first != null)
            {
                try
                {
                    preview = store.PreviewJob(first, Folder.Text, SelectedSource, currentPlaylist);
                    note = selected.Count == 1 ? first.Title : "Первое доступное видео в подборке · " + first.Title;
                }
                catch (ArgumentException ex) { note = ex.Message; }
            }
            var editor = new ProfileWindow(store, Scope, profile, preview, note, theme.Choice, proxies.Saved?.Enabled != false) { Owner = this };
            if (editor.ShowDialog() != true) return;
            LoadProfiles(editor.Once);
            SetStatus(editor.Once != null ? "Разовые настройки действуют до добавления в очередь или смены списка."
                : $"{Scope.Label} — {ActiveProfile?.Name}.");
        }
        catch (Exception ex) { SetStatus("Не удалось настроить профиль. " + ex.Message, true); }
    }
}
