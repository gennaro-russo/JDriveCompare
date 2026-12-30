using System.Text.RegularExpressions;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>Un mese dell'esportazione di Google Foto. Month 0 = mese non noto; Year 0 = senza data.</summary>
public sealed record MonthLine(int Year, int Month, List<MatchRow> Rows, int Safe)
{
    public int Left => Rows.Count - Safe;
    public string Key => $"{Year:0000}-{Month:00}";

    /// <summary>
    /// Quanti elementi dovrebbero vedersi in Google Foto: senza le copie negli album, le versioni modificate
    /// e i brevi video delle foto in movimento, che lì sono un elemento solo con la foto.
    /// </summary>
    public int Expected
    {
        get
        {
            var u = Rows.Select(r => r.Source).DistinctBy(f => f.Hashes.Count > 0 ? f.Size + "|" + f.Hashes.Values.First() : f.Path).ToList();
            static string Dir(Models.FileEntry f) => PathUtil.Parent(TakeoutZipSource.Split(f).Inside).ToLowerInvariant();
            static string Stem(string n) => n.LastIndexOf('.') is > 0 and var i ? n[..i] : n;
            var plain = u.Where(f => !TakeoutZipSource.IsEdited(f.Name)).Select(f => (Dir(f), TakeoutZipSource.PhotoKey(f.Name))).ToHashSet();
            var photos = u.Where(f => !Models.MediaTypes.Video.Contains(f.Extension)).Select(f => (Dir(f), Stem(f.LowerName))).ToHashSet();
            return u.Count(f => !(TakeoutZipSource.IsEdited(f.Name) && plain.Contains((Dir(f), TakeoutZipSource.PhotoKey(f.Name))))
                && !(Models.MediaTypes.Video.Contains(f.Extension) && photos.Contains((Dir(f), Stem(f.LowerName)))));
        }
    }
    public long Bytes => Rows.Sum(r => r.Source.Size);
}

/// <summary>Quali mesi di Google Foto sono già tutti nella destinazione.</summary>
public static partial class MonthReport
{
    [GeneratedRegex(@"(?:Foto del|Photos from) (\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex YearFolder();

    /// <summary>Al sicuro: copia identica fuori dalla sorgente, copiato dall'app, o riconosciuto dall'utente.</summary>
    public static bool IsSafe(MatchRow r) => r.Status == MatchStatus.IdenticalHash || r.CopiedTo != null || r.Verdict == Verdict.Same;

    public static List<MonthLine> Build(SearchResult r) => r.Rows.GroupBy(x =>
        {
            if (PhotoDates.Of(x.Source) is { Sure: true } d) return (d.When.Year, d.When.Month);
            return YearFolder().Match(x.Source.Path) is { Success: true } m ? (int.Parse(m.Groups[1].Value), 0) : (0, 0);
        })
        .Select(g => new MonthLine(g.Key.Item1, g.Key.Item2, g.ToList(), g.Count(IsSafe)))
        .OrderByDescending(m => m.Year).ThenByDescending(m => m.Month).ToList();
}
