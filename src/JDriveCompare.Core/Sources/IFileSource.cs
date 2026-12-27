using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Sources;

/// <summary>Una "posizione" analizzabile: sorgente + cartella.</summary>
public sealed record Location(IFileSource Source, string Root)
{
    public string Display => Source.DisplayPath(Root);
}

/// <summary>Contesto di un elenco: cartelle da saltare e avvisi raccolti (cartelle non leggibili ecc.).</summary>
public sealed class ListContext
{
    public static readonly string[] DefaultExcludedFolders =
        ["node_modules", ".git", ".svn", ".vs", "__pycache__", "Vault personale", "Personal Vault"];

    public IReadOnlyList<string> ExcludedFolders { get; init; } = DefaultExcludedFolders;
    public List<string> Warnings { get; } = [];

    public bool IsExcluded(string relPath) =>
        relPath.Split('/').SkipLast(1).Any(seg => ExcludedFolders.Contains(seg, StringComparer.OrdinalIgnoreCase));
}

public sealed record HashProgress(int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, string? Current);

public interface IFileSource
{
    /// <summary>Identificativo stabile (es. "rclone:gdrive", "onedrive", "gdrive").</summary>
    string Id { get; }
    /// <summary>Nome mostrato all'utente.</summary>
    string DisplayName { get; }
    /// <summary>True se elencare un file non richiede di leggerne il contenuto (cloud).</summary>
    bool IsRemote { get; }

    string DisplayPath(string root);

    Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct);

    Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct);

    /// <summary>
    /// Calcola l'hash dei file indicati (scaricandoli in streaming se serve). Ritorna FileEntry → hash.
    /// I file non leggibili (o con percorso ambiguo) restano fuori dal risultato.
    /// </summary>
    Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string hashType,
        IProgress<HashProgress>? progress, CancellationToken ct);

    /// <summary>Legge un file (es. i .json di Takeout). Può ritornare null se non supportato.</summary>
    Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct);
}

/// <summary>Sorgente da cui si possono cancellare file (usata solo da SafeDelete, dopo la conferma).</summary>
public interface IFileDeleter
{
    bool CanDelete { get; }
    /// <summary>True se i file non passano da un cestino.</summary>
    bool IsPermanent { get; }
    /// <summary>Dove finiscono i file cancellati, da mostrare prima della conferma.</summary>
    string TrashNote { get; }
    /// <param name="confirmed">Chiamata per ogni file di cui si è già controllato che non c'è più (facoltativo).</param>
    Task DeleteAsync(string root, IReadOnlyList<FileEntry> files, IProgress<HashProgress>? progress, Action<FileEntry> confirmed, CancellationToken ct);
}

public static class PathUtil
{
    public static string Normalize(string? p)
    {
        p = (p ?? "").Replace('\\', '/').Trim();
        while (p.Contains("//")) p = p.Replace("//", "/");
        return p.Trim('/');
    }

    public static string Combine(string a, string b)
    {
        a = Normalize(a); b = Normalize(b);
        return a.Length == 0 ? b : b.Length == 0 ? a : a + "/" + b;
    }

    /// <summary>Ritorna il percorso relativo a root, o null se non è dentro root.</summary>
    public static string? RelativeTo(string fullPath, string root)
    {
        fullPath = Normalize(fullPath); root = Normalize(root);
        if (root.Length == 0) return fullPath;
        if (fullPath.Equals(root, StringComparison.OrdinalIgnoreCase)) return "";
        if (fullPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return fullPath[(root.Length + 1)..];
        return null;
    }

    /// <summary>Unisce radice e relativo anche per percorsi locali Windows.</summary>
    public static string FullKey(string root, string rel) => Combine(root, rel).ToLowerInvariant();

    public static string Parent(string p)
    {
        p = Normalize(p);
        var i = p.LastIndexOf('/');
        return i < 0 ? "" : p[..i];
    }
}
