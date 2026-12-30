using System.Text.Json;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>
/// Logica di confronto, indipendente dalla sorgente. Nessuna operazione modifica i drive.
/// </summary>
public sealed class CompareEngine(ConnectionManager? net = null, string? cacheDir = null)
{
    /// <summary>Avvisi dell'ultima lettura (cartelle non leggibili ecc.), da mostrare nei risultati.</summary>
    public List<string> Warnings { get; } = [];
    private List<FileEntry> _unfiltered = [];
    private readonly HashCache? _hashes = cacheDir != null ? new HashCache(cacheDir) : null;

    private static bool IsIncremental(IFileSource s) =>
        s is OneDriveGraphSource { StateFile: not null } or RcloneSource { Incremental: not null };

    // ---------------------------------------------------------------- elenco

    public async Task<List<FileEntry>> LoadAsync(Location loc, AnalysisOptions o, bool applySizeFilter,
        IProgress<string>? progress, CancellationToken ct)
    {
        var cache = cacheDir != null ? new ListingCache(cacheDir) : null;
        var key = ListingCache.Key(loc.Source.Id, loc.Root, o.ExcludedFolders);
        List<FileEntry>? all = null;
        if (cache != null && !IsIncremental(loc.Source) && o.ReuseListingMinutes > 0 && cache.TryLoad(key, TimeSpan.FromMinutes(o.ReuseListingMinutes)) is { } cached)
        {
            all = cached.Files;
            progress?.Report($"{loc.Display}: uso l'elenco letto alle {cached.When.ToLocalTime():HH:mm} ({all.Count:N0} file).");
        }
        if (all == null)
        {
            var ctxList = new ListContext { ExcludedFolders = o.ExcludedFolders };
            Task<List<FileEntry>> Read(CancellationToken c)
            {
                ctxList.Warnings.Clear();
                return loc.Source.ListFilesAsync(loc.Root, ctxList, progress, c);
            }
            all = net != null ? await net.RunAsync(Read, "la lettura di " + loc.Display, progress, ct) : await Read(ct);
            all = all.Where(e => !ctxList.IsExcluded(e.Path)).ToList();
            foreach (var w in ctxList.Warnings) { Warnings.Add(w); progress?.Report("Avviso: " + w); }
            // salvo l'elenco: se poi cade la rete, al nuovo tentativo non serve rileggerlo
            try { cache?.Save(key, all); } catch (IOException) { }
        }
        if (o.UseTakeout && !loc.Source.IsRemote)
        {
            int n = await ApplyTakeoutAsync(loc, all, ct);
            if (n > 0) progress?.Report($"Takeout: data di scatto trovata per {n:N0} file.");
        }
        _unfiltered = all;
        var res = Filter(all, o, applySizeFilter);
        progress?.Report($"{loc.Display}: {res.Count:N0} file considerati ({Format.Bytes(res.Sum(e => e.Size))}).");
        return res;
    }

    internal static List<FileEntry> Filter(IEnumerable<FileEntry> all, AnalysisOptions o, bool applySizeFilter)
    {
        var exts = o.Extensions is { Count: > 0 } ? o.Extensions : o.MediaOnly ? MediaTypes.Extensions : null;
        return all.Where(e =>
                (!applySizeFilter || (e.Size >= o.MinSize && (o.MaxSize <= 0 || e.Size <= o.MaxSize)))
                && (exts == null || exts.Contains(e.Extension))
                && !(o.UseTakeout && e.Extension == "json"))
            .ToList();
    }

