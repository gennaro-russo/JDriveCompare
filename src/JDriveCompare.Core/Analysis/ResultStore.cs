using System.IO.Compression;
using System.Text.Json;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

public sealed record SavedResult(string Id, string Kind, string Title, DateTimeOffset When, string Summary);

/// <summary>Drive non collegato in questo momento: il risultato si può leggere, non usare.</summary>
public sealed class MissingSource(string id, string name, bool remote) : IFileSource
{
    public string Id => id;
    public string DisplayName => name;
    public bool IsRemote => remote;
    public string DisplayPath(string root) => remote ? $"{name}:{root}" : root;
    private Exception Err() => new InvalidOperationException($"«{name}» non è collegato in questo momento.");
    public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct) => throw Err();
    public Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct) => throw Err();
    public Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string hashType, IProgress<HashProgress>? progress, CancellationToken ct) => throw Err();
    public Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct) => throw Err();
}

/// <summary>Risultati delle analisi su disco: restano dopo la chiusura dell'app e dopo un'altra analisi.</summary>
public sealed class ResultStore(string dir)
{
    public const int Keep = 30;
    private readonly object _lock = new();

    private sealed record F(string P, long S, DateTimeOffset? M, DateTimeOffset? T, DateTimeOffset? X, string? I, Dictionary<string, string>? H);
    private sealed record Loc(string Id, string Name, bool Remote, string Root);
    private sealed record Row(int A, int B, int St, int[]? Sim, int V, string? C);
    private sealed class Doc
    {
        public int Version { get; set; } = 1;
        public string Kind { get; set; } = "";
        public string Title { get; set; } = "";
        public string Summary { get; set; } = "";
        public DateTimeOffset When { get; set; }
        public string? Hash { get; set; }
        public bool Verified { get; set; }
        public List<string> Notes { get; set; } = [];
        public Loc A { get; set; } = null!;
        public Loc? B { get; set; }
        public bool SameSource { get; set; }
        public string? Synced { get; set; }
        public int DestinationCount { get; set; }
        public List<F> Files { get; set; } = [];
        public List<Row> Rows { get; set; } = [];
        public List<string>? Apps { get; set; }
        public DateTimeOffset? Checked { get; set; }
        public List<int> Ambiguous { get; set; } = [];
        public List<int[]> Groups { get; set; } = [];
    }

    private string PathOf(string id) => Path.Combine(dir, Path.GetFileName(id) + ".json.gz");

