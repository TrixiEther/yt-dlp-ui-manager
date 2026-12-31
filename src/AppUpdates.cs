namespace YtDlpManager;

internal sealed record UpdateOptions(bool Background = true, bool Automatic = false);

// The UI dispatcher owns transitions. Network, staging and hashing run on worker threads.
internal sealed class AppUpdates(ReleaseClient client, PackageKind kind, UpdateOptions options, string? cache = null)
{
    internal PackageKind Kind => kind;
    internal UpdateOptions Options { get; private set; } = options;
    internal AppRelease? Available { get; private set; }
    internal PackageProof? Pending { get; private set; }
    internal bool Busy => request != null;
    internal bool Error { get; private set; }
    internal int? Percent { get; private set; }
    internal string Status { get; private set; } = "Проверка ещё не выполнялась.";
    internal event Action? Changed;
    internal event Action<string>? Notify;
    CancellationTokenSource? request;
    DateTimeOffset next;
    bool stopped, automatic;
    Version? announced;

    internal void Configure(UpdateOptions value)
    {
        Options = value with { Automatic = value.Background && value.Automatic };
        if (automatic && !Options.Automatic) Later();
        else Changed?.Invoke();
    }

    internal void RestartResult(bool success)
    {
        next = DateTimeOffset.UtcNow.AddHours(12);
        Report(success ? $"Установлена версия {AppRelease.Current}." :
            "Установить обновление не удалось. Проверьте обновления и повторите попытку.", !success);
        Notify?.Invoke(Status);
    }

    internal Task CheckIfDue(DateTimeOffset now)
    {
        if (stopped || !Options.Background || now < next || Busy || Pending != null) return Task.CompletedTask;
        next = now.AddHours(12);
        return CheckAsync(false);
    }

    internal async Task CheckAsync(bool manual)
    {
        if (stopped || Busy || Pending != null) return;
        using var check = request = new();
        Report("Проверяем стабильные выпуски на GitHub…");
        try
        {
            var result = await Task.Run(() => client.CheckAsync(kind, check.Token));
            if (check.IsCancellationRequested || stopped || (!manual && !Options.Background)) return;
            Available = result;
        }
        catch (Exception ex)
        {
            if (!check.IsCancellationRequested) Failure(ex);
            return;
        }
        finally
        {
            request = null;
            Changed?.Invoke();
        }
        if (Available == null) { Report("Установлена актуальная версия."); return; }
        Report(!Available.Signed ? "У выпуска нет подписанного списка файлов. Установка заблокирована."
            : Available.Size is <= 0 or > AppRelease.MaxPackage ? "Подходящий пакет недоступен."
            : "Доступно обновление. Перед установкой проверим подпись и контрольную сумму.",
            !Available.Signed || Available.Size is <= 0 or > AppRelease.MaxPackage);
        if (!manual && Options is { Background: true, Automatic: true } && !Error)
            await DownloadAsync(true);
        else if (!manual && announced != Available.Version)
        {
            announced = Available.Version;
            Notify?.Invoke($"Доступна версия {Available.Version}. Нажмите, чтобы увидеть изменения.");
        }
    }

    internal async Task DownloadAsync(bool unattended = false)
    {
        if (stopped || Busy || Pending != null || Available is not { Signed: true, Size: > 0 and <= AppRelease.MaxPackage } release ||
            unattended && !Options.Automatic) return;
        automatic = unattended;
        using var download = request = new();
        Percent = 0;
        Report("Проверяем подпись издателя…");
        var progress = new Progress<int>(value =>
        {
            if (request != download || download.IsCancellationRequested || stopped) return;
            Percent = value;
            Report(value == 100 ? "Проверяем SHA-256…" : $"Загрузка обновления — {value}%");
        });
        try
        {
            var proof = await Task.Run(() => client.DownloadAsync(release,
                UpdateInstall.CreateStage(cache), progress, download.Token));
            if (download.IsCancellationRequested || stopped) { UpdateInstall.Clean(proof.Directory); return; }
            Pending = proof;
            Report("Пакет проверен. Приложение перезапустится после завершения текущей загрузки.");
        }
        catch (Exception ex)
        {
            if (!download.IsCancellationRequested) Failure(ex);
        }
        finally
        {
            request = null;
            Percent = null;
            Changed?.Invoke();
        }
    }

    internal void Later()
    {
        request?.Cancel();
        next = DateTimeOffset.UtcNow.AddHours(12);
        Discard();
        if (Error) Changed?.Invoke();
        else Report("Обновление отложено. Можно вернуться к нему в настройках.");
    }

    internal void Stop(bool handedOff)
    {
        stopped = true;
        request?.Cancel();
        if (!handedOff) Discard();
    }

    void Discard()
    {
        if (Pending != null) UpdateInstall.Clean(Pending.Directory);
        Pending = null;
        automatic = false;
    }

    internal void Failure(Exception ex)
    {
        if (stopped) return;
        bool alert = automatic || Pending != null;
        Discard();
        Report(ex switch
        {
            UpdateException or EngineException => ex.Message,
            OperationCanceledException => "Время ожидания истекло. Повторите попытку.",
            System.Net.Http.HttpRequestException => "GitHub недоступен. Проверьте сеть и прокси, затем повторите попытку.",
            _ => "Не удалось обновить приложение. Проверьте соединение и доступ к папке, затем повторите попытку."
        }, true);
        if (alert) Notify?.Invoke(Status);
    }

    void Report(string text, bool error = false)
    {
        Status = text;
        Error = error;
        if (!stopped) Changed?.Invoke();
    }
}
