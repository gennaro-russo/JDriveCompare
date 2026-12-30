using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public sealed class AnalysisOptions
{
    public long MinSize { get; set; }
    public long MaxSize { get; set; }
    public bool MediaOnly { get; set; }
    /// <summary>Estensioni ammesse (senza punto). Se valorizzato vince su MediaOnly.</summary>
    public HashSet<string>? Extensions { get; set; }
    public bool Verify { get; set; }
    public bool VerifyOnlySameName { get; set; }
    public int DateToleranceSeconds { get; set; } = 120;
    /// <summary>Legge la data di scatto dai .json di Google Takeout (solo cartelle locali).</summary>
    public bool UseTakeout { get; set; }
    /// <summary>Cartelle da non leggere (node_modules, Vault personale…).</summary>
    public IReadOnlyList<string> ExcludedFolders { get; set; } = ListContext.DefaultExcludedFolders;
    /// <summary>Riusa gli elenchi letti negli ultimi N minuti (0 = rileggi sempre).</summary>
    public int ReuseListingMinutes { get; set; }
}

public enum MatchStatus
{
    IdenticalHash,
    NameSizeDate,
    NameSize,
    RenamedSizeDate,
    SizeOnly,
    NameOnly,
    ContentDifferent,
    Missing,
}

public enum Deletable { Si, Probabile, Verificare, No }

public static class StatusInfo
{
    public static string Title(MatchStatus s) => s switch
    {
        MatchStatus.IdenticalHash => "Identico (hash verificato)",
        MatchStatus.NameSizeDate => "Non verificato: nome, dimensione e data uguali",
        MatchStatus.NameSize => "Non verificato: nome e dimensione uguali",
        MatchStatus.RenamedSizeDate => "Possibile file rinominato",
        MatchStatus.SizeOnly => "Solo stessa dimensione",
        MatchStatus.NameOnly => "Stesso nome, dimensione diversa",
        MatchStatus.ContentDifferent => "Contenuto diverso",
        MatchStatus.Missing => "Mancante",
        _ => s.ToString(),
    };

    public static string Help(MatchStatus s) => s switch
    {
        MatchStatus.IdenticalHash => "Il contenuto è identico byte per byte: puoi cancellarlo dalla sorgente.",
        MatchStatus.NameSizeDate => "Molto probabilmente è lo stesso file, ma il contenuto non è stato confrontato: la verifica era spenta o saltata, il file non si è potuto leggere, oppure il drive non fornisce l'impronta. Ripeti l'analisi con «Verifica il contenuto».",
        MatchStatus.NameSize => "Stesso nome e dimensione ma data diversa. Verifica con l'hash.",
        MatchStatus.RenamedSizeDate => "Nome diverso ma stessa dimensione e data: forse rinominato.",
        MatchStatus.SizeOnly => "Coincide solo la dimensione: indizio debole.",
        MatchStatus.NameOnly => "Esiste un file con lo stesso nome ma dimensione diversa (compresso o modificato?).",
        MatchStatus.ContentDifferent => "Stesso nome e dimensione ma il contenuto è diverso.",
        MatchStatus.Missing => "Non trovato nella destinazione: copialo prima di cancellare.",
        _ => "",
    };

    public static Deletable Deletable(MatchStatus s) => s switch
    {
        MatchStatus.IdenticalHash => Analysis.Deletable.Si,
        MatchStatus.NameSizeDate or MatchStatus.NameSize => Analysis.Deletable.Probabile,
        MatchStatus.RenamedSizeDate => Analysis.Deletable.Verificare,
        _ => Analysis.Deletable.No,
    };

    /// <summary>Classe CSS: ok, likely, check, bad.</summary>
    public static string Css(MatchStatus s) => s switch
    {
        MatchStatus.IdenticalHash => "ok",
        MatchStatus.NameSizeDate or MatchStatus.NameSize => "likely",
        MatchStatus.RenamedSizeDate or MatchStatus.SizeOnly or MatchStatus.NameOnly => "check",
        _ => "bad",
    };
}