    public void Save(AnalysisResult r)
    {
        lock (_lock)
        {
            var d = new Doc { Kind = r.Kind, Title = r.Title, When = r.When, Hash = r.HashUsed, Checked = r.CheckedAt, Verified = r.Verified, Notes = [.. r.Notes], Summary = Describe(r) };
            if (r.PendingVerify != null) d.Notes.Add("La verifica del contenuto non era finita: ripeti l'analisi dalla Home, i file già verificati non vengono riletti.");
            var ix = new Dictionary<FileEntry, int>(ReferenceEqualityComparer.Instance);
            int Ix(FileEntry? f)
            {
                if (f == null) return -1;
                if (ix.TryGetValue(f, out var i)) return i;
                d.Files.Add(new F(f.Path, f.Size, f.ModTime, f.Taken, f.PhotoTaken, f.Id, f.Hashes.Count > 0 ? new(f.Hashes) : null));
                return ix[f] = d.Files.Count - 1;
            }
            static Loc L(Location l) => new(l.Source.Id, l.Source.DisplayName, l.Source.IsRemote, l.Root);
            switch (r)
            {
                case SearchResult s:
                    (d.A, d.B, d.SameSource, d.Synced, d.DestinationCount) = (L(s.Source), L(s.Destination), s.SameSource, s.SyncedPrefix, s.DestinationCount);
                    foreach (var x in s.Rows)
                        d.Rows.Add(new Row(Ix(x.Source), Ix(x.Match), (int)x.Status, x.Similar.Count > 0 ? x.Similar.Select(Ix).ToArray() : null, (int)x.Verdict, x.CopiedTo));
                    d.Apps = s.AppFolders;
                    d.Ambiguous = s.AmbiguousSources.Select(Ix).ToList();
                    break;
                case CompareResult c:
                    (d.A, d.B) = (L(c.A), L(c.B));
                    foreach (var x in c.Rows) d.Rows.Add(new Row(Ix(x.A), Ix(x.B), (int)x.Status, null, 0, null));
                    break;
                case DuplicatesResult p:
                    d.A = L(p.Folder);
                    foreach (var g in p.Groups) d.Groups.Add(g.Files.Select(Ix).ToArray());
                    break;
            }
            r.StoreId ??= $"{r.When.ToLocalTime():yyyyMMdd_HHmmss}_{r.Kind}";
            Directory.CreateDirectory(dir);
            var f = PathOf(r.StoreId);
            using (var z = new GZipStream(File.Create(f + ".tmp"), CompressionLevel.Fastest)) JsonSerializer.Serialize(z, d);
            File.Move(f + ".tmp", f, true);
            // l'indice evita di aprire ogni risultato per mostrarne l'elenco
            File.WriteAllText(Path.Combine(dir, r.StoreId + ".info"), JsonSerializer.Serialize(new SavedResult(r.StoreId, d.Kind, d.Title, d.When, d.Summary)));
            foreach (var old in List().Skip(Keep)) Delete(old.Id);
        }
    }

    private static string Describe(AnalysisResult r) => r switch
    {
        SearchResult s => $"{Format.Count(s.Rows.Count)} file · {Format.Count(s.Deletable(false).Count())} cancellabili · {Format.Count(s.ToReview.Count())} simili da guardare · {Format.Count(s.ToCopy.Count())} mancanti",
        CompareResult c => $"{Format.Count(c.Rows.Count)} file",
        DuplicatesResult d => $"{Format.Count(d.Groups.Count)} gruppi, {Format.Bytes(d.Wasted)} recuperabili",
        _ => "",
    };

    public List<SavedResult> List()
    {
        if (!Directory.Exists(dir)) return [];
        var res = new List<SavedResult>();
        foreach (var f in Directory.GetFiles(dir, "*.info"))
            try { if (JsonSerializer.Deserialize<SavedResult>(File.ReadAllText(f)) is { } s && File.Exists(PathOf(s.Id))) res.Add(s); }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        return res.OrderByDescending(s => s.When).ToList();
    }

    public void Delete(string id)
    {
        foreach (var f in new[] { PathOf(id), Path.Combine(dir, Path.GetFileName(id) + ".info") })
            try { File.Delete(f); } catch (IOException) { }
    }

