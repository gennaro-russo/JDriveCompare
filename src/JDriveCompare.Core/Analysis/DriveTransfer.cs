using System.Collections.Concurrent;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public sealed class TransferOptions
{
    /// <summary>Dopo la copia verificata toglie l'originale (nel cestino).</summary>
    public bool Move { get; init; }
    public required TargetChoice Target { get; init; }
    /// <summary>Copia anche i file che nella destinazione ci sono già, identici, in un'altra cartella.</summary>
    public bool EvenIfPresent { get; init; }
}

public sealed record TransferOutcome(int Requested, int Copied, int AlreadyThere, int Removed, long Bytes, List<(MatchRow Row, string Why)> Kept);

/// <summary>
/// Porta i file da un drive all'altro. Ogni file viene scaricato, controllato con l'impronta del drive di origine, caricato
/// e ricontrollato con quella del drive di destinazione. L'originale si tocca solo dopo, e solo se si è chiesto di spostare.
/// </summary>
public static class DriveTransfer
{
    public static bool IsAvailable(SearchResult r) => r.Source.Source is IFileFetcher && r.Destination.Source is IFileStore { CanStore: true }
        && r.Source.Source.Id != r.Destination.Source.Id && r.Source.Source is not PhoneUsbSource;

    public static async Task<TransferOutcome> RunAsync(SearchResult r, IReadOnlyCollection<MatchRow> rows, TransferOptions o, string tempDir, string logDir,
        ConnectionManager? net, IProgress<string>? log, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        if (!IsAvailable(r)) throw new InvalidOperationException("Tra questi due drive l'app non può copiare.");
        var fetch = (IFileFetcher)r.Source.Source;
        var store = (IFileStore)r.Destination.Source;
        if (o.Move && r.Source.Source is not IFileDeleter { CanDelete: true }) throw new InvalidOperationException("Da questa sorgente l'app non può togliere gli originali: scegli «Copia».");

        async Task<T> Net<T>(Func<CancellationToken, Task<T>> f, string what) => net != null ? await net.RunAsync(f, what, log, ct) : await f(ct);
        Task Net0(Func<CancellationToken, Task> f, string what) => Net(async c => { await f(c); return true; }, what);

        if (o.Target.Problem() is { } bad) throw new InvalidOperationException(bad);
        long total = rows.Sum(x => x.Source.Size);
        if (await Net(store.FreeSpaceAsync, "il controllo dello spazio") is { } space && space < total + (200L << 20))
            throw new InvalidOperationException($"Su {r.Destination.Source.DisplayName} restano {Format.Bytes(space)}, ne servono {Format.Bytes(total)}. Libera spazio o filtra meno file.");

        log?.Report("Rileggo le due parti prima di cominciare…");
        var dst = await Net(c => r.Destination.Source.ListFilesAsync("", new ListContext { ExcludedFolders = [] }, log, c), "la lettura della destinazione");
        var src = (await Net(c => r.Source.Source.ListFilesAsync(r.Source.Root, new ListContext { ExcludedFolders = [] }, log, c), "la lettura della sorgente"))
            .ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
        bool byId = SafeDelete.ById(r.Source.Source);
        var free = new FreePaths(dst);
        var byContent = new ConcurrentDictionary<(long, string), string>();
        foreach (var f in dst) foreach (var h in f.Hashes) byContent.TryAdd((f.Size, h.Key.ToLowerInvariant() + h.Value), f.Path);

        var kept = new List<(MatchRow, string)>();
        var good = new List<(MatchRow Row, string Path, FileEntry Copy)>();
        int n = 0, already = 0;
        long bytes = 0, copiedBytes = 0;
        var gate = new object();
        Directory.CreateDirectory(tempDir);
        foreach (var old in Directory.GetFiles(tempDir)) File.Delete(old); // resti di una copia interrotta
        Directory.CreateDirectory(logDir);
        var logFile = Path.Combine(logDir, $"{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        File.WriteAllText(logFile, "origine;byte;copia\n", new System.Text.UTF8Encoding(true));

        async Task One(MatchRow row, CancellationToken c)
        {
            var f = row.Source;
            var tmp = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + Path.GetExtension(f.Name));
            string? why = null;
            try
            {
                if (r.IsProtected(f)) { why = "è in una cartella protetta"; return; }
                if (SafeDelete.Locate(src, f, byId) is not { } now || !SafeDelete.Same(now, f)) { why = "nel frattempo è cambiato o non c'è più"; return; }
                if (new DriveInfo(Path.GetFullPath(tempDir)).AvailableFreeSpace < f.Size + (1L << 30)) { why = "poco spazio libero sul PC per la copia temporanea"; return; }
                await Net0(t => fetch.DownloadAsync(r.Source.Root, f, tmp, t), "la copia");
                var hash = await HashesAsync(tmp, c);
                if (new FileInfo(tmp).Length != f.Size || f.Hashes.Any(h => hash.TryGetValue(h.Key, out var v) && v != h.Value)) { why = "scaricato male: il contenuto non corrisponde"; return; }

                string? path = null;
                if (!o.EvenIfPresent) foreach (var h in hash) if (byContent.TryGetValue((f.Size, h.Key + h.Value), out path)) break;
                bool was = path != null;
                if (path == null)
                {
                    if (f.ModTime is { } t) File.SetLastWriteTimeUtc(tmp, t.UtcDateTime);
                    var probe = new FileEntry { Path = f.Path, Size = f.Size };
                    lock (gate) path = free.Take(o.Target.FolderFor(f), probe).Path;
                    await Net0(t => store.UploadAsync(tmp, path, t), "la copia");
                }
                // la copia vale solo se il drive di destinazione dichiara la stessa impronta
                FileEntry? there = null;
                for (int i = 0; i < 4; i++)
                {
                    if (i > 0) await Task.Delay(TimeSpan.FromSeconds(r.Destination.Source is RcloneSource ? 3 : 0), c);
                    there = await Net(t => store.StatAsync(path, t), "il controllo della copia");
                    if (there != null && there.Hashes.Keys.Any(hash.ContainsKey)) break;
                }
                if (there == null || there.Size != f.Size || !there.Hashes.Keys.Any(hash.ContainsKey) || there.Hashes.Any(h => hash.TryGetValue(h.Key, out var v) && v != h.Value))
                { why = "la copia non risulta identica: l'originale resta dov'è"; return; }
                foreach (var h in hash) byContent.TryAdd((f.Size, h.Key + h.Value), path);
                lock (gate)
                {
                    good.Add((row, path, there));
                    if (was) already++; else copiedBytes += f.Size;
                    File.AppendAllText(logFile, $"\"{r.Source.Display}/{f.Path}\";{f.Size};\"{path}\"\n");
                }
            }
            catch (OperationCanceledException) { why = "interrotto"; throw; }
            catch (Exception ex) when (ex is InvalidOperationException or NetworkException or IOException or UnauthorizedAccessException or DriveApiException) { why = ex.Message; }
            finally
            {
                try { File.Delete(tmp); } catch (IOException) { }
                lock (gate)
                {
                    if (why != null) kept.Add((row, why));
                    n++;
                    bytes += f.Size;
                    progress?.Report(new HashProgress(n, rows.Count, bytes, total, f.Path));
                }
            }
        }

        log?.Report($"Copio {rows.Count:N0} file ({Format.Bytes(total)})…");
        bool stopped = false;
        try
        {
            // i file piccoli in parallelo, i grandi uno alla volta per non riempire il disco
            // prima un file per contenuto, poi i suoi doppioni: così non si caricano due volte
            var small = rows.Where(x => x.Source.Size < 200L << 20).ToList();
            var first = small.DistinctBy(x => (x.Source.Size, x.Source.Hashes.GetValueOrDefault(HashTypes.Md5) ?? x.Source.Path + x.Source.Id)).ToHashSet();
            foreach (var part in new[] { small.Where(first.Contains), small.Where(x => !first.Contains(x)) })
                await Parallel.ForEachAsync(part, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (x, c) => await One(x, c));
            foreach (var x in rows.Where(x => x.Source.Size >= 200L << 20)) { ct.ThrowIfCancellationRequested(); await One(x, ct); }
        }
        catch (OperationCanceledException) { stopped = true; }

        // da qui in poi le righe riflettono ciò che è stato davvero copiato
        foreach (var (row, path, copy) in good)
        {
            // era già identico altrove e non è stato ricopiato: la riga resta com'era
            if (row.Status == MatchStatus.IdenticalHash && row.Match != null && PathUtil.Combine(r.Destination.Root, row.Match.Path).Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            row.CopiedTo = path;
            if (PathUtil.RelativeTo(path, r.Destination.Root) is not { Length: > 0 } rel) continue;
            row.Match = new FileEntry { Path = rel, Size = copy.Size, ModTime = copy.ModTime, Hashes = copy.Hashes };
            row.Status = MatchStatus.IdenticalHash;
            row.Similar = [];
        }
        int removed = 0;
        if (o.Move && good.Count > 0 && !stopped)
        {
            log?.Report("Copie verificate. Tolgo gli originali…");
            string? error = null;
            try { await ((IFileDeleter)r.Source.Source).DeleteAsync(r.Source.Root, good.Select(g => g.Row.Source).ToList(), progress, _ => { }, ct); }
            catch (Exception ex) when (ex is InvalidOperationException or NetworkException or IOException or OperationCanceledException) { error = ex is OperationCanceledException ? "interrotto" : ex.Message; }
            var after = (await Net(c => r.Source.Source.ListFilesAsync(r.Source.Root, new ListContext { ExcludedFolders = [] }, null, c), "il controllo finale")).ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
            var gone = good.Where(g => !SafeDelete.IsThere(after, g.Row.Source, byId)).Select(g => g.Row).ToHashSet();
            removed = gone.Count;
            kept.AddRange(good.Where(g => !gone.Contains(g.Row)).Select(g => (g.Row, "copiato, ma l'originale è ancora al suo posto" + (error != null ? ": " + error : ""))));
            r.Rows.RemoveAll(gone.Contains);
        }
        if (stopped) log?.Report("Interrotto: i file già copiati sono a posto, gli originali non sono stati toccati.");
        return new(rows.Count, good.Count - already, already, removed, copiedBytes, kept);
    }

    private static async Task<Dictionary<string, string>> HashesAsync(string file, CancellationToken ct)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in new[] { HashTypes.QuickXor, HashTypes.Md5, HashTypes.Sha1 })
        {
            await using var s = File.OpenRead(file);
            d[t] = await HashUtil.ComputeAsync(s, t, null, ct);
        }
        return d;
    }
}
