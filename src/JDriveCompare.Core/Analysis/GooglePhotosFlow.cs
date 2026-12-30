using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public enum FlowStep { Read, Verify, Copy, Organize, Check }

public sealed class FlowOptions
{
    public bool Copy { get; init; } = true;
    public bool Organize { get; init; } = true;
    /// <summary>Riordina anche le foto nelle cartelle con un nome scelto dall'utente.</summary>
    public bool NamedFolders { get; init; }
    /// <summary>Cartella di Anno/Mese; null = quella già usata.</summary>
    public string? PhotoBase { get; init; }
}

public sealed class FlowReport
{
    public SearchResult? Result { get; set; }
    public TransferOutcome? Transfer { get; set; }
    public OrganizeOutcome? Organize { get; set; }
    public string PhotoBase { get; set; } = "";
    /// <summary>Foto lasciate in cartelle con un nome proprio.</summary>
    public int LeftInNamed { get; set; }
    public List<string> Problems { get; } = [];
}

/// <summary>
/// Percorso unico per svuotare Google Foto: legge gli zip di Takeout, verifica, copia ciò che manca, riordina in Anno/Mese
/// e alla fine ricontrolla nella destinazione, così com'è dopo gli spostamenti, che ogni foto ci sia davvero. Non cancella nulla.
/// </summary>
public sealed class GooglePhotosFlow(CompareEngine engine, ConnectionManager? net)
{
    public required string TempDir { get; init; }
    public required string CopyLogDir { get; init; }
    public required string JournalDir { get; init; }
    /// <summary>Applica regole e risposte dell'utente a un risultato appena ottenuto.</summary>
    public Action<SearchResult> Prepare { get; init; } = _ => { };
    /// <summary>Salva il risultato a ogni tappa: un'interruzione non perde il lavoro fatto.</summary>
    public Action<SearchResult> Save { get; init; } = _ => { };
    public Func<string, bool> IsProtected { get; init; } = _ => false;
    public Action<FlowStep> Step { get; init; } = _ => { };

    public async Task RunAsync(FlowReport rep, Location src, Location dst, FlowOptions o, IProgress<string>? log, IProgress<HashProgress>? hp, CancellationToken ct)
    {
        Step(FlowStep.Read);
        var r = await engine.SearchAsync(src, dst, new AnalysisOptions { Verify = true, MediaOnly = true }, log, ct);
        Prepare(r);
        rep.Result = r;
        Save(r);
        Step(FlowStep.Verify);
        if (r.PendingVerify != null)
        {
            await engine.VerifySearchAsync(r, hp, ct);
            Prepare(r);
        }
        foreach (var w in engine.Warnings.Where(w => !r.Notes.Contains(w))) { r.Notes.Add(w); rep.Problems.Add(w); }
        Save(r);

        var files = await PhotoOrganizer.ListAsync(dst.Source, net, log, ct);
        rep.PhotoBase = PathUtil.Normalize(o.PhotoBase ?? YearMonth.Detect(files) ?? "SkyDrive camera roll");
        var target = new TargetChoice { Mode = TargetMode.YearMonth, PhotoBase = rep.PhotoBase, Other = PathUtil.Combine(rep.PhotoBase, "Senza data") };

        Step(FlowStep.Copy);
        // anche i simili: meglio una versione in più che una foto persa
        var rows = r.Transferable(true).ToList();
        if (o.Copy && rows.Count > 0)
        {
            try { rep.Transfer = await DriveTransfer.RunAsync(r, rows, new TransferOptions { Target = target }, TempDir, CopyLogDir, net, log, hp, ct); }
            catch (InvalidOperationException ex) { rep.Problems.Add("Copia non eseguita: " + ex.Message); }
            Save(r);
            ct.ThrowIfCancellationRequested();
        }

        Step(FlowStep.Organize);
        if (o.Organize)
        {
            files = await PhotoOrganizer.ListAsync(dst.Source, net, log, ct);
            var (plan, named) = PlanFromPhotos(r, files, rep.PhotoBase, o.NamedFolders, IsProtected);
            rep.LeftInNamed = named;
            if (plan.Moves.Count > 0)
            {
                try { rep.Organize = await PhotoOrganizer.RunAsync(dst.Source, plan, JournalDir, net, log, hp, ct); }
                catch (InvalidOperationException ex) { rep.Problems.Add("Riordino non eseguito: " + ex.Message); }
            }
        }

        Step(FlowStep.Check);
        await CheckAsync(r, net, log, ct);
        Save(r);
    }

