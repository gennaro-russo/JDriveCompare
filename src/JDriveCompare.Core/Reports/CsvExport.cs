using System.Text;
using JDriveCompare.Core.Analysis;

namespace JDriveCompare.Core.Reports;

/// <summary>Esporta i risultati in CSV per Excel (separatore ';', UTF-8 con BOM) e in liste di percorsi.</summary>
public static class CsvExport
{
    private static string Q(string? s)
    {
        s ??= "";
        return s.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    private static string Line(params object?[] cells) => string.Join(";", cells.Select(c => Q(c?.ToString())));

    public static string Build(AnalysisResult r) => r switch
    {
        SearchResult s => Search(s),
        CompareResult c => Compare(c),
        DuplicatesResult d => Duplicates(d),
        _ => "",
    };

    /// <summary>Mappa degli archivi: un file per riga, con nome, dimensione e impronta.</summary>
    public static string ZipMap(SearchResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Line("archivio", "percorso_nell_archivio", "nome", "dimensione_byte", "tipo_hash", "hash", "data_scatto", "esito", "copia"));
        foreach (var row in r.Rows)
        {
            var f = row.Source;
            var (zip, inside) = JDriveCompare.Core.Sources.TakeoutZipSource.Split(f);
            var type = r.HashUsed != null && f.Hashes.ContainsKey(r.HashUsed) ? r.HashUsed : f.Hashes.Keys.FirstOrDefault() ?? "";
            sb.AppendLine(Line(zip, inside, f.Name, f.Size, type, f.Hashes.GetValueOrDefault(type), PhotoDates.Of(f) is { Sure: true } d ? d.When.ToString("yyyy-MM-dd HH:mm:ss") : "",
                StatusInfo.Title(row.Status), row.CopiedTo ?? row.Match?.Path));
        }
        return sb.ToString();
    }

    public static string Search(SearchResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Line("stato", "cancellabile", "percorso_sorgente", "dimensione_byte", "dimensione", "data_sorgente",
            "percorso_destinazione", "data_destinazione", "hash_" + (r.HashUsed ?? "")));
        var ok = r.Deletable(false).ToHashSet();
        foreach (var row in r.Rows.OrderBy(x => x.Status).ThenByDescending(x => x.Source.Size))
            sb.AppendLine(Line(StatusInfo.Title(row.Status), row.Status == MatchStatus.IdenticalHash && !ok.Contains(row) ? Deletable.No : StatusInfo.Deletable(row.Status), row.Source.Path, row.Source.Size,
                Format.Bytes(row.Source.Size), Format.Date(row.Source.Date), row.Match?.Path, Format.Date(row.Match?.Date),
                r.HashUsed != null ? row.Source.Hashes.GetValueOrDefault(r.HashUsed) : ""));
        return sb.ToString();
    }

    public static string Compare(CompareResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Line("stato", "percorso", "dim_A", "data_A", "dim_B", "data_B"));
        foreach (var row in r.Rows.OrderBy(x => x.Status).ThenByDescending(x => x.Any.Size))
            sb.AppendLine(Line(CompareResult.StatusTitle(row.Status), row.Any.Path, row.A?.Size, Format.Date(row.A?.ModTime),
                row.B?.Size, Format.Date(row.B?.ModTime)));
        return sb.ToString();
    }

    public static string Duplicates(DuplicatesResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Line("gruppo", "criterio", "azione", "percorso", "dimensione_byte", "dimensione", "data"));
        int i = 0;
        foreach (var g in r.Groups)
        {
            i++;
            for (int j = 0; j < g.Files.Count; j++)
            {
                var f = g.Files[j];
                sb.AppendLine(Line(i, g.Criterion, j == 0 ? "TIENI" : "DOPPIONE", f.Path, f.Size, Format.Bytes(f.Size), Format.Date(f.ModTime)));
            }
        }
        return sb.ToString();
    }

    /// <summary>Elenco di percorsi (uno per riga), utilizzabile con rclone --files-from-raw.</summary>
    public static string PathList(IEnumerable<string> paths) => string.Join("\n", paths);

    public static byte[] ToExcelBytes(string csv) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv)];
}
