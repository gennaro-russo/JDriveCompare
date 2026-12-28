using System.Text.RegularExpressions;
using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Analysis;

/// <summary>
/// Per i file senza copia identica cerca quelli che potrebbero essere la stessa foto (ridotta, modificata, rinominata).
/// È solo un suggerimento: decide l'utente guardandole.
/// </summary>
public static partial class SimilarFinder
{
    public const int Max = 4;

    [GeneratedRegex(@"(?:[ _-]*\(\d+\)|[ _-]*(?:modificat[oa]|edited|copia|copy|effects|collage|compressed)|~\d+|_\d)+$", RegexOptions.IgnoreCase)]
    private static partial Regex Tail();

    internal static string Stem(string name)
    {
        var i = name.LastIndexOf('.');
        var s = (i > 0 ? name[..i] : name).ToLowerInvariant();
        var t = Tail().Replace(s, "");
        return t.Length >= 4 ? t : s;
    }

    private static int Kind(FileEntry f) => MediaTypes.Video.Contains(f.Extension) ? 2 : MediaTypes.Extensions.Contains(f.Extension) ? 1 : 0;
    private static long? Sec(DateTime? d) => d is { } x ? x.Ticks / TimeSpan.TicksPerSecond : null;
    private static long? NameSec(FileEntry f) => PhotoDates.FromName(f.Name) is { HasTime: true } n ? Sec(n.When) : null;

    public static void Run(SearchResult r)
    {
        var rows = r.Rows.Where(x => x.Status != MatchStatus.IdenticalHash && x.Source.Size > 0).ToList();
        foreach (var x in r.Rows) if (x.Status == MatchStatus.IdenticalHash) x.Similar = [];
        if (rows.Count == 0) return;
        var all = r.DestinationIndex.Values.SelectMany(v => v).Where(b => b.Size > 0).ToList();
        var byStem = all.ToLookup(b => (Kind(b), Stem(b.Name)));
        var media = all.Where(b => Kind(b) > 0).ToList();
        // ora di scatto al secondo: dal nome, dai dati della foto, dalla data del file
        var byName = media.Select(b => (b, s: NameSec(b))).Where(x => x.s != null).ToLookup(x => (Kind(x.b), x.s!.Value), x => x.b);
        var byDate = media.Select(b => (b, s: Sec((b.PhotoTaken ?? b.ModTime)?.UtcDateTime))).Where(x => x.s != null).ToLookup(x => (Kind(x.b), x.s!.Value), x => x.b);

        foreach (var row in rows)
        {
            var a = row.Source;
            int k = Kind(a);
            var found = new Dictionary<FileEntry, int>(ReferenceEqualityComparer.Instance);
            void Add(IEnumerable<FileEntry> l, int score)
            {
                foreach (var b in l) if (!r.IsSelf(a, b) && score > found.GetValueOrDefault(b)) found[b] = score;
            }
            foreach (var b in byStem[(k, Stem(a.Name))])
                Add([b], b.LowerName == a.LowerName ? 100 : k > 0 ? 80 : 0);
            if (k > 0)
            {
                if (NameSec(a) is { } ns) for (long d = -1; d <= 1; d++) Add(Few(byName[(k, ns + d)]), 75);
                if (Sec(a.Date?.UtcDateTime) is { } ds)
                    // i servizi scrivono l'ora di scatto con o senza fuso: stesso secondo, ore diverse
                    for (int h = -2; h <= 2; h++) Add(Few(byDate[(k, ds + h * 3600)]).Where(b => !OtherDay(a, b)), h == 0 ? 60 : 40);
            }
            // l'analisi senza verifica ha già un candidato
            if (row.Match != null && row.Status is not MatchStatus.SizeOnly) Add([row.Match], 90);
            row.Similar = found.Where(x => x.Value > 0).OrderByDescending(x => x.Value).ThenBy(x => Math.Abs(x.Key.Size - a.Size)).Take(Max).Select(x => x.Key).ToList();
        }
    }

    // nomi con date diverse: la data del file uguale è solo quella di una copia
    private static bool OtherDay(FileEntry a, FileEntry b) =>
        PhotoDates.FromName(a.Name) is { } x && PhotoDates.FromName(b.Name) is { } y && Math.Abs((x.When - y.When).TotalHours) > 26;

    // molte foto nello stesso secondo = data di copia, non di scatto
    private static IEnumerable<FileEntry> Few(IEnumerable<FileEntry> l) { var t = l.Take(9).ToList(); return t.Count > 8 ? [] : t; }
}
