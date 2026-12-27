using System.Text;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;
using JDriveCompare.Core.Net;

namespace JDriveCompare.Tests;

/// <summary>Sorgente in memoria: contenuto noto, hash nativi a scelta.</summary>
public sealed class FakeSource(string id, bool remote, params string[] nativeHashes) : IFileSource
{
    private readonly Dictionary<string, (byte[] Data, DateTimeOffset Mod)> _files = new();
    public int Downloaded { get; private set; }
    public int Listed { get; private set; }
    /// <summary>Quante volte la prossima lettura deve fallire per "rete assente".</summary>
    public int FailListings { get; set; }

    public FakeSource Add(string path, byte[] data, DateTimeOffset? mod = null)
    {
        _files[path] = (data, mod ?? new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero));
        return this;
    }

    public FakeSource Add(string path, string text, DateTimeOffset? mod = null) => Add(path, Encoding.UTF8.GetBytes(text), mod);

    public void Remove(string path) => _files.Remove(path);
    public string Id => id;
    public string DisplayName => id;
    public bool IsRemote => remote;
    public string DisplayPath(string root) => $"{id}:{root}";

    public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FolderEntry>>([]);

    public Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct)
    {
        Listed++;
        if (FailListings > 0) { FailListings--; throw new NetworkException("dial tcp: lookup graph.microsoft.com: no such host"); }
        var res = new List<FileEntry>();
        foreach (var (p, (data, mod)) in _files)
        {
            var rel = PathUtil.RelativeTo(p, root);
            if (string.IsNullOrEmpty(rel)) continue;
            var e = new FileEntry { Path = rel, Size = data.Length, ModTime = mod, Id = p };
            foreach (var h in nativeHashes) e.Hashes[h] = Hash(data, h);
            res.Add(e);
        }
        return Task.FromResult(res);
    }

    public static string Hash(byte[] data, string type)
    {
        using var h = HashUtil.Create(type);
        return HashUtil.ToHex(h.ComputeHash(data));
    }

    public Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string hashType,
        IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var res = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance);
        foreach (var f in files)
        {
            Downloaded++;
            res[f] = Hash(_files[f.Id!].Data, hashType);
        }
        return Task.FromResult(res);
    }

    public Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct) =>
        Task.FromResult<Stream?>(new MemoryStream(_files[PathUtil.Combine(root, file.Path)].Data));
}
