using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace YtDlpManager;

public partial class ProxyWindow : Window
{
    readonly ProxyStore store;
    readonly CancellationTokenSource closing = new();
    ProxySettings? saved;

    internal ProxyWindow(ProxyStore store, Appearance theme)
    {
        this.store = store;
        InitializeComponent();
        new WindowTheme(this).Apply(theme);
        MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        UseProxy.Click += Changed;
        Authenticate.Click += Changed;
        Kind.SelectionChanged += Changed;
        Host.TextChanged += Changed;
        Port.TextChanged += Changed;
        Login.TextChanged += Changed;
        Secret.PasswordChanged += Changed;
        Closed += (_, _) => { closing.Cancel(); closing.Dispose(); Secret.Clear(); };
        LoadFields(store.Saved);
    }

    void LoadFields(ProxySettings? settings)
    {
        saved = settings;
        var current = settings ?? ProxySettings.Off;
        UseProxy.IsChecked = settings?.Enabled ?? true;
        Kind.SelectedIndex = (int)current.Kind;
        Host.Text = current.Host;
        Port.Text = current.Port.ToString(CultureInfo.InvariantCulture);
        Authenticate.IsChecked = current.Username.Length > 0;
        Login.Text = current.Username;
        Secret.Clear();
        Changed(this, new RoutedEventArgs());
        if (settings == null) Message(Failures.Describe(Problem.ProxySettings), true);
    }

    void Message(string message, bool error = false)
    {
        Notice.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
        Notice.Text = message;
    }

    void Changed(object sender, RoutedEventArgs e)
    {
        Test.IsEnabled = UseProxy.IsChecked == true;
        PasswordLabel.Text = "Пароль";
        if (!Test.IsEnabled)
            Message("После сохранения новые запросы будут использовать обычные настройки сети. Уже начатые загрузки не изменятся.");
        else if (Authenticate.IsChecked == true && saved?.Password.Length > 0 && Secret.Password.Length == 0)
        {
            PasswordLabel.Text = "Пароль сохранён";
            Message("Оставьте поле пустым, чтобы сохранить пароль. При смене сервера, порта, типа или логина введите пароль заново.");
        }
        else
            Message("Изменения применятся к следующим запросам. Данные подключения защищены Windows для текущего пользователя.");
    }

    void Reset_Click(object sender, RoutedEventArgs e)
    {
        LoadFields(ProxySettings.Off);
        Message("Нажмите «Сохранить», чтобы отключить прокси и удалить данные подключения.");
    }

    ProxySettings Draft()
    {
        if (UseProxy.IsChecked != true) return (saved ?? ProxySettings.Off) with { Enabled = false };
        if (!int.TryParse(Port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            throw new ArgumentException("Введите порт от 1 до 65535.");
        var endpoint = new ProxySettings(true, (ProxyKind)Kind.SelectedIndex, Host.Text, port).Validate();
        if (Authenticate.IsChecked != true) return endpoint;
        string username = Login.Text;
        string password = Secret.Password;
        if (password.Length == 0 && saved != null && saved.Kind == endpoint.Kind && saved.Host == endpoint.Host &&
            saved.Port == endpoint.Port && saved.Username == username)
            password = saved.Password;
        if (string.IsNullOrWhiteSpace(username) || password.Length == 0)
            throw new ArgumentException("Введите логин и пароль для этого сервера.");
        return (endpoint with { Username = username, Password = password }).Validate();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            store.Save(Draft());
            DialogResult = true;
        }
        catch (ArgumentException ex) { Message(ex.Message, true); }
        catch (Exception) { Message("Не удалось сохранить параметры прокси. Проверьте права на запись.", true); }
    }

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        ProxySettings settings;
        try { settings = Draft(); }
        catch (ArgumentException ex) { Message(ex.Message, true); return; }
        if (!settings.Enabled) return;
        Editor.IsEnabled = Test.IsEnabled = SaveProxy.IsEnabled = Reset.IsEnabled = false;
        Message("Проверяем доступ к YouTube через прокси…");
        try
        {
            using var client = settings.CreateClient();
            using var response = await client.GetAsync("https://www.youtube.com/generate_204",
                HttpCompletionOption.ResponseHeadersRead, closing.Token);
            if (response.StatusCode == HttpStatusCode.NoContent)
                Message("YouTube доступен через прокси. Чтобы применить настройки, нажмите «Сохранить».");
            else
                Message("YouTube не подтвердил доступ через прокси. Проверьте параметры подключения.", true);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or NotSupportedException)
        {
            if (IsVisible) Message(Failures.Describe(Problem.ProxyConnection), true);
        }
        finally
        {
            if (IsVisible) Editor.IsEnabled = Test.IsEnabled = SaveProxy.IsEnabled = Reset.IsEnabled = true;
        }
    }
}
