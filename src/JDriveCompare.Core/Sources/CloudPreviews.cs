using System.Text;
using System.Text.Json;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;

namespace JDriveCompare.Core.Sources;

public sealed partial class OneDriveGraphSource : IPreviewSource, IFileMover, ILinkSource
{
    private string At(string root, FileEntry f) => f.Id is { Length: > 0 } id ? $"items/{Uri.EscapeDataString(ItemId(id))}" : $"root:/{Enc(PathUtil.Combine(root, f.Path))}:";

    public async Task<string?> LinkAsync(string root, FileEntry file, bool folder, CancellationToken ct)
    {
        using var r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/me/drive/{At(root, file)}?$select=webUrl,parentReference"), ct);
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        if (!folder) return d.RootElement.GetProperty("webUrl").GetString();
        var parent = d.RootElement.GetProperty("parentReference").GetProperty("id").GetString()!;
        using var pr = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/me/drive/items/{Uri.EscapeDataString(parent)}?$select=webUrl"), ct);
        using var pd = JsonDocument.Parse(await pr.Content.ReadAsStringAsync(ct));
        return pd.RootElement.GetProperty("webUrl").GetString();
    }

    // rclone scrive l'id come «drive#elemento»
    private static string ItemId(string id) => id[(id.LastIndexOf('#') + 1)..];

    public async Task<FilePreview?> PreviewAsync(string root, FileEntry file, CancellationToken ct)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/me/drive/{At(root, file)}?$select=id,webUrl,image,photo,video&$expand=thumbnails"), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var e = doc.RootElement;
        byte[]? img = null;
        if (e.TryGetProperty("thumbnails", out var th) && th.ValueKind == JsonValueKind.Array && th.GetArrayLength() > 0
            && th[0].TryGetProperty("large", out var lg) && lg.TryGetProperty("url", out var tu) && tu.GetString() is { } u && u.StartsWith("https://"))
            try { img = await Http.GetByteArrayAsync(u, ct); } catch (HttpRequestException) { }
        var dim = e.TryGetProperty("image", out var im) && im.TryGetProperty("width", out _) ? im : e.TryGetProperty("video", out var vi) ? vi : default;
        return new FilePreview(img)
        {
            Width = Num(dim, "width"), Height = Num(dim, "height"),
            Duration = e.TryGetProperty("video", out var v) && v.TryGetProperty("duration", out var d) && d.TryGetInt64(out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : null,
            Taken = e.TryGetProperty("photo", out var ph) && ph.TryGetProperty("takenDateTime", out var td) && td.ValueKind == JsonValueKind.String ? td.GetDateTimeOffset() : null,
            Url = e.TryGetProperty("webUrl", out var w) ? w.GetString() : null,
        };
    }

    private static int? Num(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) && i > 0 ? i : null;

    // ---------------------------------------------------------------- spostamenti

    /// <summary>Vero solo dove l'accesso concesso permette le modifiche (Windows, tramite rclone).</summary>
    public bool CanMove { get; init; }

    public async Task MoveAsync(IReadOnlyList<MoveOp> moves, Action<MoveOp, string?> done, CancellationToken ct)
    {
        if (!CanMove) throw new InvalidOperationException("Da qui l'app non può spostare file.");
        // le cartelle si creano una volta sola, prima dei file
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in moves.Select(m => PathUtil.Parent(m.To)).Distinct(StringComparer.OrdinalIgnoreCase))
            await EnsureFolderAsync(dir, folders, ct);
        await Parallel.ForEachAsync(moves, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (m, c) =>
        {
            try
            {
                var name = m.To[(m.To.LastIndexOf('/') + 1)..];
                var body = new Dictionary<string, object> { ["name"] = name, ["parentReference"] = new { id = folders[PathUtil.Parent(m.To)] } };
                // senza questo OneDrive può cambiare la data del file
                if (m.File.ModTime is { } t) body["fileSystemInfo"] = new { lastModifiedDateTime = t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ") };
                var json = JsonSerializer.Serialize(body);
                using var r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Api}/me/drive/items/{Uri.EscapeDataString(ItemId(m.File.Id!))}")
                    { Content = new StringContent(json, Encoding.UTF8, "application/json") }, c);
                done(m, null);
            }
            catch (DriveApiException ex) { done(m, ex.Status == 409 ? "nella cartella c'è già un file con quel nome" : ex.Message); }
        });
    }

    private async Task<string> EnsureFolderAsync(string path, Dictionary<string, string> known, CancellationToken ct)
    {
        path = PathUtil.Normalize(path);
        if (known.TryGetValue(path, out var id)) return id;
        var url = path.Length == 0 ? $"{Api}/me/drive/root?$select=id,folder" : $"{Api}/me/drive/root:/{Enc(path)}?$select=id,folder";
        try { return known[path] = await IdOf(HttpMethod.Get, url, null, ct); }
        catch (DriveApiException ex) when (ex.Status == 404 && path.Length > 0) { }
        var parent = await EnsureFolderAsync(PathUtil.Parent(path), known, ct);
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = path[(path.LastIndexOf('/') + 1)..], ["folder"] = new { }, ["@microsoft.graph.conflictBehavior"] = "fail",
        });
        try { return known[path] = await IdOf(HttpMethod.Post, $"{Api}/me/drive/items/{Uri.EscapeDataString(parent)}/children", body, ct); }
        // creata nel frattempo da un altro dispositivo
        catch (DriveApiException ex) when (ex.Status == 409) { return known[path] = await IdOf(HttpMethod.Get, url, null, ct); }
    }

    private async Task<string> IdOf(HttpMethod m, string url, string? body, CancellationToken ct)
    {
        using var r = await SendAsync(() => new HttpRequestMessage(m, url) { Content = body == null ? null : new StringContent(body, Encoding.UTF8, "application/json") }, ct);
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        return d.RootElement.GetProperty("id").GetString()!;
    }
}

