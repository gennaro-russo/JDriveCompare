using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Analysis;

/// <summary>
/// Copia su disco degli elenchi letti: dopo un errore (es. rete caduta) un nuovo tentativo
/// non deve rileggere da capo un drive di decine di migliaia di file.
/// </summary>
public sealed class ListingCache(string dir)
{
    private sealed record Dto(string P, long S, DateTimeOffset? M, DateTimeOffset? T, string? I, Dictionary<string, string>? H, DateTimeOffset? X = null);
    private sealed record Doc(DateTimeOffset When, List<Dto> Files);
    public sealed record Cached(DateTimeOffset When, List<FileEntry> Files);

    public static string Key(string sourceId, string root, IEnumerable<string> excluded)
    {
        var raw = $"{sourceId}|{root.Trim().ToLowerInvariant()}|{string.Join(",", excluded.Order())}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..24].ToLowerInvariant();
    }

    private string PathOf(string key) => Path.Combine(dir, key + ".json");

    public void Save(string key, List<FileEntry> files)
    {
        Directory.CreateDirectory(dir);
        var doc = new Doc(DateTimeOffset.UtcNow,
            files.Select(f => new Dto(f.Path, f.Size, f.ModTime, f.Taken, f.Id, f.Hashes.Count > 0 ? new(f.Hashes) : null, f.PhotoTaken)).ToList());
        var tmp = PathOf(key) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc));
        File.Move(tmp, PathOf(key), true);
    }

    public Cached? TryLoad(string key, TimeSpan maxAge)
    {
        try
        {
            var p = PathOf(key);
            if (!File.Exists(p)) return null;
            var doc = JsonSerializer.Deserialize<Doc>(File.ReadAllText(p));
            if (doc == null || DateTimeOffset.UtcNow - doc.When > maxAge) return null;
            var files = doc.Files.Select(d =>
            {
                var e = new FileEntry { Path = d.P, Size = d.S, ModTime = d.M, Id = d.I, Taken = d.T, PhotoTaken = d.X };
                if (d.H != null) foreach (var (k, v) in d.H) e.Hashes[k] = v;
                return e;
            }).ToList();
            return new Cached(doc.When, files);
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    public void Clear()
    {
        if (Directory.Exists(dir))
            foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
    }
}
