using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JDriveCompare.Core.Update;

/// <summary>Controllo degli aggiornamenti, uguale per Windows e Android.</summary>
public interface IUpdateChecker
{
    Task<UpdateCheckResult> CheckAsync(int currentBuild, CancellationToken ct);
}

public sealed class FileManifest
{
    public sealed class Item
    {
        [JsonPropertyName("path")] public string Path { get; set; } = "";
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }
    }

    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("build")] public int Build { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("files")] public List<Item> Files { get; set; } = [];

    public bool IsValid => Build > 0 && Version.Length > 0 && Files.Count > 0 && Files.All(f =>
        f.Sha256.Length == 64 && f.Sha256.All(char.IsAsciiHexDigitLower) && f.Size >= 0 && IsSafe(f.Path));

    /// <summary>Solo percorsi relativi dentro la cartella dell'app.</summary>
    private static bool IsSafe(string p) => p.Length > 0 && !p.Contains(':') && !p.Contains('\\')
        && p.Split('/').All(s => s.Length > 0 && s != "." && s != "..");
}

/// <summary>
/// Aggiornamento dell'app Windows. Il manifest elenca i file della versione con il loro sha256:
/// si scaricano solo quelli cambiati (win/&lt;sha256&gt;.gz), non tutto il pacchetto.
/// I file in uso non si possono sovrascrivere ma si possono spostare: i vecchi vanno in una cartella
/// di appoggio, eliminata al riavvio. Se qualcosa va storto si torna alla versione di prima.
/// </summary>
public sealed class FileUpdateClient(HttpClient http, IReadOnlyList<string> baseUrls) : IUpdateChecker
{
    public const string ManifestName = "latest-windows.json";
    public const string OldFolder = ".versione-precedente";

    public static readonly string[] DefaultBaseUrls =
    [
        "https://raw.githubusercontent.com/gennaro-russo/JDriveCompare/main/docs/update/",
        "https://gennaro-russo.github.io/JDriveCompare/update/",
    ];

    private FileManifest? _manifest;
    private string? _base;

    public async Task<UpdateCheckResult> CheckAsync(int currentBuild, CancellationToken ct)
    {
        bool notFound = false, badFile = false;
        foreach (var b in baseUrls)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                using var resp = await http.GetAsync($"{b}{ManifestName}?t={DateTime.UtcNow.Ticks}", cts.Token);
                if (resp.StatusCode == HttpStatusCode.NotFound) { notFound = true; continue; }
                if (!resp.IsSuccessStatusCode) continue;
                var m = JsonSerializer.Deserialize<FileManifest>(await resp.Content.ReadAsStringAsync(cts.Token));
                if (m is not { IsValid: true }) { badFile = true; continue; }
                (_manifest, _base) = (m, b);
                var info = new UpdateManifest { Version = m.Version, Build = m.Build, Notes = m.Notes };
                return m.Build > currentBuild
                    ? new(UpdateCheckStatus.Available, info, $"Disponibile la versione {m.Version}.")
                    : new(UpdateCheckStatus.UpToDate, info, "Hai già l'ultima versione.");
            }
            catch (JsonException) { badFile = true; }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        if (badFile) return new(UpdateCheckStatus.InvalidManifest, null, "Il file degli aggiornamenti non è valido.");
        if (notFound) return new(UpdateCheckStatus.NotPublished, null, "Nessun aggiornamento pubblicato.");
        return new(UpdateCheckStatus.NetworkError, null, "Impossibile controllare gli aggiornamenti: rete assente o server non raggiungibile.");
    }

    /// <summary>Scarica i file cambiati in stagingDir e li mette al posto dei vecchi. Ritorna quanti ne ha sostituiti.</summary>
    public async Task<int> InstallAsync(int build, string appDir, string stagingDir, IProgress<double>? progress, CancellationToken ct)
    {
        if (_manifest is not { } m || m.Build != build) throw new UpdateException("Controlla di nuovo gli aggiornamenti e riprova.");
        var changed = new List<FileManifest.Item>();
        foreach (var f in m.Files)
        {
            var local = Path.Combine(appDir, f.Path);
            if (!File.Exists(local) || new FileInfo(local).Length != f.Size || await UpdateClient.Sha256OfAsync(local, ct) != f.Sha256)
                changed.Add(f);
        }
        Directory.CreateDirectory(stagingDir);
        long total = Math.Max(1, changed.Sum(f => f.Size)), done = 0;
        foreach (var f in changed.DistinctBy(f => f.Sha256))
        {
            await DownloadAsync(f, Path.Combine(stagingDir, f.Sha256), ct);
            done += f.Size;
            progress?.Report(Math.Min(1, (double)done / total));
        }
        ct.ThrowIfCancellationRequested();
        Swap(changed, appDir, stagingDir);
        try { Directory.Delete(stagingDir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return changed.Count;
    }

    private async Task DownloadAsync(FileManifest.Item f, string dest, CancellationToken ct)
    {
        // già scaricato in un tentativo precedente
        if (File.Exists(dest) && await UpdateClient.Sha256OfAsync(dest, ct) == f.Sha256) return;
        var part = dest + ".part";
        try
        {
            using var resp = await http.GetAsync($"{_base}win/{f.Sha256}.gz", HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) throw new UpdateException("Un file dell'aggiornamento non è stato trovato sul server (404).");
            resp.EnsureSuccessStatusCode();
            await using (var net = await resp.Content.ReadAsStreamAsync(ct))
            await using (var gz = new GZipStream(net, CompressionMode.Decompress))
            await using (var o = File.Create(part))
                await gz.CopyToAsync(o, ct);
            if (await UpdateClient.Sha256OfAsync(part, ct) != f.Sha256)
                throw new UpdateException("Un file scaricato è corrotto. Riprova.");
            File.Move(part, dest, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            throw new UpdateException("Download interrotto: controlla la connessione e riprova. I file già scaricati vengono riusati.", ex);
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }

    private static void Swap(List<FileManifest.Item> changed, string appDir, string stagingDir)
    {
        var old = Path.Combine(appDir, OldFolder, Guid.NewGuid().ToString("N"));
        var undo = new Stack<(string Target, string? Backup)>();
        try
        {
            Directory.CreateDirectory(old);
            foreach (var f in changed)
            {
                var target = Path.Combine(appDir, f.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string? backup = null;
                if (File.Exists(target))
                {
                    backup = Path.Combine(old, f.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Move(target, backup);
                }
                undo.Push((target, backup));
                File.Copy(Path.Combine(stagingDir, f.Sha256), target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool restored = true;
            foreach (var (target, backup) in undo)
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    if (backup != null) File.Move(backup, target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { restored = false; }
            throw new UpdateException(restored
                ? "Non riesco a sostituire i file dell'app: la versione attuale è rimasta com'era. Sposta la cartella dell'app dove puoi scrivere (non in Programmi) e riprova."
                : $"Aggiornamento non riuscito a metà: i file di prima sono in {old}. Reinstalla l'app dallo zip.", ex);
        }
    }

    /// <summary>All'avvio elimina i file della versione precedente.</summary>
    public static void CleanUp(string appDir)
    {
        try
        {
            var d = Path.Combine(appDir, OldFolder);
            if (Directory.Exists(d)) Directory.Delete(d, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
