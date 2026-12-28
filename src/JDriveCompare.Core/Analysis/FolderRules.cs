using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>
/// Cartelle che l'app non copia, non sposta e non cancella. Vale la regola dell'utente sulla cartella più vicina;
/// se non ce n'è, sono protette quelle che contengono i dati di un'app.
/// </summary>
public static class FolderRules
{
    public static string Key(string sourceId, string path) => sourceId + "|" + PathUtil.Normalize(path);

    public static bool IsProtected(IReadOnlyDictionary<string, bool> rules, string sourceId, IReadOnlyCollection<string> appFolders, string path)
    {
        for (var p = PathUtil.Normalize(path); ; p = PathUtil.Parent(p))
        {
            if (rules.TryGetValue(Key(sourceId, p), out var v)) return v;
            if (p.Length > 0 && appFolders.Contains(p)) return true;
            if (p.Length == 0) return false;
        }
    }

    /// <summary>Cambia la regola di una cartella; quelle delle sottocartelle non servono più.</summary>
    public static void Set(IDictionary<string, bool> rules, string sourceId, string path, bool protect)
    {
        var k = Key(sourceId, path);
        foreach (var x in rules.Keys.Where(x => x.StartsWith(k + "/", StringComparison.OrdinalIgnoreCase)).ToList()) rules.Remove(x);
        rules[k] = protect;
    }

    private static readonly HashSet<string> DataExt = new(StringComparer.OrdinalIgnoreCase) { "json", "db", "db3", "sqlite", "sqlite3", "realm" };

    // i .json di Google Takeout accompagnano le foto: non sono dati di un'app
    private static bool IsData(FileEntry f) => DataExt.Contains(f.Extension) && !f.Path.Contains("Takeout", StringComparison.OrdinalIgnoreCase)
        && !f.Path.Contains("Google Foto", StringComparison.OrdinalIgnoreCase) && !f.Path.Contains("Google Photos", StringComparison.OrdinalIgnoreCase)
        && !MediaTypes.Extensions.Any(e => f.LowerName.Contains("." + e + "."));

    /// <summary>Le cartelle più in alto in cui almeno metà dei file sono dati di un programma.</summary>
    public static List<string> DetectApps(IEnumerable<FileEntry> files)
    {
        var n = new Dictionary<string, (int All, int Data)>();
        foreach (var f in files)
        {
            var d = IsData(f) ? 1 : 0;
            for (var p = PathUtil.Parent(f.Path); p.Length > 0; p = PathUtil.Parent(p))
            {
                var c = n.GetValueOrDefault(p);
                n[p] = (c.All + 1, c.Data + d);
            }
        }
        var hit = n.Where(x => x.Value.Data > 0 && x.Value.Data * 2 >= x.Value.All).Select(x => x.Key).ToHashSet();
        bool Inside(string p) { for (p = PathUtil.Parent(p); p.Length > 0; p = PathUtil.Parent(p)) if (hit.Contains(p)) return true; return false; }
        return hit.Where(p => !Inside(p)).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