    internal static async Task<int> ApplyTakeoutAsync(Location loc, List<FileEntry> all, CancellationToken ct)
    {
        var byKey = new Dictionary<(string, string), DateTimeOffset>();
        foreach (var j in all.Where(e => e.Extension == "json" && e.Size < 200_000))
        {
            try
            {
                await using var s = await loc.Source.OpenReadAsync(loc.Root, j, ct);
                if (s == null) continue;
                using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
                var r = doc.RootElement;
                if (r.TryGetProperty("title", out var t) && r.TryGetProperty("photoTakenTime", out var pt)
                    && pt.TryGetProperty("timestamp", out var ts) && long.TryParse(ts.GetString(), out var sec))
                    byKey[(PathUtil.Parent(j.Path), t.GetString()!.ToLowerInvariant())] = DateTimeOffset.FromUnixTimeSeconds(sec);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { }
        }
        int n = 0;
        foreach (var e in all)
            if (byKey.TryGetValue((PathUtil.Parent(e.Path), e.LowerName), out var d)) { e.Taken = d; n++; }
        return n;
    }

    internal static HashSet<string> DominantHashes(IReadOnlyCollection<FileEntry> entries)
    {
        var count = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
            foreach (var k in e.Hashes.Keys)
                count[k] = count.GetValueOrDefault(k) + 1;
        var min = Math.Max(1, entries.Count * 0.5);
        return count.Where(kv => kv.Value >= min).Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool Close(DateTimeOffset? a, DateTimeOffset? b, int tol) =>
        a.HasValue && b.HasValue && Math.Abs((a.Value - b.Value).TotalSeconds) <= tol;

    private static FileEntry Closest(FileEntry a, IEnumerable<FileEntry> c) => c.MinBy(b =>
        a.Date.HasValue && b.Date.HasValue ? Math.Abs((a.Date.Value - b.Date.Value).TotalSeconds) : double.MaxValue)!;

    // ---------------------------------------------------------------- CERCA

    public async Task<SearchResult> SearchAsync(Location src, Location dst, AnalysisOptions o,
        IProgress<string>? progress, CancellationToken ct)
    {
        var A = await LoadAsync(src, o, true, progress, ct);
        // i dati delle app si riconoscono dall'elenco intero, prima dei filtri
        var apps = src.Source.Id == "gdrive" || src.Source is RcloneSource { RemoteType: "drive" }
            ? FolderRules.DetectApps(_unfiltered.Select(f => new FileEntry { Path = PathUtil.Combine(src.Root, f.Path) })) : [];
        // In destinazione considero tutto, senza filtro dimensione: un file può essere ovunque.
        var B = await LoadAsync(dst, o, false, progress, ct);
        progress?.Report("Confronto in corso…");
        var r = Match(src, dst, A, B, o);
        r.AppFolders = apps;
        int known = ApplyKnownHashes(r);
        if (known > 0) progress?.Report($"{known:N0} file già verificati in passato e non cambiati: non serve rileggerli.");
        if (o.Verify) r.PendingVerify = PlanSearchVerify(r, A, B, o);
        if (r.PendingVerify == null) await FillDatesAsync(r, progress, ct);
        SimilarFinder.Run(r);
        return r;
    }

    /// <summary>Se la sorgente locale sta in una cartella «OneDrive», il suo percorso nel cloud.</summary>
    internal static string? SyncedPrefix(Location src, Location dst)
    {
        if (src.Source.IsRemote || !(dst.Source.Id == "onedrive" || dst.Source is RcloneSource { RemoteType: "onedrive" })) return null;
        var parts = PathUtil.Normalize(src.Root).Split('/');
        var i = Array.FindIndex(parts, s => s.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : string.Join('/', parts.Skip(i + 1));
    }

    internal static SearchResult Match(Location src, Location dst, List<FileEntry> A, List<FileEntry> B, AnalysisOptions o)
    {
        var r = new SearchResult { Source = src, Destination = dst, DestinationCount = B.Count };
        var bySize = B.GroupBy(b => b.Size).ToDictionary(g => g.Key, g => g.ToList());
        r.DestinationIndex = bySize;
        var byName = B.GroupBy(b => b.LowerName).ToDictionary(g => g.Key, g => g.ToList());
        var common = DominantHashes(A);
        common.IntersectWith(DominantHashes(B));
        int tol = o.DateToleranceSeconds;

        // Stessa sorgente (es. Takeout e Rullino entrambi su OneDrive): un file non deve mai trovare se stesso.
        r.SameSource = src.Source.Id == dst.Source.Id;
        var pre = r.SameSource ? null : SyncedPrefix(src, dst);
        r.SetOverlapRules(pre);
        if (r.SameSource)
        {
            r.Notes.Add("Sorgente e destinazione sono lo stesso drive: ogni file viene confrontato solo con gli altri file, mai con se stesso. Sono cancellabili solo i file con una copia fuori dalla cartella sorgente; per le copie al suo interno usa Doppioni.");
        }
        else if (pre != null)
        {
            // cartella del PC sincronizzata con OneDrive: il file sul PC e quello nel cloud sono lo stesso file
            r.Notes.Add("La cartella del PC è sincronizzata con OneDrive: cancellare un file lì lo cancella anche dal cloud. Conta solo una copia in un'altra cartella.");
        }

        // Percorsi duplicati nella sorgente (possibili su Google Drive): non sono esportabili in modo univoco.
        foreach (var g in A.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            foreach (var x in g) { x.SamePath = true; r.AmbiguousSources.Add(x); }
        if (r.AmbiguousSources.Count > 0)
            r.Notes.Add($"{r.AmbiguousSources.Count} file hanno lo stesso nome di un altro file nella stessa cartella. Nelle liste esportate non compaiono, perché il percorso non basta a distinguerli.");

        foreach (var a in A)
        {
            var sameSize = (bySize.GetValueOrDefault(a.Size) ?? []).Where(b => !r.IsSelf(a, b)).ToList();
            var sameName = sameSize.Where(b => b.LowerName == a.LowerName).ToList();
            var nameAny = (byName.GetValueOrDefault(a.LowerName) ?? []).Where(b => !r.IsSelf(a, b)).ToList();

            // File vuoti: tutti hanno lo stesso hash, quindi conta solo il nome.
            if (a.Size == 0)
            {
                r.Rows.Add(sameName.Count > 0
                    ? new MatchRow { Status = MatchStatus.NameSize, Source = a, Match = sameName[0] }
                    : new MatchRow { Status = MatchStatus.Missing, Source = a });
                continue;
            }

            FileEntry? hashMatch = null;
            string? hashUsedForA = null;
            foreach (var h in common)
            {
                if (!a.Hashes.TryGetValue(h, out var ha)) continue;
                hashUsedForA ??= h;
                hashMatch = sameSize.Where(b => b.Hashes.TryGetValue(h, out var hb) && hb == ha)
                    .OrderBy(r.InSource).ThenBy(b => b.LowerName != a.LowerName).FirstOrDefault();
                if (hashMatch != null) break;
            }
            if (hashMatch != null)
            {
                r.Rows.Add(new MatchRow { Status = MatchStatus.IdenticalHash, Source = a, Match = hashMatch });
                continue;
            }
            // Conclusione "non esiste copia identica" solo se TUTTI i candidati hanno l'hash confrontabile.
            bool allHashed = hashUsedForA != null && sameSize.All(b => b.Hashes.ContainsKey(hashUsedForA));
            if (allHashed)
            {
                if (sameName.Count > 0)
                    r.Rows.Add(new MatchRow { Status = MatchStatus.ContentDifferent, Source = a, Match = Closest(a, sameName) });
                else if (nameAny.Count > 0)
                    r.Rows.Add(new MatchRow { Status = MatchStatus.NameOnly, Source = a, Match = Closest(a, nameAny) });
                else
                    r.Rows.Add(new MatchRow { Status = MatchStatus.Missing, Source = a });
                continue;
            }
            if (sameName.Count > 0)
            {
                var b = Closest(a, sameName);
                r.Rows.Add(new MatchRow { Status = Close(a.Date, b.Date, tol) ? MatchStatus.NameSizeDate : MatchStatus.NameSize, Source = a, Match = b });
            }
            else if (sameSize.Count > 0)
            {
                var b = Closest(a, sameSize);
                r.Rows.Add(new MatchRow { Status = Close(a.Date, b.Date, tol) ? MatchStatus.RenamedSizeDate : MatchStatus.SizeOnly, Source = a, Match = b });
            }
            else if (nameAny.Count > 0)
                r.Rows.Add(new MatchRow { Status = MatchStatus.NameOnly, Source = a, Match = Closest(a, nameAny) });
            else
                r.Rows.Add(new MatchRow { Status = MatchStatus.Missing, Source = a });
        }
        r.HashUsed = HashTypes.Pick(common);
        if (r.HashUsed != null) r.Verified = true;
        return r;
    }

    internal static VerifyPlan? PlanSearchVerify(SearchResult r, List<FileEntry> A, List<FileEntry> B, AnalysisOptions o)
    {
        var todo = r.Rows.Where(x => x.Status is MatchStatus.NameSizeDate or MatchStatus.NameSize
            or MatchStatus.RenamedSizeDate or MatchStatus.SizeOnly).ToList();
        if (o.VerifyOnlySameName) todo = todo.Where(x => x.Status is MatchStatus.NameSizeDate or MatchStatus.NameSize).ToList();
        todo = todo.Where(x => x.Source.Size > 0).ToList();
        // degli archivi si mappano tutti i file, anche quelli senza un possibile gemello
        bool mapAll = r.Source.Source is ISequentialSource;
        if (todo.Count == 0 && !mapAll) return null;

        var tA = DominantHashes(A);
        var tB = DominantHashes(B);
        // preferisco un hash che la destinazione ha già (si scarica solo la sorgente)
        string htype = HashTypes.Pick(tB.Where(h => HashTypes.Computable.Contains(h)))
                       ?? HashTypes.Pick(tA.Where(h => HashTypes.Computable.Contains(h)))
                       ?? HashTypes.Md5;

        var plan = new VerifyPlan { HashType = htype };
        var seenB = new HashSet<FileEntry>(ReferenceEqualityComparer.Instance);
        foreach (var row in todo)
        {
            if (!row.Source.Hashes.ContainsKey(htype)) plan.NeedA.Add(row.Source);
            // ogni candidato senza quell'hash va calcolato, altrimenti la verifica non può escluderlo
            foreach (var b in r.DestinationIndex.GetValueOrDefault(row.Source.Size) ?? [])
                if (!r.IsSelf(row.Source, b) && !b.Hashes.ContainsKey(htype) && seenB.Add(b)) plan.NeedB.Add(b);
        }
        if (mapAll)
        {
            var order = r.Rows.Select(x => x.Source).Where(f => f.Size > 0 && !f.Hashes.ContainsKey(htype)).ToList();
            plan.NeedA.Clear();
            plan.NeedA.AddRange(order);
        }
        return plan.IsEmpty ? null : plan;
    }

    public async Task VerifySearchAsync(SearchResult r, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var plan = r.PendingVerify ?? throw new InvalidOperationException("Niente da verificare.");
        await ComputeAsync(r.Source, plan.NeedA, plan.HashType, progress, ct);
        await ComputeAsync(r.Destination, plan.NeedB, plan.HashType, progress, ct);
        ApplySearchVerify(r, plan.HashType);
        await FillDatesAsync(r, null, ct);
        SimilarFinder.Run(r);
        int unread = plan.NeedA.Concat(plan.NeedB).Count(f => !f.Hashes.ContainsKey(plan.HashType));
        if (unread > 0)
            r.Notes.Add($"{unread} file non sono stati letti per intero (cavo o rete interrotti): restano non verificati e fuori dai cancellabili. Ripeti l'analisi.");
        r.PendingVerify = null;
        r.Verified = true;
        r.HashUsed = plan.HashType;
    }

    /// <summary>Data di scatto per i file che non la portano nel nome: serve per i mesi e per Anno/Mese.</summary>
    private async Task FillDatesAsync(SearchResult r, IProgress<string>? progress, CancellationToken ct)
    {
        if (r.Source.Source is not IDateSource d) return;
        var todo = new List<FileEntry>();
        foreach (var f in r.Rows.Select(x => x.Source)
                     // dagli zip sul PC si leggono tutte: è la data con cui Google Foto mostra la foto
                     .Where(f => f.Taken == null && (!r.Source.Source.IsRemote || PhotoDates.FromName(f.Name) == null)))
            if (long.TryParse(_hashes?.Get(r.Source, f, "scatto"), out var s)) f.Taken = DateTimeOffset.FromUnixTimeSeconds(s); else todo.Add(f);
        if (todo.Count == 0) return;
        progress?.Report($"Leggo le date di scatto di {todo.Count:N0} file…");
        try
        {
            foreach (var (f, t) in await d.DatesAsync(r.Source.Root, todo, progress, ct)) { f.Taken = t; _hashes?.Put(r.Source, f, "scatto", t.ToUnixTimeSeconds().ToString()); }
            _hashes?.Save();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NetworkException or DriveApiException or IOException)
        { r.Notes.Add("Non sono riuscito a leggere tutte le date di scatto: qualche file risulta senza mese."); }
    }

    /// <summary>Usa le impronte calcolate nelle analisi precedenti.</summary>
    private int ApplyKnownHashes(SearchResult r)
    {
        if (_hashes == null) return 0;
        int known = 0;
        foreach (var type in HashTypes.Computable)
        {
            int found = 0;
            foreach (var row in r.Rows.Where(x => (x.Match != null || r.Source.Source is ISequentialSource) && !x.Source.Hashes.ContainsKey(type)))
                if (_hashes.TryFill(r.Source, row.Source, type)) found++;
            if (found == 0) continue;
            known += found;
            ApplySearchVerify(r, type);
            r.HashUsed ??= type;
        }
        return known;
    }

    internal static void ApplySearchVerify(SearchResult r, string htype)
    {
        foreach (var row in r.Rows)
        {
            if (row.Status is not (MatchStatus.NameSizeDate or MatchStatus.NameSize or MatchStatus.RenamedSizeDate or MatchStatus.SizeOnly))
                continue;
            if (row.Source.Size == 0 || !row.Source.Hashes.TryGetValue(htype, out var ha)) continue;
            var all = (r.DestinationIndex.GetValueOrDefault(row.Source.Size) ?? []).Where(b => !r.IsSelf(row.Source, b)).ToList();
            var match = all.Where(b => b.Hashes.TryGetValue(htype, out var hb) && hb == ha)
                .OrderBy(r.InSource).ThenBy(b => b.LowerName != row.Source.LowerName).FirstOrDefault();
            if (match != null) { row.Status = MatchStatus.IdenticalHash; row.Match = match; continue; }
            // "diverso" o "mancante" solo se tutti i candidati sono stati verificati
            if (all.Count > 0 && all.All(b => b.Hashes.ContainsKey(htype)))
            {
                if (row.Status is MatchStatus.NameSizeDate or MatchStatus.NameSize) row.Status = MatchStatus.ContentDifferent;
                else { row.Status = MatchStatus.Missing; row.Match = null; }
            }
        }
    }

    /// <summary>Calcola le impronte mancanti, a gruppi: se ci si ferma a metà, quelle già calcolate restano salvate.</summary>
    private async Task ComputeAsync(Location loc, List<FileEntry> files, string htype,
        IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var todo = files.Where(f => _hashes?.TryFill(loc, f, htype) != true).OrderByDescending(f => f.Size).ToList();
        // dentro un archivio conviene andare in ordine
        if (loc.Source is ISequentialSource) todo = files.Where(f => !f.Hashes.ContainsKey(htype)).ToList();
        long total = todo.Sum(f => f.Size), done = 0;
        int n = 0;
        while (n < todo.Count)
        {
            ct.ThrowIfCancellationRequested();
            var group = new List<FileEntry>();
            long bytes = 0;
            foreach (var f in todo.Skip(n).Take(40))
            {
                if (group.Count > 0 && bytes + f.Size > 1L << 30) break;
                group.Add(f);
                bytes += f.Size;
            }
            int n0 = n;
            long done0 = done;
            var p = progress == null ? null : new Relay(x => progress.Report(new HashProgress(n0 + x.FilesDone, todo.Count, done0 + x.BytesDone, total, x.Current)));
            Dictionary<FileEntry, string> hashes;
            try { hashes = await loc.Source.ComputeHashesAsync(loc.Root, group, htype, p, ct); }
            // telefono scollegato dopo i primi gruppi: tengo quanto già verificato, il resto risulta "non letto"
            catch (InvalidOperationException) when (n > 0) { break; }
            foreach (var (f, h) in hashes)
            {
                _hashes?.Put(loc, f, htype, h);
                f.Hashes[htype] = h;
            }
            if (hashes.Count > 0) _hashes?.Save();
            n += group.Count;
            done += bytes;
        }
    }

    private sealed class Relay(Action<HashProgress> f) : IProgress<HashProgress> { public void Report(HashProgress v) => f(v); }

    // ---------------------------------------------------------------- CONFRONTA

    public async Task<CompareResult> CompareAsync(Location a, Location b, AnalysisOptions o,
        IProgress<string>? progress, CancellationToken ct)
    {
        var A = await LoadAsync(a, o, true, progress, ct);
        var B = await LoadAsync(b, o, true, progress, ct);
        var r = CompareLists(a, b, A, B, o);
        if (o.Verify) r.PendingVerify = PlanCompareVerify(r, A, B);
        return r;
    }

    internal static CompareResult CompareLists(Location la, Location lb, List<FileEntry> A, List<FileEntry> B, AnalysisOptions o)
    {
        var r = new CompareResult { A = la, B = lb };
        var ga = A.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var gb = B.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var common = DominantHashes(A);
        common.IntersectWith(DominantHashes(B));
        foreach (var (key, la2) in ga)
        {
            var lb2 = gb.GetValueOrDefault(key);
            if (la2.Count > 1 || lb2 is { Count: > 1 })
            {
                // percorso duplicato: non si sa quale file corrisponde a quale, nessun file viene scartato
                foreach (var a in la2) r.Rows.Add(new CompareRow { Status = CompareStatus.Ambiguous, A = a });
                foreach (var b in lb2 ?? []) r.Rows.Add(new CompareRow { Status = CompareStatus.Ambiguous, B = b });
                continue;
            }
            var x = la2[0];
            if (lb2 == null) { r.Rows.Add(new CompareRow { Status = CompareStatus.OnlyInA, A = x }); continue; }
            var y = lb2[0];
            CompareStatus st;
            if (x.Size != y.Size) st = CompareStatus.SizeDifferent;
            else if (common.FirstOrDefault(h => x.Hashes.ContainsKey(h) && y.Hashes.ContainsKey(h)) is { } h)
                st = x.Hashes[h] == y.Hashes[h] ? CompareStatus.SameHash : CompareStatus.ContentDifferent;
            else st = Close(x.ModTime, y.ModTime, o.DateToleranceSeconds) ? CompareStatus.SameSizeDate : CompareStatus.SameSize;
            r.Rows.Add(new CompareRow { Status = st, A = x, B = y });
        }
        foreach (var (key, lb2) in gb)
            if (!ga.ContainsKey(key))
                foreach (var y in lb2)
                    r.Rows.Add(new CompareRow { Status = lb2.Count > 1 ? CompareStatus.Ambiguous : CompareStatus.OnlyInB, B = y });
        r.HashUsed = HashTypes.Pick(common);
        return r;
    }

    internal static VerifyPlan? PlanCompareVerify(CompareResult r, List<FileEntry> A, List<FileEntry> B)
    {
        var pairs = r.Rows.Where(x => x.Status is CompareStatus.SameSizeDate or CompareStatus.SameSize).ToList();
        if (pairs.Count == 0) return null;
        var htype = HashTypes.Pick(DominantHashes(B).Where(h => HashTypes.Computable.Contains(h)))
                    ?? HashTypes.Pick(DominantHashes(A).Where(h => HashTypes.Computable.Contains(h)))
                    ?? HashTypes.Md5;
        var plan = new VerifyPlan { HashType = htype };
        foreach (var p in pairs)
        {
            if (!p.A!.Hashes.ContainsKey(htype)) plan.NeedA.Add(p.A);
            if (!p.B!.Hashes.ContainsKey(htype)) plan.NeedB.Add(p.B);
        }
        return plan.IsEmpty ? null : plan;
    }

    public async Task VerifyCompareAsync(CompareResult r, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var plan = r.PendingVerify ?? throw new InvalidOperationException("Niente da verificare.");
        await ComputeAsync(r.A, plan.NeedA, plan.HashType, progress, ct);
        await ComputeAsync(r.B, plan.NeedB, plan.HashType, progress, ct);
        foreach (var p in r.Rows.Where(x => x.Status is CompareStatus.SameSizeDate or CompareStatus.SameSize))
            if (p.A!.Hashes.TryGetValue(plan.HashType, out var ha) && p.B!.Hashes.TryGetValue(plan.HashType, out var hb))
                p.Status = ha == hb ? CompareStatus.SameHash : CompareStatus.ContentDifferent;
        r.PendingVerify = null;
        r.Verified = true;
        r.HashUsed = plan.HashType;
    }

    // ---------------------------------------------------------------- DOPPIONI

    public async Task<DuplicatesResult> DuplicatesAsync(Location loc, AnalysisOptions o,
        IProgress<string>? progress, CancellationToken ct)
    {
        var E = await LoadAsync(loc, o, true, progress, ct);
        var r = new DuplicatesResult { Folder = loc };
        r.SizeCollisions.AddRange(E.Where(e => e.Size > 0).GroupBy(e => e.Size).Where(g => g.Count() > 1).Select(g => g.ToList()));
        var htype = HashTypes.Pick(DominantHashes(E));
        if (htype == null && o.Verify)
        {
            var plan = new VerifyPlan { HashType = HashTypes.Md5 };
            plan.NeedA.AddRange(r.SizeCollisions.SelectMany(g => g));
            if (!plan.IsEmpty) r.PendingVerify = plan;
        }
        BuildGroups(r, htype);
        return r;
    }

    public async Task VerifyDuplicatesAsync(DuplicatesResult r, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var plan = r.PendingVerify ?? throw new InvalidOperationException("Niente da verificare.");
        await ComputeAsync(r.Folder, plan.NeedA, plan.HashType, progress, ct);
        r.PendingVerify = null;
        r.Verified = true;
        BuildGroups(r, plan.HashType);
    }

    internal static void BuildGroups(DuplicatesResult r, string? htype)
    {
        r.Groups.Clear();
        r.HashUsed = htype;
        static (DateTimeOffset, int, string) Keep(FileEntry e) => (e.ModTime ?? DateTimeOffset.MaxValue, e.Path.Length, e.Path);
        foreach (var g in r.SizeCollisions)
        {
            IEnumerable<IGrouping<string, FileEntry>> sub = htype != null
                ? g.Where(e => e.Hashes.ContainsKey(htype)).GroupBy(e => e.Hashes[htype])
                : g.GroupBy(e => e.LowerName);
            foreach (var s in sub.Where(s => s.Count() > 1))
                r.Groups.Add(new DuplicateGroup
                {
                    Criterion = htype != null ? "hash " + htype : "nome + dimensione",
                    Files = s.OrderBy(Keep).ToList(),
                });
        }
        r.Groups.Sort((x, y) => y.Wasted.CompareTo(x.Wasted));
    }
}

public static class Format
{
    private static readonly System.Globalization.CultureInfo It = new("it-IT");

    public static string Bytes(long n)
    {
        double v = n;
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        int i = 0;
        while (Math.Abs(v) >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{n.ToString("N0", It)} B" : $"{v.ToString(v >= 100 ? "N0" : "N1", It)} {u[i]}";
    }

    public static string Date(DateTimeOffset? d) => d?.ToLocalTime().ToString("dd/MM/yyyy HH:mm", It) ?? "";

    public static string Count(int n) => n.ToString("N0", It);

    public static long ParseSize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        var m = System.Text.RegularExpressions.Regex.Match(s.Trim(), @"^([\d.,]+)\s*([KMGT]?)i?B?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) throw new FormatException($"Dimensione non valida: {s}");
        var num = double.Parse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
        long mult = m.Groups[2].Value.ToUpperInvariant() switch
        {
            "K" => 1L << 10, "M" => 1L << 20, "G" => 1L << 30, "T" => 1L << 40, _ => 1,
        };
        return (long)(num * mult);
    }
}
