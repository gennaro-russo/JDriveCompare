using JDriveCompare.Core;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.UI.Services;

public enum JobKind { Cerca, Confronta, Doppioni }

public enum JobPhase { Idle, Listing, AwaitingConfirm, Verifying, Deleting, Transferring, Organizing, Guided, Done, Failed, Cancelled }

/// <summary>Stato condiviso dell'app: analisi in corso e ultimo risultato.</summary>
public sealed class AppState
{
    private CompareEngine _engine;
    private CancellationTokenSource? _cts;
    private readonly string _cacheDir, _data;
    private readonly IPlatform _platform;
    private readonly VerdictStore _verdicts;
    public ResultStore Store { get; }

    // ---------------------------------------------------------------- risultati salvati

    private void Persist()
    {
        if (Result is not { } r) return;
        try { Store.Save(r); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AddLog("Risultato non salvato su disco: " + ex.Message); }
    }

    public async Task OpenSavedAsync(string id)
    {
        if (IsBusy) return;
        (Error, LastDelete, LastTransfer) = (null, null, null);
        try
        {
            List<SourceOption> src = [];
            try { src = (await _platform.GetSourcesAsync(default)).ToList(); } catch (Exception) { /* si può comunque leggere */ }
            // il telefono può cambiare identificativo USB: vale anche lo stesso nome
            Result = await Task.Run(() => Store.Load(id, (i, n) => src.FirstOrDefault(s => s.Id == i)?.Source ?? src.FirstOrDefault(s => s.IsPhone && s.Source.DisplayName == n)?.Source));
            if (Result is SearchResult s) { ApplyRules(s); _verdicts.Apply(s); }
            Phase = JobPhase.Done;
        }
        catch (Exception ex) { Error = "Non riesco ad aprire l'analisi salvata: " + ex.Message; }
        Notify();
    }

    // ---------------------------------------------------------------- percorso guidato per Google Foto

    /// <summary>File da trovare già scelti aprendo i Risultati.</summary>
    public List<MatchRow>? Preselect { get; set; }
    public FlowStep Step { get; private set; }
    public FlowReport? Flow { get; private set; }

    public async Task RunGoogleFlowAsync(Location src, Location dst, FlowOptions o)
    {
        if (IsBusy) return;
        _cts = new CancellationTokenSource();
        _engine = new CompareEngine(Net, _cacheDir);
        Phase = JobPhase.Guided;
        Log.Clear();
        (Error, HashProgress, Result, LastDelete, LastTransfer, StartedAt) = (null, null, null, null, null, DateTimeOffset.Now);
        var rep = Flow = new FlowReport();
        Notify();
        var flow = new GooglePhotosFlow(_engine, Net)
        {
            TempDir = Path.Combine(Path.GetTempPath(), "JDriveCompare", "copia"), CopyLogDir = TransferLogDir, JournalDir = JournalDir,
            Prepare = r => { ApplyRules(r); _verdicts.Apply(r); },
            Save = r => { Result = r; Persist(); },
            IsProtected = p => IsProtected(dst.Source, [], p),
            Step = s => { Step = s; HashProgress = null; Notify(); },
        };
        try
        {
            await Task.Run(() => flow.RunAsync(rep, src, dst, o, new Progress<string>(AddLog), Ticker(), _cts.Token));
            Phase = JobPhase.Done;
        }
        catch (OperationCanceledException)
        {
            Error = "Interrotto. Quello che è già stato verificato, copiato o spostato resta: premi di nuovo Avvia per riprendere.";
            Phase = Result != null ? JobPhase.Done : JobPhase.Cancelled;
        }
        catch (Exception ex) { Error = ex.Message; AddLog("Errore: " + ex.Message); Phase = Result != null ? JobPhase.Done : JobPhase.Failed; }
        // senza il controllo finale il risultato non basta per cancellare
        if (Result != null) { Result.PendingVerify = null; await Task.Run(Persist); }
        Notify();
    }

    /// <summary>Rilegge OneDrive e conferma adesso che ogni foto ci sia. False se non è stato possibile.</summary>
    public async Task<bool> RecheckAsync()
    {
        if (IsBusy || Result is not SearchResult r) return false;
        _cts = new CancellationTokenSource();
        (Phase, Step, Error, HashProgress) = (JobPhase.Guided, FlowStep.Check, null, null);
        Notify();
        bool ok = false;
        try { await Task.Run(() => GooglePhotosFlow.CheckAsync(r, Net, new Progress<string>(AddLog), _cts.Token)); ok = true; await Task.Run(Persist); }
        catch (OperationCanceledException) { Error = "Controllo interrotto."; }
        catch (Exception ex) { Error = "Controllo non riuscito: " + ex.Message; }
        Phase = JobPhase.Done;
        Notify();
        return ok;
    }

