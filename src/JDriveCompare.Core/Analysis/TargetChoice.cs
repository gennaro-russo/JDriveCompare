using System.Globalization;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public enum TargetMode { NewFolder, ExistingFolder, YearMonth }

/// <summary>Dove mettere i file, deciso dall'utente. I percorsi partono dalla radice del drive.</summary>
public sealed class TargetChoice
{
    public TargetMode Mode { get; set; } = TargetMode.NewFolder;
    /// <summary>Cartella in cui creare quella nuova (vuoto = radice del drive).</summary>
    public string Parent { get; set; } = "";
    public string Name { get; set; } = DefaultName(DateTime.Now);
    public string Existing { get; set; } = "";
    /// <summary>Base di Anno/Mese.</summary>
    public string PhotoBase { get; set; } = "SkyDrive camera roll";
    /// <summary>Con Anno/Mese: dove va ciò che non ha una data certa.</summary>
    public string Other { get; set; } = "Da Google Drive";
    /// <summary>Ricrea le sottocartelle di origine; altrimenti tutti i file insieme.</summary>
    public bool KeepFolders { get; set; } = true;

    public static string DefaultName(DateTime d) => "BCK_" + d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public string Folder => Mode switch
    {
        TargetMode.NewFolder => PathUtil.Combine(Parent, Name),
        TargetMode.ExistingFolder => PathUtil.Normalize(Existing),
        _ => PathUtil.Normalize(Other),
    };

    /// <summary>Cosa non va nella scelta, o null.</summary>
    public string? Problem()
    {
        if (Mode == TargetMode.NewFolder && (Name.Trim().Length == 0 || Name.Trim() is "." or ".." || Name.IndexOfAny(['"', '*', ':', '<', '>', '?', '/', '\\', '|']) >= 0 || Name.Trim().EndsWith('.')))
            return "Scrivi un nome di cartella senza i caratteri \" * : < > ? / \\ | e senza punto finale.";
        if (Mode == TargetMode.ExistingFolder && Existing.Trim().Length == 0) return "Scegli una cartella.";
        if (Mode == TargetMode.YearMonth && Other.Trim().Length == 0) return "Indica la cartella per i file senza data.";
        return null;
    }

    /// <summary>La cartella in cui finisce il file.</summary>
    public string FolderFor(FileEntry f)
    {
        if (Mode == TargetMode.YearMonth && MediaTypes.Extensions.Contains(f.Extension) && PhotoDates.Of(f) is { Sure: true } d)
            return YearMonth.Folder(PhotoBase, d.When);
        return KeepFolders || Mode == TargetMode.YearMonth ? PathUtil.Combine(Folder, PathUtil.Parent(f.Path)) : Folder;
    }
}
