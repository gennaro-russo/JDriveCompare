using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JDriveCompare.Core.Update;

public sealed class UpdateManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("build")] public int Build { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("apkUrl")] public string ApkUrl { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}

public enum UpdateCheckStatus { UpToDate, Available, NotPublished, NetworkError, InvalidManifest }

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateManifest? Manifest, string Message);

public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Aggiornamento automatico dell'APK: legge latest.json (prima raw.githubusercontent, poi GitHub Pages),
/// scarica l'APK in un file .part, verifica lo sha256.
/// </summary>
public sealed class UpdateClient(HttpClient http, IReadOnlyList<string> manifestUrls) : IUpdateChecker
{
    public static readonly string[] DefaultUrls =
    [
        "https://raw.githubusercontent.com/gennaro-russo/JDriveCompare/main/docs/update/latest.json",
        "https://gennaro-russo.github.io/JDriveCompare/update/latest.json",
    ];

    public async Task<UpdateCheckResult> CheckAsync(int currentBuild, CancellationToken ct)
    {
        bool any404 = false, anyNet = false, anyBad = false;
        foreach (var url in manifestUrls)
        {
            try
            {
                using var resp = await http.GetAsync(url + (url.Contains('?') ? "&" : "?") + "t=" + DateTime.UtcNow.Ticks, ct);
                if (resp.StatusCode == HttpStatusCode.NotFound) { any404 = true; continue; }
                if (!resp.IsSuccessStatusCode) { anyNet = true; continue; }
                var m = JsonSerializer.Deserialize<UpdateManifest>(await resp.Content.ReadAsStringAsync(ct));
                if (m == null || m.Build <= 0 || string.IsNullOrWhiteSpace(m.ApkUrl) || m.Sha256.Length != 64) { anyBad = true; continue; }
                return m.Build > currentBuild
                    ? new UpdateCheckResult(UpdateCheckStatus.Available, m, $"Disponibile la versione {m.Version}.")
                    : new UpdateCheckResult(UpdateCheckStatus.UpToDate, m, "Hai già l'ultima versione.");
            }
            catch (JsonException) { anyBad = true; }
            catch (HttpRequestException) { anyNet = true; }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { anyNet = true; }
        }
        if (anyBad) return new(UpdateCheckStatus.InvalidManifest, null, "Il file degli aggiornamenti non è valido.");
        if (anyNet) return new(UpdateCheckStatus.NetworkError, null, "Impossibile controllare gli aggiornamenti: rete assente o server non raggiungibile.");
        if (any404) return new(UpdateCheckStatus.NotPublished, null, "Nessun aggiornamento pubblicato.");
        return new(UpdateCheckStatus.NetworkError, null, "Nessun indirizzo di aggiornamento configurato.");
    }

    /// <summary>Scarica l'APK in destDir. Riusa un file già scaricato e verificato.</summary>
    public async Task<string> DownloadAsync(UpdateManifest m, string destDir, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        var final = Path.Combine(destDir, $"JDriveCompare-{m.Version}.apk");
        if (File.Exists(final) && await Sha256OfAsync(final, ct) == m.Sha256.ToLowerInvariant()) return final;
        var part = final + ".part";
        try
        {
            using var resp = await http.GetAsync(m.ApkUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) throw new UpdateException("Il file dell'aggiornamento non è stato trovato sul server (404).");
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? m.Size;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(part))
            {
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0) progress?.Report((double)done / total);
                }
            }
            if (await Sha256OfAsync(part, ct) != m.Sha256.ToLowerInvariant())
                throw new UpdateException("Il file scaricato è corrotto (sha256 diverso). Riprova.");
            File.Move(part, final, true);
            return final;
        }
        catch (HttpRequestException ex) { throw new UpdateException("Download interrotto: controlla la connessione.", ex); }
        finally { if (File.Exists(part)) File.Delete(part); }
    }

    public static async Task<string> Sha256OfAsync(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }
}