public sealed partial class GoogleDriveSource : IPreviewSource, ILinkSource
{
    /// <summary>Sposta nel cestino proprio quel file, anche se un altro ha lo stesso nome.</summary>
    public async Task TrashAsync(string id, CancellationToken ct)
    {
        for (int i = 0; ; i++)
            try
            {
                using var r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Api}/files/{Uri.EscapeDataString(id)}?fields=id,trashed")
                    { Content = new StringContent("{\"trashed\":true}", Encoding.UTF8, "application/json") }, ct);
                return;
            }
            catch (DriveApiException ex) when (ex.Status == 404) { return; }
            // il permesso può essere appena cambiato: si riprova una volta con l'accesso nuovo
            catch (DriveApiException ex) when (ex.Status == 403 && i == 0) { await Tokens.InvalidateAsync(); }
    }

    public async Task DownloadAsync(FileEntry file, string localFile, CancellationToken ct)
    {
        try
        {
            using var r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, DownloadUrl(file)), ct, HttpCompletionOption.ResponseHeadersRead);
            await using var s = await r.Content.ReadAsStreamAsync(ct);
            await using var o = File.Create(localFile);
            await s.CopyToAsync(o, ct);
        }
        catch (HttpRequestException ex) { throw new NetworkException(ex.Message, ex); }
    }

    public async Task<string?> LinkAsync(string root, FileEntry file, bool folder, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(file.Id)) return null;
        using var r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/files/{Uri.EscapeDataString(file.Id)}?fields=webViewLink,parents"), ct);
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        if (folder && d.RootElement.TryGetProperty("parents", out var ps) && ps.GetArrayLength() > 0)
            return "https://drive.google.com/drive/folders/" + Uri.EscapeDataString(ps[0].GetString()!);
        return d.RootElement.TryGetProperty("webViewLink", out var w) ? w.GetString() : null;
    }

    public async Task<FilePreview?> PreviewAsync(string root, FileEntry file, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(file.Id)) return null;
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get,
            $"{Api}/files/{Uri.EscapeDataString(file.Id)}?fields=thumbnailLink,webViewLink,imageMediaMetadata(width,height,time),videoMediaMetadata(width,height,durationMillis)"), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var e = doc.RootElement;
        byte[]? img = null;
        // l'accesso va mandato solo ai server di Google
        if (e.TryGetProperty("thumbnailLink", out var tl) && Uri.TryCreate(tl.GetString(), UriKind.Absolute, out var u) && u.Scheme == "https"
            && (u.Host.EndsWith(".googleusercontent.com") || u.Host.EndsWith(".google.com")))
        {
            var big = System.Text.RegularExpressions.Regex.Replace(u.ToString(), @"=s\d+$", "=s1000");
            try
            {
                using var ir = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, big), ct);
                img = await ir.Content.ReadAsByteArrayAsync(ct);
            }
            catch (Exception ex) when (ex is DriveApiException or NetworkException) { }
        }
        var im = e.TryGetProperty("imageMediaMetadata", out var a) ? a : default;
        var vi = e.TryGetProperty("videoMediaMetadata", out var b) ? b : default;
        return new FilePreview(img)
        {
            Width = GNum(im, "width") ?? GNum(vi, "width"), Height = GNum(im, "height") ?? GNum(vi, "height"),
            Duration = vi.ValueKind == JsonValueKind.Object && vi.TryGetProperty("durationMillis", out var d) && long.TryParse(d.ToString(), out var ms) ? TimeSpan.FromMilliseconds(ms) : null,
            // Google scrive «2024:06:02 09:30:00», senza fuso
            Taken = im.ValueKind == JsonValueKind.Object && im.TryGetProperty("time", out var t) && DateTime.TryParseExact(t.GetString(), "yyyy:MM:dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt) ? new DateTimeOffset(dt, TimeSpan.Zero) : null,
            Url = e.TryGetProperty("webViewLink", out var w) ? w.GetString() : null,
        };
    }

    private static int? GNum(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && int.TryParse(v.ToString(), out var i) && i > 0 ? i : null;
}
