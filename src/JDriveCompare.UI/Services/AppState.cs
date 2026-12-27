using JDriveCompare.Core;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.UI.Services;

public enum JobKind { Cerca, Confronta, Doppioni }

public enum JobPhase { Idle, Listing, AwaitingConfirm, Verifying, Deleting, Done, Failed, Cancelled }

/// <summary>Stato condiviso dell'app: analisi in corso e ultimo risultato.</summary>
public sealed class AppState
{
    private CompareEngine _engine;
    private CancellationTokenSource? _cts;
    private readonly string _cacheDir;

    public AppState(SettingsStore settings, ConnectionManager net, IPlatform platform)
    {
        Settings = settings;
        Net = net;
        _cacheDir = Path.Combine(platform.DataDir, "elenchi");
        _engine = new CompareEngine(net, _cacheDir);
        // lo stato della rete compare subito nell'interfaccia
        net.Changed += Notify;
    }

    public SettingsStore Settings { get; }
    public ConnectionManager Net { get; }

    /// <summary>Elimina gli elenchi salvati su disco.</summary>
    public void ClearListingCache() => new ListingCache(_cacheDir).Clear();
    public JobPhase Phase { get; private set; } = JobPhase.Idle;
    public JobKind Kind { get; private set; }
    public List<string> Log { get; } = [];
    public HashProgress? HashProgress { get; private set; }
    public string? Error { get; private set; }
    public AnalysisResult? Result { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>Aggiornamento trovato dal controllo automatico (solo Android).</summary>
    public JDriveCompare.Core.Update.UpdateManifest? AvailableUpdate { get; private set; }
    private bool _updateLoopStarted;

    /// <summary>Controlla gli aggiornamenti qualche secondo dopo l'avvio e poi ogni 3 ore.</summary>
    public void StartUpdateLoop(IPlatform platform)
    {
        if (_updateLoopStarted || platform.Updates == null) return;
        _updateLoopStarted = true;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(6));
            while (true)
            {
                try
                {
                    var r = await platform.Updates.CheckAsync(platform.AppBuild, default);
                    if (r.Status == JDriveCompare.Core.Update.UpdateCheckStatus.Available) { AvailableUpdate = r.Manifest; Notify(); }
                }
                catch (Exception) { }
                await Task.Delay(TimeSpan.FromHours(3));
            }
        });
    }

    /// <summary>Analisi salvata da ripetere: la pagina Analisi la prende e la avvia.</summary>
    public SavedJob? Repeat { get; set; }

    public bool IsBusy => Phase is JobPhase.Listing or JobPhase.Verifying or JobPhase.Deleting;
    public event Action? Changed;

    private void Notify() => Changed?.Invoke();

    /// <summary>L'ultima analisi è fallita: al prossimo avvio conviene riusare gli elenchi già letti.</summary>
    public bool LastFailed => Phase == JobPhase.Failed;

    private void AddLog(string s)
    {
        lock (Log)
        {
            Log.Add($"{DateTime.Now:HH:mm:ss}  {s}");
            if (Log.Count > 300) Log.RemoveAt(0);
        }
        Notify();
    }

    public async Task StartAsync(JobKind kind, Location a, Location? b, AnalysisOptions o, IReadOnlyList<string>? notes = null)
    {
        if (IsBusy) return;
        _cts = new CancellationTokenSource();
        _engine = new CompareEngine(Net, _cacheDir);
        Kind = kind;
        Phase = JobPhase.Listing;
        Log.Clear();
        Error = null;
        HashProgress = null;
        Result = null;
        StartedAt = DateTimeOffset.Now;
        Notify();
        var progress = new Progress<string>(AddLog);
        try
        {
            Settings.Current.AddRecent(a.Display);
            if (b != null) Settings.Current.AddRecent(b.Display);
            try { Settings.Save(); } catch (IOException) { }
            Result = kind switch
            {
                JobKind.Cerca => await Task.Run(() => _engine.SearchAsync(a, b!, o, progress, _cts.Token)),
                JobKind.Confronta => await Task.Run(() => _engine.CompareAsync(a, b!, o, progress, _cts.Token)),
                _ => await Task.Run(() => _engine.DuplicatesAsync(a, o, progress, _cts.Token)),
            };
            foreach (var w in notes ?? []) Result.Notes.Add(w);
            foreach (var w in _engine.Warnings) Result.Notes.Add(w);
            if (Result.PendingVerify != null)
            {
                Phase = JobPhase.AwaitingConfirm;
                AddLog($"Per verificare il contenuto servono {Format.Count(Result.PendingVerify.Files)} file ({Format.Bytes(Result.PendingVerify.Bytes)}).");
            }
            else
            {
                Phase = JobPhase.Done;
                AddLog("Analisi completata.");
            }
        }
        catch (OperationCanceledException) { Phase = JobPhase.Cancelled; AddLog("Analisi annullata."); }
        catch (Exception ex) { Phase = JobPhase.Failed; Error = ex.Message; AddLog("Errore: " + ex.Message); }
        Notify();
    }

    public async Task VerifyAsync()
    {
        if (IsBusy || Result?.PendingVerify == null) return;
        _cts = new CancellationTokenSource();
        Phase = JobPhase.Verifying;
        AddLog($"Verifica hash {Result.PendingVerify.HashType} in corso…");
        long lastTick = 0;
        var hp = new Progress<HashProgress>(p =>
        {
            HashProgress = p;
            // al massimo 4 aggiornamenti al secondo dell'interfaccia
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastTick) < 250) return;
            Interlocked.Exchange(ref lastTick, now);
            Notify();
        });
        try
        {
            var r = Result;
            await Task.Run(() => r switch
            {
                SearchResult s => _engine.VerifySearchAsync(s, hp, _cts.Token),
                CompareResult c => _engine.VerifyCompareAsync(c, hp, _cts.Token),
                DuplicatesResult d => _engine.VerifyDuplicatesAsync(d, hp, _cts.Token),
                _ => Task.CompletedTask,
            });
            Phase = JobPhase.Done;
            AddLog("Verifica completata.");
        }
        catch (OperationCanceledException)
        {
            // il risultato senza verifica resta consultabile
            Result.PendingVerify = null;
            Phase = JobPhase.Done;
            Result.Notes.Add("Verifica hash interrotta: alcuni file sono confrontati solo per nome, dimensione e data.");
            AddLog("Verifica annullata.");
        }
        catch (Exception ex) { Phase = JobPhase.Failed; Error = ex.Message; AddLog("Errore: " + ex.Message); }
        Notify();
    }

    public DeleteOutcome? LastDelete { get; private set; }

    /// <summary>Cancella dalla sorgente i file scelti, dopo la conferma e un nuovo controllo.</summary>
    public async Task DeleteAsync(IReadOnlyCollection<MatchRow> rows)
    {
        if (IsBusy || Result is not SearchResult r) return;
        _cts = new CancellationTokenSource();
        Phase = JobPhase.Deleting;
        (Error, HashProgress, LastDelete) = (null, null, null);
        Notify();
        try
        {
            var hp = new Progress<HashProgress>(p => { HashProgress = p; Notify(); });
            LastDelete = await Task.Run(() => SafeDelete.RunAsync(r, rows, Net, new Progress<string>(AddLog), hp, WriteDeleteLog, _cts.Token));
            AddLog($"Cancellati {LastDelete.Deleted.Count} file.");
        }
        catch (OperationCanceledException) { Error = "Annullato prima di cancellare: nessun file toccato."; }
        catch (Exception ex) { Error = "Cancellazione non completata: " + ex.Message + " Ripeti l'analisi per vedere quali file restano."; AddLog(Error); }
        Phase = JobPhase.Done;
        Notify();
    }

    public string DeleteLogDir => Path.Combine(Path.GetDirectoryName(_cacheDir)!, "cancellazioni");

    // registro scritto prima di cancellare: senza registro non si cancella
    private void WriteDeleteLog(IReadOnlyList<MatchRow> rows)
    {
        var r = (SearchResult)Result!;
        Directory.CreateDirectory(DeleteLogDir);
        File.WriteAllLines(Path.Combine(DeleteLogDir, $"{DateTime.Now:yyyyMMdd_HHmmss}.csv"),
            rows.Select(x => $"\"{r.Source.Display}/{x.Source.Path}\";{x.Source.Size};\"{r.Destination.Display}/{x.Match!.Path}\"").Prepend("cancellato;byte;copia"),
            new System.Text.UTF8Encoding(true));
    }

    public void SkipVerify()
    {
        if (Result == null) return;
        Result.PendingVerify = null;
        Result.Notes.Add("Verifica hash saltata: i risultati si basano su nome, dimensione e data.");
        Phase = JobPhase.Done;
        AddLog("Verifica saltata.");
        Notify();
    }

    public void Cancel() => _cts?.Cancel();

    public void Reset()
    {
        if (IsBusy) return;
        Phase = JobPhase.Idle;
        Notify();
    }
}
