namespace JDriveCompare.Core.Models;

/// <summary>Un file elencato da una sorgente (rclone, OneDrive, Google Drive, cartella locale).</summary>
public sealed class FileEntry
{
    /// <summary>Percorso relativo alla radice analizzata, con separatore '/'.</summary>
    public required string Path { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string LowerName => Name.ToLowerInvariant();
    public long Size { get; init; }
    public DateTimeOffset? ModTime { get; init; }
    /// <summary>Data di scatto (Google Takeout), se nota.</summary>
    public DateTimeOffset? Taken { get; set; }
    public DateTimeOffset? Date => Taken ?? ModTime;
    /// <summary>Data di scatto letta da OneDrive (EXIF). Non entra nei confronti: serve a riordinare e a trovare foto simili.</summary>
    public DateTimeOffset? PhotoTaken { get; init; }
    /// <summary>Hash noti: tipo minuscolo (md5, quickxor, sha1) → valore esadecimale minuscolo.</summary>
    public Dictionary<string, string> Hashes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Nella stessa cartella c'è un altro file con lo stesso nome (possibile su Google Drive): il percorso non basta a distinguerlo.</summary>
    public bool SamePath { get; set; }
    /// <summary>Identificativo nel servizio (id OneDrive/Google), serve per scaricare.</summary>
    public string? Id { get; init; }

    public string Extension
    {
        get
        {
            var i = Name.LastIndexOf('.');
            return i >= 0 ? Name[(i + 1)..].ToLowerInvariant() : "";
        }
    }

    public override string ToString() => $"{Path} ({Size} B)";
}

public sealed record FolderEntry(string Path, string Name);

public static class HashTypes
{
    public const string Md5 = "md5";
    public const string QuickXor = "quickxor";
    public const string Sha1 = "sha1";
    public static readonly string[] Preference = [Md5, Sha1, QuickXor, "sha256", "crc32"];

    public static string? Pick(IEnumerable<string> types)
    {
        var set = new HashSet<string>(types, StringComparer.OrdinalIgnoreCase);
        foreach (var h in Preference)
            if (set.Contains(h)) return h;
        return set.OrderBy(x => x).FirstOrDefault();
    }

    /// <summary>Hash di cui il servizio è capace di calcolare in locale (scaricando il file).</summary>
    public static readonly string[] Computable = [Md5, QuickXor, Sha1];
}

public static class MediaTypes
{
    public static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { "mp4","mov","m4v","avi","mkv","3gp","3g2","mts","m2ts","wmv","webm","mpg","mpeg" };

    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg","jpeg","png","heic","heif","gif","webp","bmp","tif","tiff",
        "dng","raw","cr2","cr3","nef","arw","orf","rw2","srw",
        "mp4","mov","m4v","avi","mkv","3gp","3g2","mts","m2ts","wmv","webm","mpg","mpeg",
    };
}
