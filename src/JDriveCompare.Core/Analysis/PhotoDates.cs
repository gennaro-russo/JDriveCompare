using System.Globalization;
using System.Text.RegularExpressions;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>Quando è stata scattata una foto, dai dati disponibili senza scaricarla.</summary>
public static partial class PhotoDates
{
    [GeneratedRegex(@"(?<!\d)(?<y>20\d{2}|19[89]\d)(?<s>[-_.]?)(?<m>0[1-9]|1[0-2])\k<s>(?<d>0[1-9]|[12]\d|3[01])(?:(?:[ _\-T.]|alle|ore|at)*(?<h>[01]\d|2[0-3])[-_.:h]?(?<n>[0-5]\d)[-_.:m]?(?<c>[0-5]\d)|(?!\d))")]
    private static partial Regex DateRx();
    [GeneratedRegex(@"(?<!\d)1\d{12}(?!\d)")]
    private static partial Regex EpochRx();

    /// <summary>Data scritta nel nome del file (IMG_20240602_093000, IMG-20240602-WA0001, 1684651226258…).</summary>
    public static (DateTime When, bool HasTime)? FromName(string name)
    {
        var max = DateTime.Now.AddDays(2);
        foreach (Match m in DateRx().Matches(name))
        {
            int I(string g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
            if (I("d") > DateTime.DaysInMonth(I("y"), I("m"))) continue;
            bool time = m.Groups["h"].Success;
            var d = new DateTime(I("y"), I("m"), I("d"), time ? I("h") : 0, time ? I("n") : 0, time ? I("c") : 0);
            if (d <= max) return (d, time);
        }
        if (EpochRx().Match(name) is { Success: true } e)
        {
            var d = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(e.Value, CultureInfo.InvariantCulture)).LocalDateTime;
            if (d.Year >= 2005 && d <= max) return (d, true);
        }
        return null;
    }

    /// <summary>Sure = false quando resta solo la data del file, che può essere quella di una copia.</summary>
    public static (DateTime When, bool Sure)? Of(FileEntry f)
    {
        // data scritta da Google Foto nell'esportazione
        if (f.Taken is { } g && g.Year >= 1970) return (g.LocalDateTime, true);
        var name = FromName(f.Name);
        DateTime? exif = f.PhotoTaken is { } t && t.Year >= 1995 && t < DateTimeOffset.Now.AddDays(2) ? t.DateTime : null;
        // scarto di poche ore = fuso orario: l'ora scritta nel nome è quella locale
        if (exif is { } x) return (name is { } n && Math.Abs((n.When - x).TotalHours) <= 26 ? n.When : x, true);
        if (name is { } nn) return (nn.When, true);
        return f.ModTime is { } m && m.Year >= 1995 ? (m.LocalDateTime, false) : null;
    }
}

/// <summary>Struttura «cartella base / anno / mese», come la crea il rullino di OneDrive.</summary>
public static partial class YearMonth
{
    [GeneratedRegex(@"^(?:(?<b>.*)/)?(?:19|20)\d{2}/(?:0[1-9]|1[0-2])/[^/]+$")]
    private static partial Regex Rx();

    public static string Folder(string baseFolder, DateTime d) => PathUtil.Combine(baseFolder, d.ToString("yyyy'/'MM", CultureInfo.InvariantCulture));

    public static bool IsIn(string baseFolder, string path) =>
        Rx().Match(path) is { Success: true } m && m.Groups["b"].Value.Equals(PathUtil.Normalize(baseFolder), StringComparison.OrdinalIgnoreCase);

    /// <summary>La cartella che contiene già più foto divise per anno e mese, o null.</summary>
    public static string? Detect(IEnumerable<FileEntry> files) => files.Where(f => MediaTypes.Extensions.Contains(f.Extension))
        .Select(f => Rx().Match(f.Path)).Where(m => m.Success)
        .GroupBy(m => m.Groups["b"].Value, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
}

/// <summary>Sceglie un percorso libero, senza mai sovrascrivere.</summary>
internal sealed class FreePaths(IEnumerable<FileEntry> existing)
{
    private readonly Dictionary<string, FileEntry> _used = existing.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Identical = nella cartella c'è già lo stesso contenuto con quel nome.</summary>
    public (string Path, bool Identical) Take(string dir, FileEntry f)
    {
        var name = f.Name;
        int dot = name.LastIndexOf('.');
        var (stem, ext) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (int i = 1; ; i++)
        {
            var p = PathUtil.Combine(dir, i == 1 ? name : $"{stem} ({i}){ext}");
            if (!_used.TryGetValue(p, out var u)) { _used[p] = f; return (p, false); }
            if (!ReferenceEquals(u, f) && u.Size == f.Size && f.Size > 0 && u.Hashes.Any(h => f.Hashes.GetValueOrDefault(h.Key) == h.Value)) return (p, true);
        }
    }

    public void Release(string path) => _used.Remove(path);
}
