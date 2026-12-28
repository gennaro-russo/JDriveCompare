using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public sealed record DeleteOutcome(int Requested, List<MatchRow> Deleted, List<(MatchRow Row, string Why)> Kept)
{
    /// <summary>File che non c'erano già più prima di cominciare.</summary>
    public int AlreadyGone { get; init; }
    public long Bytes => Deleted.Sum(x => x.Source.Size);
}

/// <summary>
/// Cancellazione dalla sorgente. Non si fida dell'analisi già fatta: rilegge adesso le due parti e
/// tocca solo i file che non sono cambiati e la cui copia identica esiste ancora.
/// </summary>
public static class SafeDelete
{
    public static bool IsAvailable(SearchResult r) => r.Source.Source is IFileDeleter { CanDelete: true };

    public static async Task<DeleteOutcome> RunAsync(SearchResult r, IReadOnlyCollection<MatchRow> chosen, ConnectionManager? net,
        IProgress<string>? log, IProgress<HashProgress>? progress, Action<IReadOnlyList<MatchRow>>? beforeDelete, CancellationToken ct)
    {
        if (r.Source.Source is not IFileDeleter { CanDelete: true } del) throw new InvalidOperationException("Da questa sorgente l'app non può cancellare.");
        // identici per impronta, più quelli che l'utente ha riconosciuto guardandoli uno a uno
        bool byId = ById(r.Source.Source);
        var allowed = r.Deletable(false).Concat(r.ConfirmedSame).ToHashSet();
        var kept = new List<(MatchRow, string)>();
        var rows = new List<MatchRow>();
        foreach (var x in chosen)
            if (allowed.Contains(x)) rows.Add(x); else kept.Add((x, "non è tra i cancellabili"));

        async Task<ILookup<string, FileEntry>> Now(Location l, CancellationToken c)
        {
            Task<List<FileEntry>> Read(CancellationToken t) => l.Source.ListFilesAsync(l.Root, new ListContext { ExcludedFolders = [] }, log, t);
            var list = net != null ? await net.RunAsync(Read, "il controllo prima di cancellare", log, c) : await Read(c);
            return list.ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
        }

        log?.Report("Controllo che le copie esistano ancora…");
        var dst = await Now(r.Destination, ct);
        var src = await Now(r.Source, ct);
        var ready = new List<MatchRow>();
        var already = new List<MatchRow>();
        foreach (var x in rows)
        {
            if (!IsThere(src, x.Source, byId)) { already.Add(x); continue; }
            var now = Locate(src, x.Source, byId);
            var why = now == null || !Same(now, x.Source) ? "nel frattempo è cambiato"
                : dst[x.Match!.Path].Count() != 1 || !Same(dst[x.Match.Path].First(), x.Match) ? "la copia non c'è più o è cambiata"
                : null;
            if (why == null) ready.Add(x); else kept.Add((x, why));
        }
        // già spariti prima (per esempio in una cancellazione interrotta): non sono più da mostrare
        var goneBefore = already.ToHashSet();
        r.Rows.RemoveAll(goneBefore.Contains);
        if (ready.Count == 0) return new(chosen.Count, [], kept) { AlreadyGone = already.Count };
        beforeDelete?.Invoke(ready);
        log?.Report($"Cancello {ready.Count:N0} file…");
        string? error = null;
        var sure = new HashSet<FileEntry>(ReferenceEqualityComparer.Instance);
        try { await del.DeleteAsync(r.Source.Root, ready.Select(x => x.Source).ToList(), progress, f => sure.Add(f), ct); }
        catch (OperationCanceledException) { error = "cancellazione interrotta"; }
        catch (Exception ex) when (ex is InvalidOperationException or NetworkException or IOException or UnauthorizedAccessException) { error = ex.Message; }

        // conta solo ciò che è davvero sparito; il cloud può metterci qualche secondo ad accorgersene
        var deleted = new List<MatchRow>();
        for (int i = 0; ; i++)
        {
            ILookup<string, FileEntry> after;
            try { after = await Now(r.Source, CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidOperationException or NetworkException or IOException or DriveApiException)
            {
                // non si può rileggere: vale ciò che è stato controllato file per file, senza dire "nessuno"
                deleted = ready.Where(x => sure.Contains(x.Source)).ToList();
                error = (error ?? "non sono riuscito a ricontrollare l'elenco") + ": ripeti l'analisi per sapere quali restano";
                break;
            }
            deleted = ready.Where(x => !IsThere(after, x.Source, byId)).ToList();
            if (deleted.Count == ready.Count || error != null || i == 2) break;
            await Task.Delay(TimeSpan.FromSeconds(r.Source.Source.IsRemote && r.Source.Source is not PhoneUsbSource ? 6 : 0), CancellationToken.None);
        }
        var gone = deleted.ToHashSet();
        kept.AddRange(ready.Where(x => !gone.Contains(x)).Select(x => (x, error ?? "non è stato possibile cancellarlo")));
        r.Rows.RemoveAll(gone.Contains);
        return new(chosen.Count, deleted, kept) { AlreadyGone = already.Count };
    }

    internal static bool ById(IFileSource s) => s is IByIdSource { ById: true };

    /// <summary>Lo stesso file nell'elenco di adesso. Senza identificativo il percorso deve essere unico.</summary>
    internal static FileEntry? Locate(ILookup<string, FileEntry> now, FileEntry f, bool byId)
    {
        if (byId && !string.IsNullOrEmpty(f.Id)) return now[f.Path].FirstOrDefault(x => x.Id == f.Id);
        return now[f.Path].Count() == 1 ? now[f.Path].First() : null;
    }

    internal static bool IsThere(ILookup<string, FileEntry> now, FileEntry f, bool byId) =>
        byId && !string.IsNullOrEmpty(f.Id) ? now[f.Path].Any(x => x.Id == f.Id) : now.Contains(f.Path);

    /// <summary>Stesso file di quando è stato analizzato. In caso di dubbio: no.</summary>
    internal static bool Same(FileEntry now, FileEntry then)
    {
        if (now.Size != then.Size) return false;
        var common = now.Hashes.Keys.Where(then.Hashes.ContainsKey).ToList();
        if (common.Count > 0) return common.All(k => now.Hashes[k] == then.Hashes[k]);
        return now.ModTime.HasValue && now.ModTime == then.ModTime;
    }
}