    /// <summary>
    /// Porta in Anno/Mese la copia verificata di ogni foto, con la data che le dà Google. Se una copia è già lì non si tocca nulla.
    /// </summary>
    internal static (OrganizePlan Plan, int Named) PlanFromPhotos(SearchResult r, List<FileEntry> files, string photoBase, bool namedFolders, Func<string, bool> isProtected)
    {
        var plan = new OrganizePlan { Base = photoBase };
        var free = new FreePaths(files);
        var index = Index(files);
        var used = new HashSet<FileEntry>(ReferenceEqualityComparer.Instance);
        int named = 0;
        foreach (var row in r.Rows.Where(x => x.Status == MatchStatus.IdenticalHash))
        {
            if (PhotoDates.Of(row.Source) is not { Sure: true } d) continue;
            var copies = Copies(index, row.Source);
            if (copies.Count == 0 || copies.Any(used.Contains) || copies.Any(c => YearMonth.IsIn(photoBase, c.Path))) continue;
            var ok = copies.Where(c => !isProtected(PathUtil.Parent(c.Path))).ToList();
            var pick = ok.FirstOrDefault(c => PhotoOrganizer.IsAppFolder(PathUtil.Parent(c.Path)) || PathUtil.Parent(c.Path).Equals(photoBase, StringComparison.OrdinalIgnoreCase));
            if (pick == null && namedFolders) pick = ok.FirstOrDefault();
            if (pick == null) { named++; continue; }
            used.Add(pick);
            var (to, same) = free.Take(YearMonth.Folder(photoBase, d.When), pick);
            if (!same) plan.Moves.Add(new MoveOp(pick, to));
        }
        return (plan, named);
    }

    private static Dictionary<string, List<FileEntry>> Index(IEnumerable<FileEntry> files)
    {
        var d = new Dictionary<string, List<FileEntry>>();
        foreach (var f in files.Where(f => f.Size > 0))
            foreach (var h in f.Hashes)
            {
                var k = Key(f.Size, h.Key, h.Value);
                if (!d.TryGetValue(k, out var l)) d[k] = l = [];
                l.Add(f);
            }
        return d;
    }

    private static string Key(long size, string type, string hash) => size + "|" + type.ToLowerInvariant() + "|" + hash;
    private static List<FileEntry> Copies(Dictionary<string, List<FileEntry>> index, FileEntry f) =>
        f.Hashes.Select(h => index.GetValueOrDefault(Key(f.Size, h.Key, h.Value))).FirstOrDefault(l => l != null) ?? [];

    /// <summary>
    /// Rilegge la destinazione e, per ogni foto, cerca adesso un file con la stessa dimensione e la stessa impronta.
    /// Ciò che non si trova più torna «mancante», qualunque cosa dicesse prima il risultato.
    /// </summary>
    public static async Task CheckAsync(SearchResult r, ConnectionManager? net, IProgress<string>? log, CancellationToken ct)
    {
        log?.Report("Ricontrollo che ogni foto sia davvero nella destinazione…");
        var files = await PhotoOrganizer.ListAsync(r.Destination.Source, net, log, ct);
        var index = Index(files);
        var paths = files.ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var row in r.Rows)
        {
            var copy = Copies(index, row.Source).Select(c => (c, rel: PathUtil.RelativeTo(c.Path, r.Destination.Root))).FirstOrDefault(x => !string.IsNullOrEmpty(x.rel));
            if (copy.c != null)
            {
                (row.Status, row.Similar, row.CopiedTo) = (MatchStatus.IdenticalHash, [], null);
                row.Match = new FileEntry { Path = copy.rel!, Size = copy.c.Size, ModTime = copy.c.ModTime, PhotoTaken = copy.c.PhotoTaken, Id = copy.c.Id, Hashes = copy.c.Hashes };
                continue;
            }
            row.CopiedTo = null;
            if (row.Verdict == Verdict.Same)
            {
                // riconosciuta dall'utente: deve esserci ancora quella versione
                if (row.Match != null && paths[PathUtil.Combine(r.Destination.Root, row.Match.Path)].Any(f => SafeDelete.Same(f, row.Match))) continue;
                row.Verdict = Verdict.None;
            }
            if (row.Status == MatchStatus.IdenticalHash) (row.Status, row.Match) = (MatchStatus.Missing, null);
        }
        r.CheckedAt = DateTimeOffset.Now;
    }
}
