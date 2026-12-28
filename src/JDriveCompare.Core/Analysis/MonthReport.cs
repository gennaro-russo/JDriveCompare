using System.Text.RegularExpressions;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>Un mese dell'esportazione di Google Foto. Month 0 = mese non noto; Year 0 = senza data.</summary>
public sealed record MonthLine(int Year, int Month, List<MatchRow> Rows, int Safe)
{
    public int Left => Rows.Count - Safe;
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