public sealed class MatchRow
{
    public MatchStatus Status { get; set; }
    public required FileEntry Source { get; init; }
    public FileEntry? Match { get; set; }
    /// <summary>File della destinazione che potrebbero essere la stessa foto (il più probabile per primo).</summary>
    public List<FileEntry> Similar { get; set; } = [];
    /// <summary>Risposta data dall'utente guardando i due file.</summary>
    public Verdict Verdict { get; set; }
    /// <summary>Percorso nella destinazione se l'app l'ha già copiato.</summary>
    public string? CopiedTo { get; set; }
}

public enum Verdict { None, Same, Different }

public sealed class VerifyPlan
{
    public required string HashType { get; init; }
    public List<FileEntry> NeedA { get; } = [];
    public List<FileEntry> NeedB { get; } = [];
    public long Bytes => NeedA.Sum(f => f.Size) + NeedB.Sum(f => f.Size);
    public int Files => NeedA.Count + NeedB.Count;
    public bool IsEmpty => Files == 0;
}

public abstract class AnalysisResult
{
    public DateTimeOffset When { get; init; } = DateTimeOffset.Now;
    /// <summary>Quando è stato ricontrollato, dopo copie e spostamenti, che ogni copia ci sia davvero.</summary>
    public DateTimeOffset? CheckedAt { get; set; }
    /// <summary>Nome con cui è salvata su disco.</summary>
    public string? StoreId { get; set; }
    public string? HashUsed { get; set; }
    public VerifyPlan? PendingVerify { get; set; }
    public bool Verified { get; set; }
    public List<string> Notes { get; } = [];
    public abstract string Kind { get; }
    public abstract string Title { get; }
}

public sealed class SearchResult : AnalysisResult
{
    public required Location Source { get; init; }
    public required Location Destination { get; init; }
    public List<MatchRow> Rows { get; } = [];
    public int DestinationCount { get; set; }
    internal Dictionary<long, List<FileEntry>> DestinationIndex { get; set; } = [];
    internal Func<FileEntry, FileEntry, bool> IsSelf { get; set; } = (a, b) => ReferenceEquals(a, b);
    public bool SameSource { get; set; }
    /// <summary>La copia sta dentro la cartella sorgente: cancellando entrambe non resterebbe nulla.</summary>
    internal Func<FileEntry, bool> InSource { get; set; } = _ => false;

    /// <summary>Regole per non scambiare un file con se stesso quando le due parti si sovrappongono.</summary>
    internal void SetOverlapRules(string? syncedPrefix)
    {
        SyncedPrefix = syncedPrefix;
        IsSelf = (a, b) => ReferenceEquals(a, b)
            || (a.Id != null && a.Id == b.Id && SameSource)
            || (SameSource && PathUtil.FullKey(Source.Root, a.Path) == PathUtil.FullKey(Destination.Root, b.Path))
            || (syncedPrefix != null && PathUtil.FullKey(syncedPrefix, a.Path) == PathUtil.FullKey(Destination.Root, b.Path));
        var inside = SameSource ? Source.Root : syncedPrefix;
        InSource = inside == null ? _ => false : b => PathUtil.RelativeTo(PathUtil.Combine(Destination.Root, b.Path), inside) != null;
    }
    internal string? SyncedPrefix { get; private set; }
    /// <summary>Cartelle della sorgente con i dati di un'app, riconosciute durante l'analisi (percorsi dalla radice del drive).</summary>
    public List<string> AppFolders { get; set; } = [];
    /// <summary>File in una cartella protetta: non si copia, non si sposta, non si cancella.</summary>
    public Func<FileEntry, bool> IsProtected { get; set; } = _ => false;
    /// <summary>Stesso percorso di un altro file, e la sorgente non sa distinguerli: non si tocca.</summary>
    public bool IsAmbiguous(FileEntry f) => AmbiguousSources.Contains(f) && !(Source.Source is IByIdSource { ById: true } && !string.IsNullOrEmpty(f.Id));
    /// <summary>La copia trovata sta dentro la cartella che si sta controllando.</summary>
    public bool OnlyInside(MatchRow r) => r.Match != null && InSource(r.Match);
    /// <summary>File della sorgente il cui percorso non è unico: mai nelle liste esportate.</summary>
    public HashSet<FileEntry> AmbiguousSources { get; } = new(ReferenceEqualityComparer.Instance);
    public override string Kind => "cerca";
    public override string Title => $"{Source.Display} → {Destination.Display}";

