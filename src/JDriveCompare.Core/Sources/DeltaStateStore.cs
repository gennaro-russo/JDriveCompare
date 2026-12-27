using System.IO.Compression;
using System.Text.Json;

namespace JDriveCompare.Core.Sources;

/// <summary>Elenco di OneDrive salvato sul dispositivo, con il segnalibro per chiedere solo le modifiche successive.</summary>
internal sealed class DeltaState
{
    public int Version { get; set; } = 1;
    public string RootId { get; set; } = "";
    public string DeltaLink { get; set; } = "";
    public DateTimeOffset LastFull { get; set; }
    public DateTimeOffset LastSync { get; set; }
    public List<OneDriveGraphSource.GraphItem> Items { get; set; } = [];
}

internal sealed class DeltaStateStore(string file)
{
    public DeltaState? Load()
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var z = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
            var s = JsonSerializer.Deserialize<DeltaState>(z);
            return s is { Version: 1, Items.Count: > 0 } && s.DeltaLink.StartsWith("https://graph.microsoft.com/", StringComparison.Ordinal) ? s : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public void Save(DeltaState s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using (var z = new GZipStream(File.Create(file + ".tmp"), CompressionLevel.Fastest))
                JsonSerializer.Serialize(z, s);
            File.Move(file + ".tmp", file, true);
        }
        // senza copia salvata la prossima lettura sarà completa: più lenta ma corretta
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Delete(); }
    }

    public void Delete()
    {
        foreach (var f in new[] { file, file + ".tmp" })
            try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
