using System.Diagnostics;
using System.Text;
using System.Text.Json;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;

namespace JDriveCompare.Core.Sources;

public sealed record RcloneRemote(string Name, string Type)
{
    public string Description => Type switch
    {
        "drive" => "Google Drive",
        "onedrive" => "OneDrive",
        "local" => "Cartella locale",
        "alias" => "Alias",
        _ => Type,
    };
}

/// <summary>
/// Sorgente basata su rclone (Windows). remote = nome del remote configurato (es. "gdrive"),
/// oppure null per una cartella locale del PC.
/// </summary>
public sealed class RcloneSource : IFileSource, IFileDeleter, IFileFetcher, IFileStore, IFileMover, IWriteAccess, IPreviewSource, ILinkSource, IByIdSource, IQuotaSource, ISeekableSource
{
    public Task<Stream> OpenSeekableAsync(string root, FileEntry file, CancellationToken ct) =>
        _remote == null ? Task.FromResult<Stream>(File.OpenRead(Full(root, file.Path)))
        : Previews is ISeekableSource s && !string.IsNullOrEmpty(file.Id) ? s.OpenSeekableAsync(root, file, ct)
        : throw new InvalidOperationException("Da questo drive gli zip non si possono leggere.");

    // su Google Drive due file possono avere lo stesso nome nella stessa cartella: rclone non li distingue, l'API sì
    private GoogleDriveSource? Google => Previews as GoogleDriveSource;
    public bool ById => RemoteType == "drive" && Google != null;
    private bool UseId(FileEntry f) => ById && f.SamePath && !string.IsNullOrEmpty(f.Id);

    /// <summary>API del servizio per le anteprime (facoltativa).</summary>
    public IPreviewSource? Previews { get; init; }
    private string Full(string root, string path) => _remote != null ? Target(PathUtil.Combine(root, path)) : System.IO.Path.GetFullPath(System.IO.Path.Combine(Target(root), path));

    private static InvalidOperationException ReadOnlyError() => new("il collegamento a Google Drive è in sola lettura: premi «Consenti all'app di modificare»");
    private static bool IsPermission(string m) => m.Contains("insufficient", StringComparison.OrdinalIgnoreCase) || m.Contains("ermission") || m.Contains("scope", StringComparison.OrdinalIgnoreCase);

    // ---- scaricare e caricare

    public Task DownloadAsync(string root, FileEntry file, string localFile, CancellationToken ct) =>
        UseId(file) ? Google!.DownloadAsync(file, localFile, ct) : _rc.RunAsync(["copyto", Full(root, file.Path), localFile, .. RcloneRunner.NetFlags], ct);

    public bool CanStore => _remote != null;

    public Task UploadAsync(string localFile, string path, CancellationToken ct) =>
        _rc.RunAsync(["copyto", "--ignore-existing", localFile, Full("", path), .. RcloneRunner.NetFlags], ct);

    public async Task<FileEntry?> StatAsync(string path, CancellationToken ct)
    {
        var (o, e, x) = await _rc.RunRawAsync(["lsjson", "--stat", "--hash", "--no-mimetype", Full("", path), .. RcloneRunner.NetFlags], ct);
        if (x is 3 or 4) return null;
        if (x != 0)
            throw ConnectionManager.IsNetworkErrorText(e) ? new NetworkException(RcloneRunner.Summarize(e)) : new InvalidOperationException("Errore di rclone: " + RcloneRunner.Summarize(e));
        return ParseLsjson("[" + o + "]").FirstOrDefault();
    }

    public async Task<long?> FreeSpaceAsync(CancellationToken ct) => (await QuotaAsync(ct))?.Free;

