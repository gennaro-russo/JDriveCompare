using System.Text.Json;

namespace JDriveCompare.Core;

public sealed class AppSettings
{
    public string? MicrosoftClientId { get; set; }
    public string MicrosoftTenant { get; set; } = "consumers";
    public string? GoogleClientId { get; set; }
    public string RclonePath { get; set; } = "rclone";
    public string? RcloneConfig { get; set; }
    public int DateToleranceSeconds { get; set; } = 120;
    public string Theme { get; set; } = "auto"; // auto, chiaro, scuro
    /// <summary>Cartelle da non leggere mai (a qualunque livello).</summary>
    public List<string> ExcludedFolders { get; set; } = [.. Sources.ListContext.DefaultExcludedFolders];
    public List<string> RecentPaths { get; set; } = [];

    public void AddRecent(string display)
    {
        RecentPaths.Remove(display);
        RecentPaths.Insert(0, display);
        if (RecentPaths.Count > 10) RecentPaths.RemoveRange(10, RecentPaths.Count - 10);
    }
}

/// <summary>Salva le impostazioni in un file JSON nella cartella dati dell'app.</summary>
public sealed class SettingsStore(string filePath)
{
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };
    public AppSettings Current { get; private set; } = Load(filePath);

    private static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new();
        }
        catch (JsonException) { }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, JsonSerializer.Serialize(Current, Opt));
    }
}