    public IEnumerable<MatchRow> Deletable(bool acceptUnverified) => Rows.Where(r =>
        (r.Status == MatchStatus.IdenticalHash || (acceptUnverified && r.Status == MatchStatus.NameSizeDate))
        && r.Source.Size > 0 && !IsProtected(r.Source) && r.Match != null && !InSource(r.Match) && !IsAmbiguous(r.Source));

    public IEnumerable<MatchRow> ToCopy => Rows.Where(r => r.Status is MatchStatus.Missing or MatchStatus.ContentDifferent
        && r.CopiedTo == null && r.Verdict != Verdict.Same && !IsProtected(r.Source));

    /// <summary>Si può copiare se l'utente lo sceglie di persona, qualunque sia l'esito del confronto.</summary>
    public bool CanTransfer(MatchRow r) => Usable(r);
    private bool Usable(MatchRow r) => r.Source.Size > 0 && r.CopiedTo == null && !IsAmbiguous(r.Source) && !IsProtected(r.Source);

    /// <summary>File con un possibile gemello, ancora da guardare uno a uno.</summary>
    public IEnumerable<MatchRow> ToReview => Rows.Where(r => r.Status != MatchStatus.IdenticalHash && r.Verdict == Verdict.None && r.Similar.Count > 0 && Usable(r));

    /// <summary>File che l'utente ha riconosciuto come la stessa foto, anche se il contenuto non è identico.</summary>
    public IEnumerable<MatchRow> ConfirmedSame => Rows.Where(r => r.Status != MatchStatus.IdenticalHash && r.Verdict == Verdict.Same
        && r.Match != null && !InSource(r.Match) && Usable(r));

    /// <summary>File da portare nella destinazione: quelli senza gemelli e quelli che l'utente ha detto diversi.</summary>
    public IEnumerable<MatchRow> Transferable(bool alsoUnreviewed) => Rows.Where(r => r.Status != MatchStatus.IdenticalHash && r.Verdict != Verdict.Same
        && Usable(r) && (r.Verdict == Verdict.Different || r.Similar.Count == 0 || alsoUnreviewed));
}

public enum CompareStatus { SameHash, SameSizeDate, SameSize, SizeDifferent, ContentDifferent, OnlyInA, OnlyInB, Ambiguous }

public sealed class CompareRow
{
    public CompareStatus Status { get; set; }
    public FileEntry? A { get; init; }
    public FileEntry? B { get; init; }
    public FileEntry Any => (A ?? B)!;
}

public sealed class CompareResult : AnalysisResult
{
    public required Location A { get; init; }
    public required Location B { get; init; }
    public List<CompareRow> Rows { get; } = [];
    public override string Kind => "confronta";
    public override string Title => $"{A.Display} ↔ {B.Display}";

    public static string StatusTitle(CompareStatus s) => s switch
    {
        CompareStatus.SameHash => "Uguali (hash)",
        CompareStatus.SameSizeDate => "Uguali (dimensione e data)",
        CompareStatus.SameSize => "Stessa dimensione, data diversa",
        CompareStatus.SizeDifferent => "Dimensione diversa",
        CompareStatus.ContentDifferent => "Contenuto diverso",
        CompareStatus.OnlyInA => "Solo in A",
        CompareStatus.OnlyInB => "Solo in B",
        CompareStatus.Ambiguous => "Percorso duplicato (da controllare)",
        _ => s.ToString(),
    };

    public static string StatusCss(CompareStatus s) => s switch
    {
        CompareStatus.SameHash or CompareStatus.SameSizeDate => "ok",
        CompareStatus.SameSize => "likely",
        CompareStatus.OnlyInA or CompareStatus.OnlyInB or CompareStatus.Ambiguous => "check",
        _ => "bad",
    };
}

public sealed class DuplicateGroup
{
    public required string Criterion { get; init; } // "hash" o "nome+dimensione"
    public required List<FileEntry> Files { get; init; } // il primo è quello da tenere
    public long Wasted => Files[0].Size * (Files.Count - 1);
}

public sealed class DuplicatesResult : AnalysisResult
{
    public required Location Folder { get; init; }
    public List<DuplicateGroup> Groups { get; } = [];
    internal List<List<FileEntry>> SizeCollisions { get; } = [];
    public long Wasted => Groups.Sum(g => g.Wasted);
    public override string Kind => "doppioni";
    public override string Title => $"Doppioni in {Folder.Display}";
}