    public void SetGoogleDone(string month, bool done)
    {
        if (done) Settings.Current.GoogleDone[month] = DateTimeOffset.Now; else Settings.Current.GoogleDone.Remove(month);
        try { Settings.Save(); } catch (IOException) { }
        Notify();
    }

    // ---------------------------------------------------------------- cartelle protette

    public bool IsProtected(IFileSource src, IReadOnlyCollection<string> apps, string fullPath) => FolderRules.IsProtected(Settings.Current.FolderRules, src.Id, apps, fullPath);

    private void ApplyRules(SearchResult r)
    {
        // la risposta dipende solo dalla cartella: si calcola una volta per cartella
        var known = new Dictionary<string, bool>();
        r.IsProtected = f =>
        {
            var dir = PathUtil.Parent(f.Path);
            lock (known)
                return known.TryGetValue(dir, out var v) ? v : known[dir] = IsProtected(r.Source.Source, r.AppFolders, PathUtil.Combine(r.Source.Root, dir));
        };
    }

    public void SetProtected(string sourceId, string fullPath, bool? protect)
    {
        if (IsBusy) return;
        var rules = Settings.Current.FolderRules;
        if (protect is { } p) FolderRules.Set(rules, sourceId, fullPath, p); else rules.Remove(FolderRules.Key(sourceId, fullPath));
        try { Settings.Save(); } catch (IOException) { }
        if (Result is SearchResult r) ApplyRules(r);
        Notify();
    }

    // ---------------------------------------------------------------- spazio

    /// <summary>Tutti i file di un drive; riusa l'elenco letto nell'ultima ora, se non si chiede di rileggerlo.</summary>
    public Task<List<FileEntry>> SpaceListAsync(IFileSource s, bool reread, IProgress<string> log, CancellationToken ct) =>
        Task.Run(() => new CompareEngine(Net, _cacheDir).LoadAsync(new Location(s, ""), new AnalysisOptions { ExcludedFolders = [], ReuseListingMinutes = reread ? 0 : 60 }, false, log, ct), ct);

    public void CloseResult() { if (IsBusy) return; Result = null; Error = null; Phase = JobPhase.Idle; Notify(); }

    public void SetVerdict(MatchRow row, Verdict v, FileEntry? match)
    {
        if (IsBusy || Result is not SearchResult r) return;
        _verdicts.Set(r, row, v, match);
        Notify();
    }

    // ---------------------------------------------------------------- copia e spostamento tra drive

    public TransferOutcome? LastTransfer { get; private set; }
    public string TransferLogDir => Path.Combine(_data, "copie");

