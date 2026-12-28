using System.Text.Json;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public sealed record MediaFolder(string Path, int Files, long Bytes, bool Suggested);

public sealed class OrganizePlan
{
    public required string Base { get; init; }
    public List<MoveOp> Moves { get; } = [];
    /// <summary>Con la sola data del file, che può essere quella di una copia.</summary>
    public List<FileEntry> Unsure { get; } = [];
    /// <summary>Già presenti identici nella cartella giusta: non si spostano e non si cancellano.</summary>
    public List<FileEntry> Identical { get; } = [];
    public int Renamed => Moves.Count(m => !m.To.EndsWith("/" + m.File.Name, StringComparison.OrdinalIgnoreCase));
}

public sealed record OrganizeOutcome(int Moved, List<(MoveOp Op, string Why)> Kept, string? Journal);

/// <summary>Registro di un riordino: basta per rimettere tutto com'era.</summary>
public sealed class OrganizeJournal
{
    public sealed record Item(string From, string To, string? Id, long Size, DateTimeOffset? Modified);
    public DateTimeOffset When { get; set; }
    public string SourceId { get; set; } = "";
    public string Base { get; set; } = "";
    public bool Undone { get; set; }
    public List<Item> Items { get; set; } = [];
}

public static class PhotoOrganizer
{
    private static readonly string[] AppFolders = ["camera", "dcim", "whatsapp", "screenshot", "catture di schermata", "google photos", "google foto", "takeout",
        "facebook", "instagram", "download", "saved pictures", "camera roll", "rullino", "bck cellulare", "bck smartphone", "foto cell", "bestcamera", "raccolta samsung", "foto_honor", "telegram", "100andro", "100media"];

