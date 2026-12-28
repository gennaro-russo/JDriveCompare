using System.Runtime.InteropServices;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Sources;

public sealed record PhoneFile(string Path, long Size, DateTimeOffset? Modified, string Id);

/// <summary>Sessione di sola lettura con un telefono collegato via USB (MTP). Percorsi con '/'.</summary>
public interface IPhoneSession : IDisposable
{
    IEnumerable<string> Folders(string path);
    IEnumerable<PhoneFile> Files(string path);
    Stream Open(PhoneFile file);
    void Delete(PhoneFile file);
    bool Exists(string path);
}

public interface IPhoneConnector
{
    string DeviceId { get; }
    string Name { get; }
    IPhoneSession Connect(bool write = false);
}

/// <summary>
/// Telefono collegato con il cavo in modalità «Trasferimento file». I file vengono letti in streaming:
/// niente copie sul PC. Il telefono si apre in scrittura solo per una cancellazione confermata.
/// </summary>
public sealed class PhoneUsbSource(IPhoneConnector phone) : IFileSource, IFileDeleter, IPreviewSource
{
    public async Task<FilePreview?> PreviewAsync(string root, FileEntry file, CancellationToken ct)
    {
        var mime = TextPreview.ImageMime(file);
        if (mime == null) return null;
        using var ms = new MemoryStream();
        await UseAsync(s =>
        {
            using var st = s.Open(new PhoneFile(PathUtil.Combine(root, file.Path), file.Size, file.ModTime, file.Id ?? ""));
            st.CopyTo(ms);
            return true;
        }, ct);
        return new FilePreview(ms.ToArray(), mime);
    }

    public bool CanDelete => true;
    public bool IsPermanent => true;
    public string TrashNote => "Dal telefono la cancellazione è DEFINITIVA: non c'è un cestino. Resta la copia verificata.";

