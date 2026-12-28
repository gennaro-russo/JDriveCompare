using System.Text.Json;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Sources;

/// <summary>OneDrive tramite Microsoft Graph. Hash nativo: QuickXor (nessun download per elencare).</summary>
public sealed partial class OneDriveGraphSource(HttpClient http, IAccessTokenProvider tokens) : HttpDriveSourceBase(http, tokens)
{
    private const string Api = "https://graph.microsoft.com/v1.0";

    public override string Id => "onedrive";
    public override string DisplayName => "OneDrive";

    private static string Enc(string path) =>
        string.Join('/', PathUtil.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    public override async Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct)
    {
        path = PathUtil.Normalize(path);
        string url = path.Length == 0
            ? $"{Api}/me/drive/root/children?$select=name,folder&$top=999"
            : $"{Api}/me/drive/root:/{Enc(path)}:/children?$select=name,folder&$top=999";
        var res = new List<FolderEntry>();
        while (url != null)
        {
            using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            foreach (var it in doc.RootElement.GetProperty("value").EnumerateArray())
                if (it.TryGetProperty("folder", out _))
                {
                    var name = it.GetProperty("name").GetString()!;
                    res.Add(new FolderEntry(PathUtil.Combine(path, name), name));
                }
            url = doc.RootElement.TryGetProperty("@odata.nextLink", out var nl) ? nl.GetString()! : null!;
        }
        return res.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>File in cui tenere l'elenco tra un'analisi e l'altra (null = rilegge sempre tutto).</summary>
    public string? StateFile { get; init; }
    /// <summary>Ogni tanto si rilegge tutto, per non trascinare eventuali differenze.</summary>
    public TimeSpan FullEvery { get; init; } = TimeSpan.FromDays(14);

    private const string Select = "?$select=id,name,size,file,folder,root,deleted,parentReference,fileSystemInfo,lastModifiedDateTime,photo";

    public override async Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct)
    {
        // id della radice: serve se il delta non riporta l'elemento root, e per accorgersi di un cambio di account
        string? rootId = null;
        try
        {
            using var rr = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/me/drive/root?$select=id"), ct);
            using var rd = JsonDocument.Parse(await rr.Content.ReadAsStringAsync(ct));
            rootId = rd.RootElement.GetProperty("id").GetString();
        }
        catch (DriveApiException) { }

        var store = StateFile != null && rootId != null ? new DeltaStateStore(StateFile) : null;
        if (store?.Load() is { } st)
        {
            if (st.RootId != rootId || DateTimeOffset.UtcNow - st.LastFull > FullEvery)
                progress?.Report("OneDrive: rileggo l'elenco completo (controllo periodico o account cambiato)…");
            else
                try
                {
                    var (changes, link) = await ReadDeltaAsync(st.DeltaLink, progress, ct);
                    if (link != null)
                    {
                        progress?.Report($"OneDrive: {changes.Count:N0} modifiche dal {st.LastSync.ToLocalTime():dd/MM HH:mm}, elenco aggiornato senza rileggere tutto.");
                        st.Items = Merge(st.Items, changes);
                        (st.DeltaLink, st.LastSync) = (link, DateTimeOffset.UtcNow);
                        store.Save(st);
                        return Entries(st.Items, root, rootId, ctx);
                    }
                }
                // segnalibro scaduto o rifiutato: si riparte da capo
                catch (DriveApiException ex) when (ex.Status is 400 or 404 or 410)
                {
                    progress?.Report("OneDrive: le modifiche non sono più disponibili, rileggo l'elenco completo…");
                }
        }
        store?.Delete();

        List<GraphItem> items;
        string? next;
        try { (items, next) = await ReadDeltaAsync($"{Api}/me/drive/root/delta{Select}", progress, ct); }
        catch (DriveApiException ex) when (ex.Status == 400)
        {
            // se il servizio rifiuta la selezione dei campi, riprovo con la risposta completa
            (items, next) = await ReadDeltaAsync($"{Api}/me/drive/root/delta", progress, ct);
        }
        items = Merge([], items);
        progress?.Report($"OneDrive: letti {items.Count:N0} elementi.");
        if (next != null)
            store?.Save(new DeltaState { RootId = rootId!, DeltaLink = next, LastFull = DateTimeOffset.UtcNow, LastSync = DateTimeOffset.UtcNow, Items = items });
        return Entries(items, root, rootId, ctx);
    }

    private static List<FileEntry> Entries(List<GraphItem> items, string root, string? rootId, ListContext ctx) =>
        BuildEntries(items, root, rootId).Where(e => !ctx.IsExcluded(e.Path)).ToList();

    /// <summary>Applica le modifiche in ordine: per ogni elemento vale l'ultima, gli eliminati escono.</summary>
    internal static List<GraphItem> Merge(List<GraphItem> old, List<GraphItem> changes)
    {
        var byId = new Dictionary<string, GraphItem>(old.Count + changes.Count);
        foreach (var it in old) byId[it.Id] = it;
        foreach (var it in changes)
            if (it.Deleted) byId.Remove(it.Id); else byId[it.Id] = it;
        return byId.Values.ToList();
    }

