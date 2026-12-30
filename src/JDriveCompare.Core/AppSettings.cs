using System.Text.Json;

namespace JDriveCompare.Core;

/// <summary>Un'analisi già fatta, da ripetere con un tasto.</summary>
public sealed class SavedJob
{
    public string Kind { get; set; } = "";
    public string AId { get; set; } = "";
    public string AName { get; set; } = "";
    public string APath { get; set; } = "";
    public string? BId { get; set; }
    public string? BName { get; set; }
    public string BPath { get; set; } = "";
    public string MinSize { get; set; } = "";
    public string Types { get; set; } = "tutti";
    public string Extensions { get; set; } = "";
    public bool Verify { get; set; }
    public bool Takeout { get; set; }
    public DateTimeOffset LastRun { get; set; }

    public bool SameAs(SavedJob o) => (Kind, AId, APath, BId, BPath, MinSize, Types, Extensions) ==
                                      (o.Kind, o.AId, o.APath, o.BId, o.BPath, o.MinSize, o.Types, o.Extensions);
}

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
    /// <summary>Cartelle protette (true) o liberate dall'utente (false). Chiave: sorgente|percorso.</summary>
    public Dictionary<string, bool> FolderRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Mesi che l'utente ha già cancellato da Google Foto («2024-06» → quando).</summary>
    public Dictionary<string, DateTimeOffset> GoogleDone { get; set; } = new();
    public List<string> RecentPaths { get; set; } = [];
    public List<SavedJob> Jobs { get; set; } = [];

    public void AddJob(SavedJob j)
    {
        Jobs.RemoveAll(j.SameAs);
        Jobs.Insert(0, j);
        if (Jobs.Count > 6) Jobs.RemoveRange(6, Jobs.Count - 6);
    }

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