    /// <param name="resolve">Dal codice e nome della sorgente al drive collegato adesso, o null.</param>
    public AnalysisResult Load(string id, Func<string, string, IFileSource?> resolve)
    {
        Doc d;
        using (var z = new GZipStream(File.OpenRead(PathOf(id)), CompressionMode.Decompress))
            d = JsonSerializer.Deserialize<Doc>(z) is { Version: 1 } x ? x : throw new InvalidOperationException("Risultato salvato da una versione diversa dell'app.");
        var files = d.Files.Select(f => new FileEntry
        {
            Path = f.P, Size = f.S, ModTime = f.M, Taken = f.T, PhotoTaken = f.X, Id = f.I,
            Hashes = f.H != null ? new(f.H, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase),
        }).ToList();
        FileEntry? At(int i) => i < 0 ? null : files[i];
        Location L(Loc l) => new(resolve(l.Id, l.Name) ?? new MissingSource(l.Id, l.Name, l.Remote), l.Root);
        AnalysisResult r;
        if (d.Kind == "cerca")
        {
            var s = new SearchResult { Source = L(d.A), Destination = L(d.B!), When = d.When, SameSource = d.SameSource, DestinationCount = d.DestinationCount };
            s.SetOverlapRules(d.Synced);
            // salvato da una versione precedente: si ricavano dai file presenti
            s.AppFolders = d.Apps ?? (s.Source.Source.Id == "gdrive" || s.Source.Source is RcloneSource { RemoteType: "drive" }
                ? FolderRules.DetectApps(d.Rows.Select(x => new FileEntry { Path = PathUtil.Combine(s.Source.Root, files[x.A].Path) })) : []);
            foreach (var x in d.Rows)
                s.Rows.Add(new MatchRow { Source = files[x.A], Match = At(x.B), Status = (MatchStatus)x.St, Similar = x.Sim?.Select(i => files[i]).ToList() ?? [], Verdict = (Verdict)x.V, CopiedTo = x.C });
            foreach (var i in d.Ambiguous) { files[i].SamePath = true; s.AmbiguousSources.Add(files[i]); }
            r = s;
        }
        else if (d.Kind == "confronta")
        {
            var c = new CompareResult { A = L(d.A), B = L(d.B!), When = d.When };
            foreach (var x in d.Rows) c.Rows.Add(new CompareRow { A = At(x.A), B = At(x.B), Status = (CompareStatus)x.St });
            r = c;
        }
        else
        {
            var p = new DuplicatesResult { Folder = L(d.A), When = d.When };
            foreach (var g in d.Groups) p.Groups.Add(new DuplicateGroup { Criterion = d.Hash != null ? "hash " + d.Hash : "nome + dimensione", Files = g.Select(i => files[i]).ToList() });
            r = p;
        }
        (r.HashUsed, r.Verified, r.StoreId, r.CheckedAt) = (d.Hash, d.Verified, id, d.Checked);
        r.Notes.AddRange(d.Notes);
        return r;
    }
}

/// <summary>Risposte date nel confronto uno a uno: valgono anche per le analisi successive.</summary>
public sealed class VerdictStore
{
    public sealed record Item(Verdict V, string? Match, long Size);
    private readonly string _file;
    private readonly Dictionary<string, Item> _d = new();

    public VerdictStore(string file)
    {
        _file = file;
        try { if (File.Exists(file)) _d = JsonSerializer.Deserialize<Dictionary<string, Item>>(File.ReadAllText(file)) ?? new(); }
        catch (Exception ex) when (ex is JsonException or IOException) { }
    }

    // se il file cambia, la risposta non vale più
    private static string Key(SearchResult r, FileEntry f) =>
        $"{r.Source.Source.Id}|{PathUtil.Combine(r.Source.Root, f.Path)}|{f.Size}|{f.Hashes.GetValueOrDefault(HashTypes.Md5) ?? f.ModTime?.UtcTicks.ToString()}|{r.Destination.Source.Id}";

    public void Set(SearchResult r, MatchRow row, Verdict v, FileEntry? match)
    {
        row.Verdict = v;
        if (v == Verdict.Same) row.Match = match;
        if (v == Verdict.None) _d.Remove(Key(r, row.Source));
        else _d[Key(r, row.Source)] = new Item(v, match == null ? null : PathUtil.Combine(r.Destination.Root, match.Path), match?.Size ?? 0);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_d));
            File.Move(_file + ".tmp", _file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Apply(SearchResult r)
    {
        if (_d.Count == 0) return;
        foreach (var row in r.Rows.Where(x => x.Status != MatchStatus.IdenticalHash && x.Similar.Count > 0))
        {
            if (!_d.TryGetValue(Key(r, row.Source), out var i)) { row.Verdict = Verdict.None; continue; }
            if (i.V == Verdict.Different) row.Verdict = i.V;
            else if (row.Similar.FirstOrDefault(b => b.Size == i.Size && PathUtil.Combine(r.Destination.Root, b.Path) == i.Match) is { } m) (row.Verdict, row.Match) = (i.V, m);
        }
    }
}