    private async Task<(List<GraphItem>, string? DeltaLink)> ReadDeltaAsync(string? url, IProgress<string>? progress, CancellationToken ct)
    {
        var items = new List<GraphItem>();
        string? delta = null;
        int pages = 0;
        while (url != null)
        {
            var u = url;
            using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, u), ct);
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
            items.AddRange(ParseDeltaPage(doc.RootElement));
            url = doc.RootElement.TryGetProperty("@odata.nextLink", out var nl) ? nl.GetString() : null;
            if (doc.RootElement.TryGetProperty("@odata.deltaLink", out var dl)) delta = dl.GetString();
            if (++pages % 5 == 0) progress?.Report($"OneDrive: letti {items.Count:N0} elementi…");
        }
        return (items, delta);
    }

    internal sealed record GraphItem(string Id, string Name, string? ParentId, bool IsFolder, bool IsRoot, bool Deleted,
        long Size, DateTimeOffset? Modified, string? QuickXor, string? Sha1, DateTimeOffset? Taken = null);

    internal static IEnumerable<GraphItem> ParseDeltaPage(JsonElement root)
    {
        foreach (var it in root.GetProperty("value").EnumerateArray())
        {
            string id = it.GetProperty("id").GetString()!;
            string name = it.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            string? parent = it.TryGetProperty("parentReference", out var pr) && pr.TryGetProperty("id", out var pid)
                ? pid.GetString() : null;
            bool isFolder = it.TryGetProperty("folder", out _);
            bool isRoot = it.TryGetProperty("root", out _);
            bool deleted = it.TryGetProperty("deleted", out _);
            long size = it.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0;
            DateTimeOffset? mod = null;
            if (it.TryGetProperty("fileSystemInfo", out var fsi) && fsi.TryGetProperty("lastModifiedDateTime", out var lm))
                mod = lm.GetDateTimeOffset();
            else if (it.TryGetProperty("lastModifiedDateTime", out var lm2))
                mod = lm2.GetDateTimeOffset();
            DateTimeOffset? taken = it.TryGetProperty("photo", out var ph) && ph.TryGetProperty("takenDateTime", out var td)
                && td.ValueKind == JsonValueKind.String && td.TryGetDateTimeOffset(out var tdv) ? tdv : null;
            string? qx = null, sha1 = null;
            bool isFile = it.TryGetProperty("file", out var file);
            if (isFile && file.TryGetProperty("hashes", out var hs))
            {
                if (hs.TryGetProperty("quickXorHash", out var q) && q.GetString() is { Length: > 0 } qs)
                    qx = HashUtil.Base64ToHex(qs);
                if (hs.TryGetProperty("sha1Hash", out var s1) && s1.GetString() is { Length: > 0 } ss)
                    sha1 = ss.ToLowerInvariant();
            }
            if (!isFile && !isFolder && !isRoot && !deleted) continue; // pacchetti OneNote ecc.
            yield return new GraphItem(id, name, parent, isFolder || isRoot, isRoot, deleted, size, mod, qx, sha1, taken);
        }
    }

    internal static List<FileEntry> BuildEntries(List<GraphItem> items, string root, string? rootId = null)
    {
        // Il delta può riportare più volte lo stesso id: vale l'ultima occorrenza.
        var byId = new Dictionary<string, GraphItem>();
        foreach (var it in items) byId[it.Id] = it;
        var pathCache = new Dictionary<string, string?>();

        string? PathOf(string id, int depth = 0)
        {
            if (pathCache.TryGetValue(id, out var cached)) return cached;
            if (id == rootId) return "";
            if (!byId.TryGetValue(id, out var it) || it.Deleted || depth > 200) return null;
            string? p = it.IsRoot ? "" : it.ParentId == null ? null : PathOf(it.ParentId, depth + 1) is { } pp
                ? PathUtil.Combine(pp, it.Name) : null;
            pathCache[id] = p;
            return p;
        }

        var res = new List<FileEntry>();
        foreach (var it in byId.Values)
        {
            if (it.IsFolder || it.Deleted) continue;
            var full = PathOf(it.Id);
            if (full == null) continue;
            var rel = PathUtil.RelativeTo(full, root);
            if (string.IsNullOrEmpty(rel)) continue;
            var e = new FileEntry { Path = rel, Size = it.Size, ModTime = it.Modified, Id = it.Id, PhotoTaken = it.Taken };
            if (it.QuickXor != null) e.Hashes[HashTypes.QuickXor] = it.QuickXor;
            if (it.Sha1 != null) e.Hashes[HashTypes.Sha1] = it.Sha1;
            res.Add(e);
        }
        return res;
    }

    protected override string DownloadUrl(FileEntry f) => $"{Api}/me/drive/items/{ItemId(f.Id!)}/content";

    public async Task<string?> GetAccountNameAsync(CancellationToken ct)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/me/drive?$select=owner,quota"), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("owner", out var o) && o.TryGetProperty("user", out var u)
            && u.TryGetProperty("displayName", out var d) ? d.GetString() : null;
    }
}