    /// <summary>
    /// Cartelle che contengono direttamente foto o video fuori da anno/mese. Sono consigliate solo quelle create da telefono e app:
    /// un nome scelto a mano («Battesimo Cristina») dice qualcosa che anno e mese non dicono.
    /// </summary>
    public static List<MediaFolder> Folders(IEnumerable<FileEntry> files, string baseFolder) => files
        .Where(f => MediaTypes.Extensions.Contains(f.Extension) && !YearMonth.IsIn(baseFolder, f.Path))
        .GroupBy(f => PathUtil.Parent(f.Path), StringComparer.OrdinalIgnoreCase)
        .Select(g => new MediaFolder(g.Key, g.Count(), g.Sum(f => f.Size), IsAppFolder(g.Key)))
        .OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).ToList();

    internal static bool IsAppFolder(string path)
    {
        var last = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return AppFolders.Any(a => last.StartsWith(a)) || (last.Length == 13 && last.All(char.IsDigit))
            || last.StartsWith("foto del 20") || last.StartsWith("photos from 20");
    }

    public static OrganizePlan Plan(IReadOnlyCollection<FileEntry> files, string baseFolder, IReadOnlySet<string> folders, bool includeUnsure, TargetChoice? target = null)
    {
        baseFolder = PathUtil.Normalize(baseFolder);
        var plan = new OrganizePlan { Base = target is { Mode: not TargetMode.YearMonth } ? target.Folder : baseFolder };
        var free = new FreePaths(files);
        // prima i file con la data certa e il percorso più corto: a loro resta il nome pulito
        foreach (var f in files.Where(f => MediaTypes.Extensions.Contains(f.Extension) && f.Size > 0 && folders.Contains(PathUtil.Parent(f.Path)) && !YearMonth.IsIn(baseFolder, f.Path))
                     .OrderBy(f => f.Path.Length).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            if (target is { Mode: not TargetMode.YearMonth })
            {
                // tutto in una cartella scelta dall'utente: la data non serve
                if (PathUtil.RelativeTo(f.Path, target.Folder) != null) continue;
                var (dest, twin) = free.Take(target.FolderFor(f), f);
                if (twin) plan.Identical.Add(f); else plan.Moves.Add(new MoveOp(f, dest));
                continue;
            }
            var when = PhotoDates.Of(f);
            if (when is not { Sure: true }) { plan.Unsure.Add(f); if (!includeUnsure || when == null) continue; }
            var (to, same) = free.Take(YearMonth.Folder(baseFolder, when!.Value.When), f);
            if (same) plan.Identical.Add(f); else plan.Moves.Add(new MoveOp(f, to));
        }
        return plan;
    }

    public static async Task<List<FileEntry>> ListAsync(IFileSource src, ConnectionManager? net, IProgress<string>? log, CancellationToken ct)
    {
        Task<List<FileEntry>> Read(CancellationToken c) => src.ListFilesAsync("", new ListContext(), log, c);
        return net != null ? await net.RunAsync(Read, "la lettura di " + src.DisplayName, log, ct) : await Read(ct);
    }

    public static async Task<OrganizeOutcome> RunAsync(IFileSource src, OrganizePlan plan, string journalDir, ConnectionManager? net,
        IProgress<string>? log, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(journalDir);
        var file = Path.Combine(journalDir, $"{DateTime.Now:yyyyMMdd_HHmmss}.json");
        return await MoveAsync(src, plan.Moves, net, log, progress, ops =>
            Write(file, new OrganizeJournal
            {
                When = DateTimeOffset.Now, SourceId = src.Id, Base = plan.Base,
                Items = ops.Select(m => new OrganizeJournal.Item(m.File.Path, m.To, m.File.Id, m.File.Size, m.File.ModTime)).ToList(),
            }), ct) is var o && o.Moved > 0 ? o with { Journal = file } : Drop(file, o);
    }

    private static OrganizeOutcome Drop(string file, OrganizeOutcome o) { if (File.Exists(file)) File.Delete(file); return o; }

    public static IEnumerable<(string File, OrganizeJournal J)> Journals(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.GetFiles(dir, "*.json").OrderDescending())
        {
            OrganizeJournal? j = null;
            try { j = JsonSerializer.Deserialize<OrganizeJournal>(File.ReadAllText(f)); } catch (Exception ex) when (ex is JsonException or IOException) { }
            if (j != null) yield return (f, j);
        }
    }

    /// <summary>Rimette al loro posto i file di un riordino, se sono ancora dove l'app li aveva messi.</summary>
    public static async Task<OrganizeOutcome> UndoAsync(IFileSource src, string file, ConnectionManager? net,
        IProgress<string>? log, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var j = JsonSerializer.Deserialize<OrganizeJournal>(await File.ReadAllTextAsync(file, ct))!;
        if (j.SourceId != src.Id) throw new InvalidOperationException("Questo riordino riguarda un altro drive.");
        var now = (await ListAsync(src, net, log, ct)).ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var ops = j.Items.Select(i => (i, f: now[i.To].FirstOrDefault())).Where(x => x.f != null && x.f.Size == x.i.Size && (x.i.Id == null || x.f.Id == null || x.i.Id == x.f.Id))
            .Select(x => new MoveOp(x.f!, x.i.From)).ToList();
        var o = await MoveAsync(src, ops, net, log, progress, _ => { }, ct);
        if (o.Kept.Count == 0) { j.Undone = true; Write(file, j); }
        return o;
    }

    private static void Write(string file, OrganizeJournal j)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(j));
        File.Move(file + ".tmp", file, true);
    }

    private static async Task<OrganizeOutcome> MoveAsync(IFileSource src, List<MoveOp> moves, ConnectionManager? net, IProgress<string>? log,
        IProgress<HashProgress>? progress, Action<List<MoveOp>> before, CancellationToken ct)
    {
        if (src is not IFileMover { CanMove: true } mover) throw new InvalidOperationException("Da qui l'app non può spostare file.");
        var kept = new List<(MoveOp, string)>();
        log?.Report("Ricontrollo i file prima di spostarli…");
        var now = (await ListAsync(src, net, log, ct)).ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var ready = new List<MoveOp>();
        foreach (var m in moves)
        {
            var why = now[m.File.Path].Count() != 1 || !SafeDelete.Same(now[m.File.Path].First(), m.File) ? "nel frattempo è cambiato o è stato spostato"
                : now.Contains(m.To) ? "nella cartella c'è già un file con quel nome" : null;
            if (why == null) ready.Add(m); else kept.Add((m, why));
        }
        if (ready.Count == 0) return new(0, kept, null);
        before(ready); // senza registro non si sposta nulla
        log?.Report($"Sposto {ready.Count:N0} file…");
        var errors = new Dictionary<MoveOp, string>(ReferenceEqualityComparer.Instance);
        int n = 0;
        long bytes = 0, total = ready.Sum(m => m.File.Size);
        string? stop = null;
        try
        {
            await mover.MoveAsync(ready, (m, why) =>
            {
                lock (errors)
                {
                    if (why != null) errors[m] = why;
                    n++;
                    bytes += m.File.Size;
                    progress?.Report(new HashProgress(n, ready.Count, bytes, total, m.To));
                }
            }, ct);
        }
        catch (OperationCanceledException) { stop = "interrotto prima di spostarlo"; }
        catch (Exception ex) when (ex is NetworkException or InvalidOperationException or DriveApiException or AggregateException) { stop = ex.Message; }

        // conta solo ciò che si trova davvero nel posto nuovo
        try
        {
            for (int i = 0; ; i++)
            {
                var after = (await ListAsync(src, net, null, CancellationToken.None)).ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
                var missing = ready.Where(m => !after.Contains(m.To) || after.Contains(m.File.Path)).ToList();
                if (missing.All(errors.ContainsKey) || stop != null || i == 2)
                {
                    kept.AddRange(missing.Select(m => (m, errors.GetValueOrDefault(m) ?? stop ?? "non risulta spostato")));
                    return new(ready.Count - missing.Count, kept, null);
                }
                await Task.Delay(src.IsRemote ? 5000 : 0, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is NetworkException or InvalidOperationException or DriveApiException)
        {
            kept.AddRange(errors.Select(e => (e.Key, e.Value)));
            return new(n - errors.Count, kept, null);
        }
    }
}