    internal TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Il telefono può rifiutare una cancellazione senza dare errore, o smettere di rispondere dopo un po':
    /// si controlla ogni file, si riapre il collegamento a gruppi e si riprova ciò che è rimasto.
    /// </summary>
    public async Task DeleteAsync(string root, IReadOnlyList<FileEntry> files, IProgress<HashProgress>? progress, Action<FileEntry> confirmed, CancellationToken ct)
    {
        const string stuck = "il telefono non accetta più cancellazioni. Sbloccalo, stacca e ricollega il cavo, scegli «Trasferimento file» e riprova";
        long total = files.Sum(f => f.Size), done = 0;
        int n = 0, stalls = 0;
        var queue = new Queue<FileEntry>(files);
        var tries = new Dictionary<FileEntry, int>(ReferenceEqualityComparer.Instance);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int before = n;
            try
            {
                await UseAsync(s =>
                {
                    for (int i = 0, refused = 0; i < 40 && refused < 2 && queue.Count > 0; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var f = queue.Peek();
                        progress?.Report(new HashProgress(n, files.Count, done, total, f.Path));
                        var path = PathUtil.Combine(root, f.Path);
                        bool gone = false;
                        try
                        {
                            s.Delete(new PhoneFile(path, f.Size, f.ModTime, f.Id ?? ""));
                            gone = !s.Exists(path);
                        }
                        catch (Exception ex) when (IsDeviceError(ex)) { }
                        queue.Dequeue();
                        if (gone)
                        {
                            confirmed(f);
                            refused = 0;
                            n++;
                            done += f.Size;
                            continue;
                        }
                        if (n > before)
                        {
                            // prima funzionava: è il collegamento a essersi esaurito, non il file. Si riapre e si riprova.
                            queue.Enqueue(f);
                            break;
                        }
                        refused++;
                        // in coda, per riprovarlo con un collegamento nuovo
                        if ((tries[f] = tries.GetValueOrDefault(f) + 1) < 3) queue.Enqueue(f);
                    }
                    return true;
                }, ct, write: true);
            }
            catch (InvalidOperationException) { /* collegamento perso: si riprova sotto */ }
            if (n > before) { stalls = 0; continue; }
            if (queue.Count == 0) break;
            if (++stalls >= 4) throw new InvalidOperationException(stuck);
            await Task.Delay(Pause * stalls, ct);
        }
        if (n < files.Count) throw new InvalidOperationException(stuck);
    }

    // MTP gestisce una sola operazione alla volta
    private readonly SemaphoreSlim _gate = new(1, 1);

    public const string NotReady =
        "Il telefono non risponde. Sbloccalo, scegli «Trasferimento file» nella notifica USB, lascialo sbloccato e riprova.";

    public string Id => "usb:" + phone.DeviceId;
    public string DisplayName => phone.Name;
    public bool IsRemote => true;
    public string DisplayPath(string root) => $"{phone.Name}:/{PathUtil.Normalize(root)}";

    private static bool IsDeviceError(Exception ex) =>
        ex is IOException or COMException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException || ex.GetType().Name == "NotConnectedException";

    private async Task<T> UseAsync<T>(Func<IPhoneSession, T> f, CancellationToken ct, bool write = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                using var s = phone.Connect(write);
                return f(s);
            }, ct);
        }
        // senza eccezione interna: una IOException verrebbe scambiata per un problema di rete
        catch (Exception ex) when (IsDeviceError(ex)) { throw new InvalidOperationException($"{NotReady} ({ex.Message})"); }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct)
    {
        path = PathUtil.Normalize(path);
        var l = await UseAsync(s => s.Folders(path).Select(n => new FolderEntry(PathUtil.Combine(path, n), n))
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), ct);
        if (path.Length == 0 && l.Count == 0) throw new InvalidOperationException(NotReady);
        return l;
    }

    public Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct) =>
        UseAsync(s =>
        {
            root = PathUtil.Normalize(root);
            progress?.Report($"{phone.Name}: leggo l'elenco dal cavo USB…");
            var res = new List<FileEntry>();
            var todo = new Stack<string>();
            todo.Push("");
            bool first = true;
            while (todo.TryPop(out var rel))
            {
                ct.ThrowIfCancellationRequested();
                var full = PathUtil.Combine(root, rel);
                List<string> folders;
                List<PhoneFile> files;
                try
                {
                    folders = s.Folders(full).ToList();
                    files = s.Files(full).ToList();
                }
                catch (Exception ex) when (!first && IsDeviceError(ex))
                {
                    ctx.Warnings.Add($"{DisplayPath(full)}: cartella non leggibile, i suoi file non sono nell'analisi.");
                    if (ctx.Warnings.Count >= 5) throw; // telefono scollegato, non una singola cartella protetta
                    continue;
                }
                if (first && root.Length == 0 && folders.Count == 0) throw new IOException("nessuna memoria visibile");
                first = false;
                foreach (var f in files)
                    res.Add(new FileEntry { Path = PathUtil.Combine(rel, System.IO.Path.GetFileName(f.Path)), Size = f.Size, ModTime = f.Modified, Id = f.Id });
                foreach (var d in folders)
                    if (!ctx.ExcludedFolders.Contains(d, StringComparer.OrdinalIgnoreCase)) todo.Push(PathUtil.Combine(rel, d));
                progress?.Report($"{phone.Name}: letti {res.Count:N0} file…");
            }
            return res;
        }, ct);

    public Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string hashType,
        IProgress<HashProgress>? progress, CancellationToken ct) => UseAsync(s =>
    {
        var res = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance);
        long total = files.Sum(f => f.Size), done = 0;
        int n = 0, failuresInARow = 0;
        foreach (var f in files.OrderByDescending(x => x.Size))
        {
            ct.ThrowIfCancellationRequested();
            long read = 0;
            try
            {
                using var st = s.Open(new PhoneFile(PathUtil.Combine(root, f.Path), f.Size, f.ModTime, f.Id ?? ""));
                var h = HashUtil.ComputeAsync(st, hashType, b =>
                {
                    read += b;
                    progress?.Report(new HashProgress(n, files.Count, done + read, total, f.Path));
                }, ct).GetAwaiter().GetResult();
                // lettura incompleta (cavo staccato): l'hash non vale
                if (read == f.Size) res[f] = h;
                failuresInARow = 0;
            }
            catch (Exception ex) when (IsDeviceError(ex))
            {
                // telefono scollegato: tengo gli hash già calcolati, gli altri file restano "non verificati"
                if (++failuresInARow >= 3) break;
            }
            done += f.Size;
            n++;
            progress?.Report(new HashProgress(n, files.Count, done, total, null));
        }
        return res;
    }, ct);

    public Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct) => Task.FromResult<Stream?>(null);
}
