using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace JDriveCompare.Core.Net;

/// <summary>Errore dovuto alla rete (assente, DNS, timeout): l'operazione si può ripetere.</summary>
public sealed class NetworkException(string message, Exception? inner = null) : Exception(message, inner);

public interface INetworkProbe
{
    Task<bool> IsOnlineAsync(CancellationToken ct);
}

/// <summary>Controlla la rete risolvendo i nomi dei servizi cloud (funziona su Windows e Android).</summary>
public sealed class DnsNetworkProbe : INetworkProbe
{
    private static readonly string[] Hosts = ["graph.microsoft.com", "www.googleapis.com", "login.microsoftonline.com"];

    public async Task<bool> IsOnlineAsync(CancellationToken ct)
    {
        try { if (!NetworkInterface.GetIsNetworkAvailable()) return false; } catch (Exception) { }
        foreach (var h in Hosts)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                var a = await Dns.GetHostAddressesAsync(h, cts.Token);
                if (a.Length > 0) return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException) { }
        }
        return false;
    }
}

public enum ConnectionState { Online, Offline, Retrying }

/// <summary>
/// Gestione delle connessioni: se un'operazione fallisce per la rete, aspetta che la rete torni
/// e la ripete, invece di far fallire tutta l'analisi.
/// </summary>
public sealed class ConnectionManager(INetworkProbe probe)
{
    private TaskCompletionSource _retryNow = NewTcs();

    public ConnectionState State { get; private set; } = ConnectionState.Online;
    public DateTimeOffset? OfflineSince { get; private set; }
    public string? LastError { get; private set; }
    public int Attempt { get; private set; }
    /// <summary>Tempo massimo di attesa del ritorno della rete prima di arrendersi.</summary>
    public TimeSpan MaxOffline { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public int MaxAttempts { get; set; } = 8;

    public event Action? Changed;

    private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Riprova subito senza aspettare il prossimo controllo (pulsante "Riprova ora").</summary>
    public void RetryNow() => _retryNow.TrySetResult();

    private void Set(ConnectionState s, string? err = null)
    {
        State = s;
        if (err != null) LastError = err;
        if (s == ConnectionState.Online) { OfflineSince = null; Attempt = 0; }
        else OfflineSince ??= DateTimeOffset.Now;
        Changed?.Invoke();
    }

    public static bool IsNetworkError(Exception ex) => ex switch
    {
        NetworkException => true,
        HttpRequestException h => h.StatusCode == null || (int)h.StatusCode! >= 500,
        SocketException or IOException => true,
        TaskCanceledException t => t.InnerException is TimeoutException,
        AggregateException a => a.InnerExceptions.Any(IsNetworkError),
        _ => ex.InnerException != null && IsNetworkError(ex.InnerException),
    };

    /// <summary>Riconosce gli errori di rete nei messaggi di rclone.</summary>
    public static bool IsNetworkErrorText(string text)
    {
        string[] marks =
        [
            "no such host", "dial tcp", "i/o timeout", "connection reset", "connection refused",
            "network is unreachable", "TLS handshake timeout", "context deadline exceeded",
            "unexpected EOF", "broken pipe", "wsarecv", "wsasend", "forcibly closed",
            "Client.Timeout", "temporary failure in name resolution", "host is down",
        ];
        return marks.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Esegue op; sugli errori di rete aspetta la rete e ripete.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> op, string what, IProgress<string>? progress, CancellationToken ct)
    {
        for (Attempt = 1; ; Attempt++)
        {
            try
            {
                var r = await op(ct);
                if (State != ConnectionState.Online) { Set(ConnectionState.Online); progress?.Report("Connessione ripristinata."); }
                return r;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsNetworkError(ex) && Attempt < MaxAttempts)
            {
                Set(ConnectionState.Offline, ex.Message);
                progress?.Report($"Problema di rete durante {what}: aspetto che la connessione torni e riprovo (tentativo {Attempt + 1} di {MaxAttempts}).");
                await WaitForNetworkAsync(ct);
                Set(ConnectionState.Retrying);
            }
        }
    }

    public Task RunAsync(Func<CancellationToken, Task> op, string what, IProgress<string>? progress, CancellationToken ct) =>
        RunAsync(async c => { await op(c); return true; }, what, progress, ct);

    public async Task WaitForNetworkAsync(CancellationToken ct)
    {
        var start = DateTimeOffset.Now;
        // piccola pausa: dopo un errore la rete può tornare da sola in pochi secondi
        await Delay(TimeSpan.FromSeconds(3), ct);
        while (!await probe.IsOnlineAsync(ct))
        {
            if (DateTimeOffset.Now - start > MaxOffline)
                throw new NetworkException($"Connessione assente da più di {MaxOffline.TotalMinutes:0} minuti. Riprova quando la rete è tornata.");
            Changed?.Invoke();
            await Delay(PollInterval, ct);
        }
    }

    private async Task Delay(TimeSpan t, CancellationToken ct)
    {
        _retryNow = NewTcs();
        await Task.WhenAny(Task.Delay(t, ct), _retryNow.Task);
        ct.ThrowIfCancellationRequested();
    }
}