    public async Task<DriveQuota?> QuotaAsync(CancellationToken ct)
    {
        if (_remote == null) return null;
        try
        {
            using var d = JsonDocument.Parse(await _rc.RunAsync(["about", _remote + ":", "--json"], ct));
            long? N(string n) => d.RootElement.TryGetProperty(n, out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : null;
            return new(N("total"), N("used"), N("free"), N("trashed"), N("other"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException) { return null; }
    }

    // ---- spostare dentro lo stesso drive

    public bool CanMove => _remote != null;

    public async Task MoveAsync(IReadOnlyList<MoveOp> moves, Action<MoveOp, string?> done, CancellationToken ct)
    {
        if (Incremental is { CanMove: true } && !_incrementalFailed) { await Incremental.MoveAsync(moves, done, ct); return; }
        await Parallel.ForEachAsync(moves, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (m, c) =>
        {
            try
            {
                await _rc.RunAsync(["moveto", "--ignore-existing", Full("", m.File.Path), Full("", m.To), .. RcloneRunner.NetFlags], c);
                done(m, null);
            }
            catch (InvalidOperationException ex) { done(m, ex.Message); }
        });
    }

    // ---- permessi

    public async Task<bool> IsReadOnlyAsync(CancellationToken ct) => RemoteType == "drive" && (await ScopeAsync(ct)).Contains("readonly");

    // legge solo l'ambito: il resto della configurazione contiene l'accesso e non va mai riportato
    private async Task<string> ScopeAsync(CancellationToken ct)
    {
        try
        {
            using var d = JsonDocument.Parse(await _rc.RunAsync(["config", "dump"], ct));
            return d.RootElement.TryGetProperty(_remote!, out var r) && r.TryGetProperty("scope", out var s) ? s.GetString() ?? "" : "";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return ""; }
    }

    public async Task GrantWriteAsync(CancellationToken ct)
    {
        if (RemoteType != "drive") return;
        var old = await ScopeAsync(ct);
        try { await _rc.RunAsync(["config", "update", _remote!, "scope", "drive", "config_is_local", "true"], ct); }
        catch (Exception)
        {
            // accesso non concesso: si torna com'era, senza richiedere un nuovo accesso
            if (old.Length > 0) await _rc.RunAsync(["config", "update", _remote!, "scope", old, "config_refresh_token", "false"], CancellationToken.None, allowFail: true);
            throw;
        }
    }

    // ---- anteprime

    public async Task<FilePreview?> PreviewAsync(string root, FileEntry file, CancellationToken ct)
    {
        FilePreview? p = null;
        if (Previews != null)
            try { p = await Previews.PreviewAsync(root, file, ct); }
            catch (Exception ex) when (ex is DriveApiException or InvalidOperationException or JsonException or HttpRequestException) { }
        if (p?.Image != null) return p;
        // niente miniatura dal servizio: si legge il file, se il formato si può mostrare e non è enorme
        var mime = TextPreview.ImageMime(file);
        if (mime == null && !TextPreview.IsText(file)) return p;
        var bytes = await _rc.RunBytesAsync(["cat", Full(root, file.Path)], ct);
        p ??= new FilePreview(null);
        return mime != null ? p with { Image = bytes, Mime = mime } : p with { Text = TextPreview.Read(bytes) };
    }

    public async Task<string?> LinkAsync(string root, FileEntry file, bool folder, CancellationToken ct)
    {
        if (_remote == null) return "mostra:" + Full(root, file.Path);
        return Previews is ILinkSource l ? await l.LinkAsync(root, file, folder, ct) : null;
    }

    /// <summary>Sposta un file locale nel Cestino di Windows (fornito dall'app Windows).</summary>
    public Action<string>? LocalTrash { get; init; }

    // solo dove esiste un cestino
    public bool CanDelete => _remote == null ? LocalTrash != null : RemoteType is "onedrive" or "drive";
    public bool IsPermanent => false;
    public string TrashNote => _remote == null ? "I file vanno nel Cestino di Windows."
        : RemoteType == "drive" ? "I file vanno nel Cestino di Google Drive, da cui spariscono dopo 30 giorni. Lo spazio si libera svuotandolo."
        : "I file vanno nel Cestino di OneDrive, da cui si recuperano di norma entro 30 giorni.";

    public async Task DeleteAsync(string root, IReadOnlyList<FileEntry> files, IProgress<HashProgress>? progress, Action<FileEntry> confirmed, CancellationToken ct)
    {
        if (!CanDelete) throw new InvalidOperationException("Da questa sorgente l'app non può cancellare.");
        long total = files.Sum(f => f.Size), done = 0;
        int n = 0;
        // un file con lo stesso percorso di un altro non deve mai passare da rclone: cancellerebbe anche l'altro
        if (_remote != null && files.Any(f => f.SamePath && !UseId(f))) throw new InvalidOperationException("ci sono file con lo stesso nome nella stessa cartella e non posso distinguerli");
        foreach (var f in files.Where(UseId))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new HashProgress(n, files.Count, done, total, f.Path));
            try { await Google!.TrashAsync(f.Id!, ct); }
            catch (DriveApiException ex) { throw ex.Status == 403 && await IsReadOnlyAsync(ct) ? ReadOnlyError() : new InvalidOperationException(ex.Message); }
            n++;
            done += f.Size;
        }
        files = files.Where(f => !UseId(f)).ToList();
        int count = files.Count + n;
        foreach (var chunk in files.Chunk(_remote == null ? 1 : 50))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new HashProgress(n, count, done, total, chunk[0].Path));
            if (_remote == null)
                await Task.Run(() => LocalTrash!(System.IO.Path.GetFullPath(System.IO.Path.Combine(Target(root), chunk[0].Path))), ct);
            else
            {
                var list = System.IO.Path.GetTempFileName();
                try
                {
                    await File.WriteAllLinesAsync(list, chunk.Select(f => f.Path), new UTF8Encoding(false), ct);
                    var trash = RemoteType == "drive" ? "--drive-use-trash=true" : "--onedrive-hard-delete=false";
                    await _rc.RunAsync(["delete", trash, "--files-from-raw", list, .. RcloneRunner.NetFlags, Target(root)], ct);
                }
                catch (InvalidOperationException ex) when (IsPermission(ex.Message))
                {
                    throw ReadOnlyError();
                }
                finally { File.Delete(list); }
            }
            n += chunk.Length;
            done += chunk.Sum(f => f.Size);
        }
    }


    private readonly RcloneRunner _rc;
    private readonly string? _remote;

    public RcloneSource(RcloneRunner runner, string? remote, string? type = null)
    {
        _rc = runner;
        _remote = string.IsNullOrWhiteSpace(remote) ? null : remote.TrimEnd(':');
        RemoteType = type;
    }

    public string? RemoteType { get; }
    /// <summary>OneDrive: lettura delle sole modifiche. Se non riesce si usa l'elenco completo di rclone.</summary>
    public OneDriveGraphSource? Incremental { get; init; }
    private bool _incrementalFailed;
    public string Id => _remote == null ? "local" : "rclone:" + _remote;
    public string DisplayName => _remote ?? "Cartella locale";
    public bool IsRemote => _remote != null;

    public string Target(string root)
    {
        if (_remote != null) return $"{_remote}:{PathUtil.Normalize(root)}";
        if (string.IsNullOrWhiteSpace(root)) return ".";
        var t = root.Trim();
        // "D:" senza barra è la cartella corrente dell'unità, non la radice
        if (t.Length >= 2 && t[1] == ':' && t.TrimEnd('\\', '/').Length == 2) return t[..2] + "\\";
        return t.TrimEnd('\\', '/');
    }

    public string DisplayPath(string root) => _remote == null ? root : Target(root);

    public async Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct)
    {
        if (_remote == null)
        {
            if (string.IsNullOrWhiteSpace(path))
                return DriveInfo.GetDrives().Where(d => d.IsReady)
                    .Select(d => new FolderEntry(d.RootDirectory.FullName, d.Name)).ToList();
            return Directory.EnumerateDirectories(path).Select(d => new FolderEntry(d, System.IO.Path.GetFileName(d)))
                .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        var txt = await _rc.RunAsync(["lsf", "--dirs-only", Target(path)], ct);
        return txt.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r', '/'))
            .Select(n => new FolderEntry(PathUtil.Combine(path, n), n))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct)
    {
        if (Incremental != null && !_incrementalFailed)
            try { return await Incremental.ListFilesAsync(root, ctx, progress, ct); }
            catch (Exception ex) when (ex is DriveApiException or InvalidOperationException or JsonException or KeyNotFoundException && !ConnectionManager.IsNetworkError(ex))
            {
                _incrementalFailed = true;
                progress?.Report("Aggiornamento veloce di OneDrive non riuscito: leggo l'elenco completo con rclone.");
            }
        progress?.Report($"rclone: leggo l'elenco di {DisplayPath(root)} (su drive grandi può richiedere minuti)…");
        var args = new List<string> { "lsjson", "-R", "--files-only", "--no-mimetype" };
        if (_remote != null) args.AddRange(["--hash", "--fast-list"]);
        args.AddRange(RcloneRunner.NetFlags);
        // su Google Drive i filtri di cartella disattivano la lettura veloce: le cartelle escluse si tolgono dopo
        if (RemoteType != "drive") foreach (var f in ctx.ExcludedFolders) { args.Add("--exclude"); args.Add(f + "/**"); }
        args.Add(Target(root));
        var (stdout, stderr, exit) = await _rc.RunRawAsync(args, ct);
        if (exit == 0) return ParseLsjson(stdout);
        if (ConnectionManager.IsNetworkErrorText(stderr))
            throw new NetworkException("Rete non disponibile durante la lettura di " + DisplayPath(root) + ". " + RcloneRunner.Summarize(stderr));
        // errori su singole cartelle (es. cartelle protette): tengo l'elenco parziale e avviso
        List<FileEntry> partial;
        try { partial = ParseLsjson(stdout); }
        catch (JsonException) { throw new InvalidOperationException("Errore di rclone: " + RcloneRunner.Summarize(stderr)); }
        var errs = RcloneRunner.ErrorLines(stderr);
        ctx.Warnings.Add($"{DisplayPath(root)}: {errs.Count} cartelle non leggibili, i loro file non sono nell'analisi. Prima: {string.Join(" | ", errs.Take(3).Select(RcloneRunner.Shorten))}");
        return partial;
    }

    internal static List<FileEntry> ParseLsjson(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var res = new List<FileEntry>();
        foreach (var d in doc.RootElement.EnumerateArray())
        {
            if (d.TryGetProperty("IsDir", out var isDir) && isDir.GetBoolean()) continue;
            var e = new FileEntry
            {
                Path = d.GetProperty("Path").GetString()!,
                Size = d.TryGetProperty("Size", out var s) ? s.GetInt64() : 0,
                ModTime = d.TryGetProperty("ModTime", out var mt) && DateTimeOffset.TryParse(mt.GetString(), out var dt) ? dt : null,
                Id = d.TryGetProperty("ID", out var id) ? id.GetString() : null,
            };
            if (d.TryGetProperty("Hashes", out var hs) && hs.ValueKind == JsonValueKind.Object)
                foreach (var h in hs.EnumerateObject())
                    if (h.Value.GetString() is { Length: > 0 } v)
                        e.Hashes[h.Name.ToLowerInvariant()] = v.ToLowerInvariant();
            res.Add(e);
        }
        return res;
    }

    public async Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files,
        string hashType, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var res = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance);
        // rclone identifica i file per percorso: i percorsi duplicati (possibili su Google Drive) sono ambigui e restano esclusi
        var twins = files.GroupBy(f => f.Path).Where(g => g.Count() > 1).SelectMany(g => g).Concat(files.Where(f => f.SamePath)).Where(f => ById && !string.IsNullOrEmpty(f.Id)).Distinct().ToList();
        if (twins.Count > 0) foreach (var (f, h) in await Google!.ComputeHashesAsync(root, twins, hashType, null, ct)) res[f] = h;
        files = files.Except(twins).ToList();
        var byPath = files.GroupBy(f => f.Path).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
        files = byPath.Values.ToList();
        long total = files.Sum(f => f.Size), done = 0;
        int n = 0;
        // a blocchi, così l'interfaccia può mostrare l'avanzamento
        foreach (var chunk in files.Chunk(40))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new HashProgress(n, files.Count, done, total, chunk[0].Path));
            var list = System.IO.Path.GetTempFileName();
            await File.WriteAllLinesAsync(list, chunk.Select(f => f.Path), new UTF8Encoding(false), ct);
            try
            {
                var args = new List<string> { "hashsum", hashType, "--files-from-raw", list, "--checkers", "8" };
                if (_remote != null) args.Add("--download");
                args.AddRange(RcloneRunner.NetFlags);
                args.Add(Target(root));
                // se cade la rete a metà, aspetto e ripeto solo questo blocco: gli hash già calcolati restano
                async Task<string> RunChunk(CancellationToken c)
                {
                    var (o, e, x) = await _rc.RunRawAsync(args, c);
                    if (x != 0 && ConnectionManager.IsNetworkErrorText(e))
                        throw new NetworkException(RcloneRunner.Summarize(e));
                    return o;
                }
                var txt = _rc.Net != null
                    ? await _rc.Net.RunAsync(RunChunk, "la verifica hash", null, ct)
                    : await RunChunk(ct);
                foreach (var (path, h) in ParseHashsum(txt))
                    if (byPath.TryGetValue(path, out var fe)) res[fe] = h;
            }
            finally { File.Delete(list); }
            n += chunk.Length;
            done += chunk.Sum(f => f.Size);
            progress?.Report(new HashProgress(n, files.Count, done, total, null));
        }
        return res;
    }

    internal static IEnumerable<(string Path, string Hash)> ParseHashsum(string txt)
    {
        foreach (var line in txt.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            var i = l.IndexOf("  ", StringComparison.Ordinal);
            if (i <= 0) continue;
            var h = l[..i].Trim();
            if (h.Length == 0 || h.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) || h == "UNSUPPORTED") continue;
            yield return (l[(i + 2)..], h.ToLowerInvariant());
        }
    }

    public async Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct)
    {
        if (_remote == null) return File.OpenRead(System.IO.Path.Combine(Target(root), file.Path));
        var bytes = await _rc.RunBytesAsync(["cat", Target(PathUtil.Combine(root, file.Path))], ct);
        return new MemoryStream(bytes);
    }
}

