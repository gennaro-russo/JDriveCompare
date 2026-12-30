using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;

namespace JDriveCompare.Core.Sources;

/// <summary>I file si leggono in ordine: uno zip remoto scorre così in un'unica richiesta.</summary>
public interface ISequentialSource;

/// <summary>Sorgente che conosce la data di scatto senza aprire le foto.</summary>
public interface IDateSource
{
    /// <summary>Data di scatto per i file indicati; quelli senza dato restano fuori.</summary>
    Task<Dictionary<FileEntry, DateTimeOffset>> DatesAsync(string root, IReadOnlyList<FileEntry> files, IProgress<string>? progress, CancellationToken ct);
}

/// <summary>
/// Foto e video dentro gli archivi .zip di Google Takeout, letti senza estrarli né salvarli.
/// Il percorso di un file è «archivio.zip/percorso interno»; l'Id tiene l'identificativo e il percorso dell'archivio.
/// </summary>
public sealed partial class TakeoutZipSource(IFileSource inner, ConnectionManager? net = null)
    : IFileSource, IFileFetcher, IPreviewSource, ILinkSource, ISequentialSource, IDateSource
{
    public const string Prefix = "zip:";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, ZipArchive> _open = new();

    public IFileSource Inner => inner;
    public string Id => Prefix + inner.Id;
    public string DisplayName => "Takeout su " + inner.DisplayName;
    public bool IsRemote => inner.IsRemote;
    public string DisplayPath(string root) => "zip Takeout in " + inner.DisplayPath(root);
    public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct) => inner.ListFoldersAsync(path, ct);

    /// <summary>L'archivio che contiene il file, e il percorso al suo interno.</summary>
    public static (string Zip, string Inside) Split(FileEntry f)
    {
        var p = f.Id?.Split('\n');
        return p is { Length: 3 } ? (p[1], f.Path[(p[1].Length + 1)..]) : ("", f.Path);
    }

    [GeneratedRegex(@"^(?<s>takeout-.*?)-(?<n>\d{3})(?: ?\(\d+\))?\.zip$", RegexOptions.IgnoreCase)]
    private static partial Regex Part();

    /// <summary>Numeri saltati nella serie -001, -002… Se manca proprio l'ultimo non si può sapere.</summary>
    public static List<string> MissingParts(IEnumerable<string> names) => names.Select(n => Part().Match(n)).Where(m => m.Success)
        .GroupBy(m => m.Groups["s"].Value.ToLowerInvariant()).SelectMany(g =>
        {
            var have = g.Select(m => int.Parse(m.Groups["n"].Value)).ToHashSet();
            return Enumerable.Range(1, have.Max()).Where(i => !have.Contains(i)).Select(i => $"{g.First().Groups["s"].Value}-{i:000}.zip");
        }).ToList();

    /// <summary>Cartella del PC che contiene zip di Takeout e nessuna foto: vanno letti dentro.</summary>
    public static bool LooksLikeZips(string folder)
    {
        try
        {
            var n = Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)!).ToList();
            return n.Any(f => f.StartsWith("takeout", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                && !n.Any(f => MediaTypes.Extensions.Contains(Path.GetExtension(f).TrimStart('.')));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static bool IsGooglePhotos(string inside) =>
        inside.Split('/') is { Length: > 2 } p && (p[1].Equals("Google Foto", StringComparison.OrdinalIgnoreCase) || p[1].Equals("Google Photos", StringComparison.OrdinalIgnoreCase));

    private static FileEntry ZipOf(FileEntry f)
    {
        var p = f.Id!.Split('\n');
        return new FileEntry { Id = p[0].Length > 0 ? p[0] : null, Path = p[1], Size = long.Parse(p[2]) };
    }

    private async Task<ZipArchive> OpenAsync(string root, FileEntry zip, CancellationToken ct)
    {
        var key = root + "|" + zip.Path + "|" + zip.Size;
        if (_open.TryGetValue(key, out var z)) return z;
        if (inner is not ISeekableSource s) throw new InvalidOperationException("Da questa sorgente gli zip non si possono leggere.");
        try { return _open[key] = new ZipArchive(await s.OpenSeekableAsync(root, zip, ct), ZipArchiveMode.Read); }
        catch (InvalidDataException) { throw new InvalidOperationException($"«{zip.Name}» è rovinato o incompleto: riscaricalo da Google Takeout."); }
    }

    // gli archivi restano aperti tra un gruppo e l'altro; un accesso alla volta
    private async Task<T> UseAsync<T>(Func<Task<T>> f, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await Task.Run(f, ct); }
        finally { _gate.Release(); }
    }

    private void Forget() { foreach (var z in _open.Values) try { z.Dispose(); } catch (Exception) { } _open.Clear(); }

    public Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct) => UseAsync(async () =>
    {
        Forget();
        var all = await inner.ListFilesAsync(root, ctx, progress, ct);
        var zips = all.Where(f => f.Extension == "zip" && f.LowerName.StartsWith("takeout")).ToList();
        // cartella scelta a mano con archivi rinominati
        if (zips.Count == 0 && PathUtil.Normalize(root).Length > 0) zips = all.Where(f => f.Extension == "zip").ToList();
        if (zips.Count == 0)
            throw new InvalidOperationException(all.Any(f => f.LowerName.StartsWith("takeout") && f.Extension is "tgz" or "gz")
                ? "Gli archivi di Takeout sono in formato .tgz: rifai l'esportazione scegliendo .zip."
                : $"Nessun archivio «takeout-….zip» in {inner.DisplayPath(root)}. Se gli zip hanno un altro nome, scegli la cartella che li contiene.");
        if (MissingParts(zips.Select(z => z.Name)) is { Count: > 0 } gaps)
            ctx.Warnings.Add($"Mancano {gaps.Count} parti dell'esportazione ({string.Join(", ", gaps.Take(5))}{(gaps.Count > 5 ? "…" : "")}): scaricale e ripeti l'analisi prima di cancellare da Google Foto.");
        var res = new List<FileEntry>();
        int i = 0;
        foreach (var z in zips.OrderBy(z => z.Path, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Leggo l'indice di {z.Name} ({++i} di {zips.Count})…");
            ZipArchive a;
            try { a = await OpenAsync(root, z, ct); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException && !ConnectionManager.IsNetworkError(ex)) { ctx.Warnings.Add(ex.Message + " I suoi file non sono nell'analisi."); continue; }
            foreach (var e in a.Entries.Where(e => e.Name.Length > 0))
            {
                var f = new FileEntry { Path = z.Path + "/" + e.FullName, Size = e.Length, ModTime = e.LastWriteTime, Id = $"{z.Id}\n{z.Path}\n{z.Size}" };
                if (MediaTypes.Extensions.Contains(f.Extension)) res.Add(f);
            }
        }
        // un'esportazione può contenere anche Drive, Gmail e altro: qui interessa solo Google Foto
        var photos = res.Where(f => IsGooglePhotos(Split(f).Inside)).ToList();
        if (photos.Count > 0) res = photos;
        progress?.Report($"{zips.Count} archivi, {res.Count:N0} foto e video.");
        return res;
    }, ct);

    private async Task<Stream> EntryAsync(string root, FileEntry f, CancellationToken ct)
    {
        var z = ZipOf(f);
        var a = await OpenAsync(root, z, ct);
        return (a.GetEntry(f.Path[(z.Path.Length + 1)..]) ?? throw new InvalidOperationException("non è più nell'archivio")).Open();
    }

    public Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string hashType,
        IProgress<HashProgress>? progress, CancellationToken ct) => UseAsync(async () =>
    {
        var res = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance);
        long total = files.Sum(f => f.Size), done = 0;
        int n = 0;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            long read = 0;
            async Task<string> One(CancellationToken c)
            {
                read = 0;
                await using var s = await EntryAsync(root, f, c);
                return await HashUtil.ComputeAsync(s, hashType, b => { read += b; progress?.Report(new HashProgress(n, files.Count, done + read, total, f.Path)); }, c);
            }
            try
            {
                var h = net != null ? await net.RunAsync(One, "la lettura dell'archivio", null, ct) : await One(ct);
                if (read == f.Size) res[f] = h;
            }
            // archivio rovinato in quel punto, o rete assente troppo a lungo: il file resta non verificato
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or NetworkException or DriveApiException) { Forget(); }
            n++;
            done += f.Size;
        }
        return res;
    }, ct);

    public Task DownloadAsync(string root, FileEntry file, string localFile, CancellationToken ct) => UseAsync(async () =>
    {
        try
        {
            await using var s = await EntryAsync(root, file, ct);
            await using var o = File.Create(localFile);
            await s.CopyToAsync(o, ct);
        }
        catch (InvalidDataException) { Forget(); throw new InvalidOperationException("l'archivio è rovinato in questo punto"); }
        return true;
    }, ct);

    public async Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct)
    {
        var ms = new MemoryStream();
        await UseAsync(async () => { await using var s = await EntryAsync(root, file, ct); await s.CopyToAsync(ms, ct); return true; }, ct);
        ms.Position = 0;
        return ms;
    }

    public async Task<FilePreview?> PreviewAsync(string root, FileEntry file, CancellationToken ct)
    {
        if (TextPreview.ImageMime(file) is not { } mime) return null;
        using var s = (MemoryStream)(await OpenReadAsync(root, file, ct))!;
        return new FilePreview(s.ToArray(), mime) { Taken = file.Taken };
    }

    /// <summary>Apre l'archivio che contiene il file.</summary>
    public Task<string?> LinkAsync(string root, FileEntry file, bool folder, CancellationToken ct) =>
        inner is ILinkSource l ? l.LinkAsync(root, ZipOf(file), folder, ct) : Task.FromResult<string?>(null);

    // ---------------------------------------------------------------- date dai .json

    [GeneratedRegex(@"^(?<p>.+?\.(?:jpe?g|png|hei[cf]|gif|webp|bmp|tiff?|dng|raw|cr[23]|nef|arw|orf|rw2|srw|mp4|mov|m4v|avi|mkv|3g[p2]|mts|m2ts|wmv|webm|mpe?g))(?:\.s[a-z\-]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Side();
    [GeneratedRegex(@"\((\d+)\)$")]
    private static partial Regex Num();
    [GeneratedRegex(@"-(?:modificat[oa]|edited)$", RegexOptions.IgnoreCase)]
    private static partial Regex Edited();

    /// <summary>Da «IMG.jpg.supplemental-metadata(1).json» a («img.jpg», «1»): la foto a cui si riferisce.</summary>
    internal static (string Name, string N) SideKey(string json)
    {
        var s = json[..^5];
        var n = "";
        if (Num().Match(s) is { Success: true } m) (s, n) = (s[..m.Index], m.Groups[1].Value);
        return ((Side().Match(s) is { Success: true } x ? x.Groups["p"].Value : s).ToLowerInvariant(), n);
    }

    internal static bool IsEdited(string photo) => Edited().IsMatch(Num().Replace(Path.GetFileNameWithoutExtension(photo), ""));

    /// <summary>Da «IMG(1).jpg» a («img.jpg», «1»). Le foto modificate usano il file dell'originale.</summary>
    internal static (string Name, string N) PhotoKey(string photo)
    {
        int d = photo.LastIndexOf('.');
        var (stem, ext) = d > 0 ? (photo[..d], photo[d..]) : (photo, "");
        var n = "";
        if (Num().Match(stem) is { Success: true } m) (stem, n) = (stem[..m.Index], m.Groups[1].Value);
        return ((Edited().Replace(stem, "") + ext).ToLowerInvariant(), n);
    }

    public Task<Dictionary<FileEntry, DateTimeOffset>> DatesAsync(string root, IReadOnlyList<FileEntry> files, IProgress<string>? progress, CancellationToken ct) => UseAsync(async () =>
    {
        // la foto e il suo .json possono stare in due archivi diversi: si confronta il percorso interno
        var side = new Dictionary<(string, string, string), ZipArchiveEntry>();
        var cut = new Dictionary<string, List<(string Name, string N, ZipArchiveEntry E)>>();
        foreach (var z in files.Select(ZipOf).DistinctBy(z => z.Path))
            foreach (var e in (await OpenAsync(root, z, ct)).Entries.Where(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && e.Length < 200_000))
            {
                var (name, n) = SideKey(e.Name);
                var dir = PathUtil.Parent(e.FullName).ToLowerInvariant();
                side.TryAdd((dir, name, n), e);
                // Google taglia i nomi lunghi, anche a metà del nome della foto
                if (e.Name.Length >= 45) { if (!cut.TryGetValue(dir, out var l)) cut[dir] = l = []; l.Add((name, n, e)); }
            }
        var res = new Dictionary<FileEntry, DateTimeOffset>(ReferenceEqualityComparer.Instance);
        int i = 0;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if (++i % 200 == 0) progress?.Report($"Leggo le date di scatto: {i:N0} di {files.Count:N0}…");
            var (name, n) = PhotoKey(f.Name);
            var dir = PathUtil.Parent(f.Path[(ZipOf(f).Path.Length + 1)..]).ToLowerInvariant();
            if (!side.TryGetValue((dir, name, n), out var e))
                e = cut.GetValueOrDefault(dir)?.Where(x => x.N == n && x.Name.Length >= 30 && name.StartsWith(x.Name)).Select(x => x.E).FirstOrDefault();
            if (e == null) continue;
            try
            {
                using var s = e.Open();
                using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("photoTakenTime", out var pt) && pt.TryGetProperty("timestamp", out var ts) && long.TryParse(ts.ToString(), out var sec))
                    res[f] = DateTimeOffset.FromUnixTimeSeconds(sec);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { }
        }
        return res;
    }, ct);
}