    private Progress<HashProgress> Ticker()
    {
        long last = 0;
        return new Progress<HashProgress>(p =>
        {
            HashProgress = p;
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref last) < 250) return;
            Interlocked.Exchange(ref last, now);
            Notify();
        });
    }

    public async Task TransferAsync(IReadOnlyCollection<MatchRow> rows, TransferOptions o)
    {
        if (IsBusy || Result is not SearchResult r || rows.Count == 0) return;
        _cts = new CancellationTokenSource();
        Phase = JobPhase.Transferring;
        (Error, HashProgress, LastTransfer, LastDelete) = (null, null, null, null);
        Notify();
        try
        {
            LastTransfer = await Task.Run(() => DriveTransfer.RunAsync(r, rows, o, Path.Combine(Path.GetTempPath(), "JDriveCompare", "copia"), TransferLogDir, Net, new Progress<string>(AddLog), Ticker(), _cts.Token));
        }
        catch (OperationCanceledException) { Error = "Annullato prima di copiare: nessun file toccato."; }
        catch (Exception ex) { Error = "Copia non completata: " + ex.Message; AddLog(Error); }
        await Task.Run(Persist);
        Phase = JobPhase.Done;
        Notify();
    }

    // ---------------------------------------------------------------- riordino per anno e mese

    public Task<List<FileEntry>> ListAsync(IFileSource s) => Task.Run(() => PhotoOrganizer.ListAsync(s, Net, new Progress<string>(AddLog), default));

    /// <summary>La cartella anno/mese già usata nella destinazione, ricavata dalle copie trovate.</summary>
    public string PhotoBase(SearchResult r) => YearMonth.Detect(r.Rows.SelectMany(x => x.Similar.Append(x.Match!)).Where(f => f != null)
        .Select(f => new FileEntry { Path = PathUtil.Combine(r.Destination.Root, f.Path) })) ?? "SkyDrive camera roll";

    /// <summary>Avviso breve mostrato in fondo (es. un file che non si apre).</summary>
    public string? Message { get; private set; }
    public void ClearMessage() { Message = null; Notify(); }

    /// <summary>Apre nel drive il file o la cartella che lo contiene.</summary>
    public async Task OpenAsync(Location l, FileEntry f, bool folder)
    {
        Message = null;
        try
        {
            var url = l.Source is ILinkSource s ? await Task.Run(() => s.LinkAsync(l.Root, f, folder, default)) : null;
            if (url != null && (url.StartsWith("https://") || url.StartsWith("mostra:"))) { await _platform.OpenUrlAsync(url); return; }
            Message = l.Source is PhoneUsbSource ? "I file sul telefono non si possono aprire dal PC con un link." : "Non riesco ad aprire questo percorso: controlla che il drive sia collegato.";
        }
        catch (DriveApiException ex) when (ex.Status == 404) { Message = "Il file non c'è più: è stato spostato o cancellato dopo l'analisi."; }
        catch (Exception ex) { Message = "Non riesco ad aprirlo: " + ex.Message; }
        Notify();
    }

    public OrganizeOutcome? LastOrganize { get; private set; }
    public string JournalDir => Path.Combine(_data, "riordini");

    public async Task OrganizeAsync(IFileSource src, OrganizePlan? plan, string? undo)
    {
        if (IsBusy) return;
        _cts = new CancellationTokenSource();
        var before = Phase;
        Phase = JobPhase.Organizing;
        (Error, HashProgress, LastOrganize) = (null, null, null);
        Notify();
        try
        {
            var log = new Progress<string>(AddLog);
            LastOrganize = await Task.Run(() => plan != null
                ? PhotoOrganizer.RunAsync(src, plan, JournalDir, Net, log, Ticker(), _cts.Token)
                : PhotoOrganizer.UndoAsync(src, undo!, Net, log, Ticker(), _cts.Token));
        }
        catch (OperationCanceledException) { Error = "Annullato prima di spostare: nessun file toccato."; }
        catch (Exception ex) { Error = "Riordino non completato: " + ex.Message; AddLog(Error); }
        Phase = before;
        Notify();
    }


    public AppState(SettingsStore settings, ConnectionManager net, IPlatform platform)
    {
        Settings = settings;
        Net = net;
        _cacheDir = Path.Combine(platform.DataDir, "elenchi");
        _engine = new CompareEngine(net, _cacheDir);
        _data = platform.DataDir;
        _platform = platform;
        Store = new ResultStore(Path.Combine(_data, "risultati"));
        _verdicts = new VerdictStore(Path.Combine(_data, "risposte.json"));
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

    public bool IsBusy => Phase is JobPhase.Listing or JobPhase.Verifying or JobPhase.Deleting or JobPhase.Transferring or JobPhase.Organizing or JobPhase.Guided;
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
            if (Result is SearchResult found) { ApplyRules(found); _verdicts.Apply(found); }
            await Task.Run(Persist);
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
            if (Result is SearchResult found) { ApplyRules(found); _verdicts.Apply(found); }
            await Task.Run(Persist);
            Phase = JobPhase.Done;
            AddLog("Verifica completata.");
        }
        catch (OperationCanceledException)
        {
            // il risultato senza verifica resta consultabile
            Result.PendingVerify = null;
            Phase = JobPhase.Done;
            Result.Notes.Add("Verifica hash interrotta: alcuni file sono confrontati solo per nome, dimensione e data.");
            Persist();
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
        (Error, HashProgress, LastDelete, LastTransfer) = (null, null, null, null);
        Notify();
        try
        {
            var hp = new Progress<HashProgress>(p => { HashProgress = p; Notify(); });
            LastDelete = await Task.Run(() => SafeDelete.RunAsync(r, rows, Net, new Progress<string>(AddLog), hp, WriteDeleteLog, _cts.Token));
            AddLog($"Cancellati {LastDelete.Deleted.Count} file.");
        }
        catch (OperationCanceledException) { Error = "Annullato prima di cancellare: nessun file toccato."; }
        catch (Exception ex) { Error = "Cancellazione non completata: " + ex.Message + " Ripeti l'analisi per vedere quali file restano."; AddLog(Error); }
        await Task.Run(Persist);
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
        Persist();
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