/// <summary>Esegue rclone come processo esterno.</summary>
public sealed class RcloneRunner(string exe, string? configPath = null, ConnectionManager? net = null)
{
    public string Exe { get; } = exe;
    public ConnectionManager? Net { get; } = net;

    /// <summary>Tentativi e timeout di rete di rclone (prima che intervenga la gestione connessioni dell'app).</summary>
    public static readonly string[] NetFlags = ["--low-level-retries", "10", "--contimeout", "30s", "--timeout", "5m"];

    public static List<string> ErrorLines(string err) => err.Split('\n')
        .Select(l => l.Trim()).Where(l => l.Contains("ERROR", StringComparison.Ordinal) || l.Contains("Failed", StringComparison.Ordinal)).ToList();

    public static string Shorten(string line)
    {
        var i = line.IndexOf(" : ", StringComparison.Ordinal);
        if (i > 0) line = line[(i + 3)..];
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>Riassume l'output di errore di rclone: prime righe e numero totale.</summary>
    public static string Summarize(string err)
    {
        var lines = ErrorLines(err);
        if (lines.Count == 0) lines = err.Split('\n').Where(l => l.Trim().Length > 0 && !l.Contains("NOTICE: Config file")).ToList();
        var head = string.Join("\n", lines.Take(3).Select(Shorten));
        return lines.Count > 3 ? $"{head}\n(+{lines.Count - 3} altri errori simili)" : head;
    }

    public async Task<(string Out, string Err, int Exit)> RunRawAsync(IEnumerable<string> args, CancellationToken ct)
    {
        using var p = Start(args);
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        await WaitAsync(p, ct);
        return (await outTask, await errTask, p.ExitCode);
    }

    private ProcessStartInfo Psi(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(configPath)) { psi.ArgumentList.Add("--config"); psi.ArgumentList.Add(configPath); }
        return psi;
    }

