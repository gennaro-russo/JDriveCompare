using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>Una cartella o un file dentro la cartella che si sta guardando. Other = i più piccoli messi insieme.</summary>
public sealed record SpaceItem(string Name, string Path, long Size, int Files, bool IsFolder, FileEntry? File = null, bool Other = false);
public sealed record SpaceTile(SpaceItem Item, double X, double Y, double W, double H);
public sealed record SpaceType(string Name, long Size, int Files);

public static class SpaceMap
{
    /// <summary>Contenuto di una cartella, dal più grande.</summary>
    public static List<SpaceItem> Children(IEnumerable<FileEntry> files, string path)
    {
        path = PathUtil.Normalize(path);
        var dirs = new Dictionary<string, (long S, int N)>();
        var res = new List<SpaceItem>();
        foreach (var f in files)
        {
            if (PathUtil.RelativeTo(f.Path, path) is not { Length: > 0 } rel || f.Size < 0) continue;
            var i = rel.IndexOf('/');
            if (i < 0) { res.Add(new(rel, f.Path, f.Size, 1, false, f)); continue; }
            var d = dirs.GetValueOrDefault(rel[..i]);
            dirs[rel[..i]] = (d.S + f.Size, d.N + 1);
        }
        res.AddRange(dirs.Select(d => new SpaceItem(d.Key, PathUtil.Combine(path, d.Key), d.Value.S, d.Value.N, true)));
        return res.OrderByDescending(x => x.Size).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static readonly (string, HashSet<string>)[] Kinds =
    [
        ("Video", MediaTypes.Video),
        ("Foto", MediaTypes.Extensions),
        ("Documenti", new(StringComparer.OrdinalIgnoreCase) { "pdf","doc","docx","xls","xlsx","ppt","pptx","txt","odt","ods","rtf","csv","epub","pages","numbers" }),
        ("Audio", new(StringComparer.OrdinalIgnoreCase) { "mp3","m4a","wav","flac","aac","ogg","opus","wma","amr" }),
        ("Archivi", new(StringComparer.OrdinalIgnoreCase) { "zip","rar","7z","gz","tar","iso","apk","exe","msi","bak" }),
    ];

    public static List<SpaceType> Types(IEnumerable<FileEntry> files)
    {
        var d = new Dictionary<string, (long S, int N)>();
        foreach (var f in files.Where(f => f.Size > 0))
        {
            var k = "Altro";
            foreach (var (n, e) in Kinds) if (e.Contains(f.Extension)) { k = n; break; }
            var c = d.GetValueOrDefault(k);
            d[k] = (c.S + f.Size, c.N + 1);
        }
        return d.Select(x => new SpaceType(x.Key, x.Value.S, x.Value.N)).OrderBy(x => x.Name == "Altro").ThenByDescending(x => x.Size).ToList();
    }

    /// <summary>
    /// Mappa a riquadri: l'area è proporzionale allo spazio. Coordinate in percentuale di un riquadro largo ratio volte l'altezza.
    /// </summary>
    public static List<SpaceTile> Layout(IReadOnlyList<SpaceItem> items, double ratio = 2, int max = 24)
    {
        var list = items.Where(i => i.Size > 0).ToList();
        long total = list.Sum(i => i.Size);
        if (total == 0) return [];
        // i riquadri troppo piccoli da vedere e toccare finiscono insieme
        var show = list.Take(max).TakeWhile(i => i.Size >= total * 0.004).ToList();
        if (show.Count < list.Count)
        {
            var rest = list.Skip(show.Count).ToList();
            show.Add(new($"Altri {rest.Count:N0}", "", rest.Sum(r => r.Size), rest.Sum(r => r.Files), false, null, true));
        }
        var res = new List<SpaceTile>();
        double x = 0, y = 0, w = ratio, h = 1, scale = ratio / total;
        int at = 0;
        while (at < show.Count)
        {
            // riga lungo il lato corto finché i riquadri diventano più quadrati
            double side = Math.Min(w, h), sum = 0, worst = double.MaxValue;
            int n = 0;
            while (at + n < show.Count)
            {
                double s = sum + show[at + n].Size * scale, big = show[at].Size * scale, small = show[at + n].Size * scale;
                if (at + n == show.Count - 1 && show[at + n].Other) (big, small) = (Math.Max(big, small), Math.Min(small, show[Math.Max(at, at + n - 1)].Size * scale));
                double r = Math.Max(side * side * big / (s * s), s * s / (side * side * small));
                if (n > 0 && r > worst) break;
                (sum, worst) = (s, r);
                n++;
            }
            double thick = sum / side, pos = 0;
            for (int i = 0; i < n; i++)
            {
                double len = show[at + i].Size * scale / thick;
                var (tx, ty, tw, th) = w >= h ? (x, y + pos, thick, len) : (x + pos, y, len, thick);
                res.Add(new(show[at + i], tx / ratio * 100, ty * 100, tw / ratio * 100, th * 100));
                pos += len;
            }
            if (w >= h) { x += thick; w -= thick; } else { y += thick; h -= thick; }
            at += n;
        }
        return res;
    }
}
