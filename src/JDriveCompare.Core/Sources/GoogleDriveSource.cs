using System.Text.Json;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Sources;

/// <summary>Google Drive tramite API v3. Hash nativo: MD5. Serve l'ambito drive.readonly.</summary>
public sealed partial class GoogleDriveSource(HttpClient http, IAccessTokenProvider tokens) : HttpDriveSourceBase(http, tokens)
{
    private const string Api = "https://www.googleapis.com/drive/v3";
    private const string FolderMime = "application/vnd.google-apps.folder";

    public override string Id => "gdrive";
    public override string DisplayName => "Google Drive";

    protected override string Explain(int code, string body) =>
        code == 403 && body.Contains("insufficient", StringComparison.OrdinalIgnoreCase)
            ? "Google Drive: l'app non ha l'ambito drive.readonly. Aggiungilo nella schermata di consenso e rifai l'accesso."
            : base.Explain(code, body);

    internal sealed record GItem(string Id, string Name, string? Parent, bool IsFolder, long Size, DateTimeOffset? Modified, string? Md5);

    private async Task<string> RootIdAsync(CancellationToken ct)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/files/root?fields=id"), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<List<GItem>> ListAllAsync(string query, IProgress<string>? progress, CancellationToken ct)
    {
        var res = new List<GItem>();
        string? token = null;
        do
        {
            var url = $"{Api}/files?pageSize=1000&spaces=drive&q={Uri.EscapeDataString(query)}" +
                      "&fields=nextPageToken,files(id,name,mimeType,parents,size,modifiedTime,md5Checksum)" +
                      (token != null ? $"&pageToken={Uri.EscapeDataString(token)}" : "");
            using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
            res.AddRange(ParsePage(doc.RootElement));
            token = doc.RootElement.TryGetProperty("nextPageToken", out var t) ? t.GetString() : null;
            progress?.Report($"Google Drive: letti {res.Count:N0} elementi…");
        } while (token != null);
        return res;
    }

    internal static IEnumerable<GItem> ParsePage(JsonElement root)
    {
        foreach (var f in root.GetProperty("files").EnumerateArray())
        {
            var mime = f.TryGetProperty("mimeType", out var m) ? m.GetString() : null;
            bool folder = mime == FolderMime;
            // Documenti Google nativi (Documenti, Fogli...) non hanno dimensione: non occupano spazio come file.
            if (!folder && !f.TryGetProperty("size", out _)) continue;
            string? parent = f.TryGetProperty("parents", out var ps) && ps.GetArrayLength() > 0 ? ps[0].GetString() : null;
            long size = f.TryGetProperty("size", out var sz) ? long.Parse(sz.GetString()!) : 0;
            DateTimeOffset? mod = f.TryGetProperty("modifiedTime", out var mt) ? mt.GetDateTimeOffset() : null;
            string? md5 = f.TryGetProperty("md5Checksum", out var md) ? md.GetString()?.ToLowerInvariant() : null;
            yield return new GItem(f.GetProperty("id").GetString()!, f.GetProperty("name").GetString()!, parent, folder, size, mod, md5);
        }
    }

    public override async Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct)
    {
        var rootId = await RootIdAsync(ct);
        // Solo i file di cui sei proprietario: sono quelli che occupano il tuo spazio.
        var items = await ListAllAsync("'me' in owners and trashed = false", progress, ct);
        // Tutte le cartelle visibili (anche di altri), per ricostruire i percorsi dei tuoi file dentro cartelle condivise.
        var folders = await ListAllAsync($"mimeType = '{FolderMime}' and trashed = false", progress, ct);
        var known = items.Where(i => i.IsFolder).Select(i => i.Id).ToHashSet();
        items.AddRange(folders.Where(f => !known.Contains(f.Id)));
        return BuildEntries(items, rootId, root).Where(e => !ctx.IsExcluded(e.Path)).ToList();
    }

    /// <summary>Cartella virtuale per ciò che non sta sotto "Il mio Drive".</summary>
    public const string OutsideRoot = "_fuori_da_Il_mio_Drive";

    internal static List<FileEntry> BuildEntries(List<GItem> items, string rootId, string root)
    {
        var byId = items.Where(i => i.IsFolder).ToDictionary(i => i.Id);
        var cache = new Dictionary<string, string?> { [rootId] = "" };

        string? PathOfFolder(string? id, int depth = 0)
        {
            if (id == null) return null;
            if (cache.TryGetValue(id, out var c)) return c;
            if (!byId.TryGetValue(id, out var f) || depth > 200) return null;
            // cartella fuori da "Il mio Drive" (es. backup "Computer", cartelle altrui): resta la sua catena di nomi
            var pp = PathOfFolder(f.Parent, depth + 1) ?? OutsideRoot;
            var p = PathUtil.Combine(pp, f.Name);
            cache[id] = p;
            return p;
        }

        var res = new List<FileEntry>();
        foreach (var it in items)
        {
            if (it.IsFolder) continue;
            var parent = PathOfFolder(it.Parent);
            // file senza cartella nota (es. "Computer" o elementi orfani): li metto in una cartella virtuale
            var full = PathUtil.Combine(parent ?? OutsideRoot, it.Name);
            var rel = PathUtil.RelativeTo(full, root);
            if (string.IsNullOrEmpty(rel)) continue;
            var e = new FileEntry { Path = rel, Size = it.Size, ModTime = it.Modified, Id = it.Id };
            if (it.Md5 != null) e.Hashes[HashTypes.Md5] = it.Md5;
            res.Add(e);
        }
        return res;
    }

    public override async Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct)
    {
        path = PathUtil.Normalize(path);
        var parentId = await RootIdAsync(ct);
        foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var q = $"'{parentId}' in parents and name = '{seg.Replace("\\", "\\\\").Replace("'", "\\'")}' and mimeType = '{FolderMime}' and trashed = false";
            var found = await ListAllAsync(q, null, ct);
            if (found.Count == 0) throw new DriveApiException(404, $"Google Drive: cartella '{seg}' non trovata.");
            parentId = found[0].Id;
        }
        var subs = await ListAllAsync($"'{parentId}' in parents and mimeType = '{FolderMime}' and trashed = false", null, ct);
        return subs.Select(s => new FolderEntry(PathUtil.Combine(path, s.Name), s.Name))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    protected override string DownloadUrl(FileEntry f) => $"{Api}/files/{f.Id}?alt=media";
}