    public async Task<string> RunAsync(IEnumerable<string> args, CancellationToken ct, bool allowFail = false)
    {
        using var p = Start(args);
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        await WaitAsync(p, ct);
        var output = await outTask;
        var err = await errTask;
        if (p.ExitCode != 0 && !allowFail)
        {
            if (ConnectionManager.IsNetworkErrorText(err)) throw new NetworkException("Rete non disponibile. " + Summarize(err));
            throw new InvalidOperationException("Errore di rclone: " + Summarize(err));
        }
        return output;
    }

    public async Task<byte[]> RunBytesAsync(IEnumerable<string> args, CancellationToken ct)
    {
        using var p = Start(args);
        using var ms = new MemoryStream();
        var errTask = p.StandardError.ReadToEndAsync(ct);
        try { await p.StandardOutput.BaseStream.CopyToAsync(ms, ct); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
        await WaitAsync(p, ct);
        if (p.ExitCode != 0) throw new InvalidOperationException("Errore di rclone: " + CleanErr(await errTask));
        return ms.ToArray();
    }

    private Process Start(IEnumerable<string> args)
    {
        try { return Process.Start(Psi(args))!; }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(
                $"rclone non trovato ('{Exe}'). Scarica rclone.exe da rclone.org e indicane il percorso nelle Impostazioni.");
        }
    }

    private static async Task WaitAsync(Process p, CancellationToken ct)
    {
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
    }

    private static string CleanErr(string err) => string.Join("\n",
        err.Split('\n').Where(l => !l.Contains("NOTICE: Config file", StringComparison.Ordinal))).Trim();

    public async Task<List<RcloneRemote>> ListRemotesAsync(CancellationToken ct)
    {
        var txt = await RunAsync(["listremotes", "--long"], ct);
        return txt.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().Split(':', 2))
            .Where(p => p.Length == 2)
            .Select(p => new RcloneRemote(p[0].Trim(), p[1].Trim()))
            .ToList();
    }

    public async Task<string> VersionAsync(CancellationToken ct)
    {
        var txt = await RunAsync(["version"], ct);
        return txt.Split('\n').FirstOrDefault()?.Trim() ?? "";
    }
}
