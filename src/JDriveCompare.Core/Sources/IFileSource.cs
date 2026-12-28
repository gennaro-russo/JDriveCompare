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

/// <summary>Spazio di un drive. Other = ciò che occupa la quota senza essere un file (Google Foto e Gmail).</summary>
public sealed record DriveQuota(long? Total, long? Used, long? Free, long? Trashed, long? Other);

public interface IQuotaSource
{
    Task<DriveQuota?> QuotaAsync(CancellationToken ct);
}

/// <summary>Sorgente che sa distinguere i file dall'identificativo, anche quando hanno lo stesso percorso.</summary>
public interface IByIdSource
{
    bool ById { get; }
}

/// <summary>Sorgente che può scaricare un file intero sul PC.</summary>
public interface IFileFetcher
{
    Task DownloadAsync(string root, FileEntry file, string localFile, CancellationToken ct);
}

/// <summary>Drive su cui si possono caricare file. I percorsi partono dalla radice del drive.</summary>
public interface IFileStore
{
    bool CanStore { get; }
    /// <summary>Carica senza mai sovrascrivere.</summary>
    Task UploadAsync(string localFile, string path, CancellationToken ct);
    /// <summary>Il file com'è adesso, o null se non c'è.</summary>
    Task<FileEntry?> StatAsync(string path, CancellationToken ct);
    Task<long?> FreeSpaceAsync(CancellationToken ct);
}

/// <summary>Uno spostamento dentro lo stesso drive (percorsi dalla radice del drive).</summary>
public sealed record MoveOp(FileEntry File, string To);

public interface IFileMover
{
    bool CanMove { get; }
    /// <summary>Sposta senza sovrascrivere. Per ogni file chiama done con null oppure il motivo del rifiuto.</summary>
    Task MoveAsync(IReadOnlyList<MoveOp> moves, Action<MoveOp, string?> done, CancellationToken ct);
}

/// <summary>Collegamento che può essere in sola lettura.</summary>
public interface IWriteAccess
{
    Task<bool> IsReadOnlyAsync(CancellationToken ct);
    /// <summary>Apre il browser per concedere la modifica e aspetta la risposta.</summary>
    Task GrantWriteAsync(CancellationToken ct);
}

public sealed record FilePreview(byte[]? Image, string Mime = "image/jpeg")
{
    public int? Width { get; init; }
    public int? Height { get; init; }
    public DateTimeOffset? Taken { get; init; }
    public TimeSpan? Duration { get; init; }
    /// <summary>Pagina per aprire il file nel drive.</summary>
    public string? Url { get; init; }
    /// <summary>Inizio del contenuto, per i file di testo.</summary>
    public string? Text { get; init; }
}

/// <summary>Sorgente i cui file si possono aprire fuori dall'app.</summary>
public interface ILinkSource
{
    /// <summary>Indirizzo del file, o della cartella che lo contiene. Per il PC è «mostra:percorso».</summary>
    Task<string?> LinkAsync(string root, FileEntry file, bool folder, CancellationToken ct);
}

public static class TextPreview
{
    private static readonly HashSet<string> Ext = new(StringComparer.OrdinalIgnoreCase) { "txt", "csv", "json", "md", "log", "xml", "ini", "srt", "yml", "yaml" };
    public static bool IsText(FileEntry f) => Ext.Contains(f.Extension) && f.Size is > 0 and < 2_000_000;
    public static string Read(byte[] b)
    {
        using var r = new StreamReader(new MemoryStream(b), System.Text.Encoding.UTF8, true);
        var c = new char[4000];
        var n = r.ReadBlock(c, 0, c.Length);
        return new string(c, 0, n) + (n == c.Length ? "\n…" : "");
    }
    /// <summary>Tipo da mostrare se la foto si può leggere così com'è.</summary>
    public static string? ImageMime(FileEntry f) => f.Size > 30_000_000 ? null : f.Extension switch
    { "jpg" or "jpeg" => "image/jpeg", "png" => "image/png", "webp" => "image/webp", "gif" => "image/gif", "bmp" => "image/bmp", _ => null };
}

public interface IPreviewSource
{
    Task<FilePreview?> PreviewAsync(string root, FileEntry file, CancellationToken ct);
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
