using System.Net;
using System.Text;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

/// <summary>Drive finto con tutte le operazioni.</summary>
public sealed class FakeDrive(string id, string hash) : IFileSource, IFileDeleter, IFileFetcher, IFileStore, IFileMover
{
    public readonly Dictionary<string, (byte[] D, DateTimeOffset M, DateTimeOffset? T, string Id)> F = new();
    public bool CorruptUpload, CorruptDownload; public long? Free; public int Uploads; public Action? OnUpload; public int MoveLimit = int.MaxValue;
    private int _n;
    public FakeDrive Add(string p, string text, DateTimeOffset? m = null, DateTimeOffset? taken = null) { F[p] = (Encoding.UTF8.GetBytes(text), m ?? new DateTimeOffset(2026, 5, id == "g" ? 5 : 9, 10, _n, 0, TimeSpan.Zero), taken, "i" + _n++); return this; }
    public string Id => id; public string DisplayName => id; public bool IsRemote => false;
    public string DisplayPath(string r) => id + ":" + r;
    public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string p, CancellationToken ct) => Task.FromResult<IReadOnlyList<FolderEntry>>([]);
    private FileEntry E(string rel, string full) { var f = F[full]; var e = new FileEntry { Path = rel, Size = f.D.Length, ModTime = f.M, PhotoTaken = f.T, Id = f.Id }; e.Hashes[hash] = FakeSource.Hash(f.D, hash); return e; }
    public Task<List<FileEntry>> ListFilesAsync(string root, ListContext c, IProgress<string>? p, CancellationToken ct) =>
        Task.FromResult(F.Keys.Select(k => (k, r: PathUtil.RelativeTo(k, root))).Where(x => !string.IsNullOrEmpty(x.r)).Select(x => E(x.r!, x.k)).ToList());
    public Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string t, IProgress<HashProgress>? p, CancellationToken ct)
    { var d = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance); foreach (var f in files) d[f] = FakeSource.Hash(F[PathUtil.Combine(root, f.Path)].D, t); return Task.FromResult(d); }
    public Task<Stream?> OpenReadAsync(string root, FileEntry f, CancellationToken ct) => Task.FromResult<Stream?>(null);
    public bool CanDelete => true; public bool IsPermanent => false; public string TrashNote => "";
    public Task DeleteAsync(string root, IReadOnlyList<FileEntry> files, IProgress<HashProgress>? p, Action<FileEntry> ok, CancellationToken ct) { foreach (var f in files) F.Remove(PathUtil.Combine(root, f.Path)); return Task.CompletedTask; }
    public Task DownloadAsync(string root, FileEntry f, string local, CancellationToken ct) { var d = F[PathUtil.Combine(root, f.Path)].D; File.WriteAllBytes(local, CorruptDownload ? new byte[d.Length] : d); return Task.CompletedTask; }
    public bool CanStore => true;
    public Task UploadAsync(string local, string path, CancellationToken ct)
    {
        lock (F) { Uploads++; OnUpload?.Invoke(); var d = File.ReadAllBytes(local); if (!F.ContainsKey(path)) F[path] = (CorruptUpload ? new byte[d.Length] : d, File.GetLastWriteTimeUtc(local), null, "u" + _n++); }
        return Task.CompletedTask;
    }
    public Task<FileEntry?> StatAsync(string p, CancellationToken ct) { lock (F) return Task.FromResult(F.ContainsKey(p) ? E(p, p) : null); }
    public Task<long?> FreeSpaceAsync(CancellationToken ct) => Task.FromResult(Free);
    public bool CanMove => true;
    public Task MoveAsync(IReadOnlyList<MoveOp> moves, Action<MoveOp, string?> done, CancellationToken ct)
    { int k = 0; foreach (var m in moves) { if (k++ >= MoveLimit) throw new InvalidOperationException("caduto"); var v = F[m.File.Path]; F.Remove(m.File.Path); F.Add(m.To, v); done(m, null); } return Task.CompletedTask; }
}

public class DriveWorkTests
{
    private readonly string _t = Directory.CreateTempSubdirectory("jdc-w").FullName;
    private static readonly AnalysisOptions Opt = new() { Verify = true };

    private static async Task<SearchResult> Search(IFileSource a, IFileSource b, string root = "")
    {
        var e = new CompareEngine();
        var r = await e.SearchAsync(new Location(a, root), new Location(b, ""), Opt, null, default);
        if (r.PendingVerify != null) await e.VerifySearchAsync(r, null, default);
        return r;
    }

    private Task<TransferOutcome> Move(SearchResult r, bool move, bool unreviewed = false, CancellationToken ct = default) =>
        DriveTransfer.RunAsync(r, r.Transferable(unreviewed).ToList(), new TransferOptions { Move = move, Target = new TargetChoice { Mode = TargetMode.YearMonth, PhotoBase = "Rullino", Other = "Da G" } }, _t + "/tmp", _t + "/log", null, null, null, ct);

    private static (FakeDrive G, FakeDrive O) Two()
    {
        var g = new FakeDrive("g", "md5").Add("Foto/IMG_20240602_093000.jpg", "uguale").Add("Foto/IMG_20230105_101010.jpg", "manca solo qui").Add("Doc/nota.txt", "testo")
            .Add("Foto/IMG_20220101_000001.jpg", "originale grande grande");
        var o = new FakeDrive("o", "quickxor").Add("x/altro nome.jpg", "uguale").Add("Rullino/2022/01/IMG_20220101_000001.jpg", "piccola");
        return (g, o);
    }

    [Theory]
    [InlineData("IMG_20240602_093000.jpg", "2024-06-02 09:30:00")]
    [InlineData("PXL_20240602_093000123.jpg", "2024-06-02 09:30:00")]
    [InlineData("20240602093000.mp4", "2024-06-02 09:30:00")]
    [InlineData("Screenshot_2024-06-02-09-30-00-55_x.png", "2024-06-02 09:30:00")]
    [InlineData("WhatsApp Image 2024-06-02 at 09.30.00.jpeg", "2024-06-02 09:30:00")]
    [InlineData("IMG-20240602-WA0001.jpg", "2024-06-02 00:00:00")]
    [InlineData("IMG_1234.jpg", null)] [InlineData("20241399.jpg", null)] [InlineData("20230230_101010.jpg", null)] [InlineData("99999999999999999.jpg", null)] [InlineData("20990101.jpg", null)]
    public void DateFromName(string name, string? expected) => Assert.Equal(expected, PhotoDates.FromName(name)?.When.ToString("yyyy-MM-dd HH:mm:ss"));

    [Fact]
    public void Date_PrefersShotDate_AndFlagsGuess()
    {
        FileEntry F(string n, DateTimeOffset? t = null) => new() { Path = n, Size = 1, ModTime = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), PhotoTaken = t };
        var t = new DateTimeOffset(2019, 7, 31, 22, 30, 0, TimeSpan.Zero);
        Assert.Equal((2019, true), (PhotoDates.Of(F("DSC1.jpg", t))!.Value.When.Year, PhotoDates.Of(F("DSC1.jpg", t))!.Value.Sure));
        // 1 agosto ora locale, 31 luglio UTC: vale il nome
        Assert.Equal(8, PhotoDates.Of(F("IMG_20190801_003000.jpg", t))!.Value.When.Month);
        Assert.False(PhotoDates.Of(F("DSC1.jpg"))!.Value.Sure);
    }

    [Fact]
    public async Task Transfer_Copy_ThenDeletable()
    {
        var (g, o) = Two();
        var r = await Search(g, o);
        Assert.Equal("Foto/IMG_20220101_000001.jpg", r.ToReview.Single().Source.Path);
        var t = await Move(r, false);
        Assert.Equal((2, 0, 0), (t.Copied, t.Removed, t.Kept.Count));
        Assert.Equal("manca solo qui", Encoding.UTF8.GetString(o.F["Rullino/2023/01/IMG_20230105_101010.jpg"].D));
        Assert.True(o.F.ContainsKey("Da G/Doc/nota.txt"));
        Assert.Equal(4, g.F.Count);
        Assert.Equal(3, r.Deletable(false).Count());
        // dopo la copia si può cancellare con il controllo di sempre
        var d = await SafeDelete.RunAsync(r, r.Deletable(false).ToList(), null, null, null, null, default);
        Assert.Equal((3, 1), (d.Deleted.Count, g.F.Count));
    }

    [Fact]
    public async Task Transfer_Move_RemovesOnlyVerified()
    {
        var (g, o) = Two();
        var t = await Move(await Search(g, o), true);
        Assert.Equal((2, 2, 2), (t.Copied, t.Removed, g.F.Count));

        foreach (var bad in new[] { "su", "giu" })
        {
            (g, o) = Two();
            (o.CorruptUpload, g.CorruptDownload) = (bad == "su", bad == "giu");
            t = await Move(await Search(g, o), true);
            Assert.Equal((0, 0, 4, 2), (t.Copied, t.Removed, g.F.Count, t.Kept.Count));
        }
    }

    [Fact]
    public async Task Transfer_NoSpace_Cancel_AndIdenticalElsewhere()
    {
        var (g, o) = Two();
        var r = await Search(g, o);
        o.Free = 10;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Move(r, true));
        Assert.Equal((4, 2), (g.F.Count, o.F.Count));
        o.Free = null;
        // comparso identico su OneDrive dopo l'analisi: non si ricopia
        o.Add("altrove/z.jpg", "manca solo qui");
        using var cts = new CancellationTokenSource();
        o.OnUpload = cts.Cancel;
        var t = await Move(r, true, ct: cts.Token);
        Assert.Equal((4, 0), (g.F.Count, t.Removed)); // interrotto: gli originali restano tutti
        o.OnUpload = null;
        r = await Search(g, o);
        Assert.Equal(MatchStatus.IdenticalHash, r.Rows.Single(x => x.Source.Path.Contains("20230105")).Status);
    }

    [Fact]
    public async Task Similar_Verdicts_Persist_AndControlActions()
    {
        var (g, o) = Two();
        g.Add("Foto/IMG_20210101_101010(1).jpg", "ritoccata").Add("Foto/caricata.jpg", "senza nome", new(2020, 2, 2, 8, 0, 0, TimeSpan.Zero));
        o.Add("y/IMG_20210101_101010.jpg", "prima del ritocco").Add("y/vecchia.jpg", "altra taglia", null, new(2020, 2, 2, 9, 0, 0, TimeSpan.Zero));
        var r = await Search(g, o);
        Assert.Equal(3, r.ToReview.Count());
        var vs = new VerdictStore(_t + "/v.json");
        MatchRow Row(SearchResult x, string n) => x.Rows.Single(w => w.Source.Path.Contains(n));
        vs.Set(r, Row(r, "20220101"), Verdict.Same, Row(r, "20220101").Similar[0]);
        vs.Set(r, Row(r, "20210101"), Verdict.Different, null);
        Assert.Empty(r.Deletable(false).Intersect(r.ConfirmedSame));
        r = await Search(g, o);
        new VerdictStore(_t + "/v.json").Apply(r);
        Assert.Equal((1, 1), (r.ToReview.Count(), r.ConfirmedSame.Count()));
        Assert.Contains(Row(r, "20210101"), r.Transferable(false));
        Assert.DoesNotContain(Row(r, "20220101"), r.Transferable(true));
        var d = await SafeDelete.RunAsync(r, r.ConfirmedSame.ToList(), null, null, null, null, default);
        Assert.Single(d.Deleted);
        // se la versione riconosciuta sparisce o cambia, non si cancella più
        (g, o) = Two(); r = await Search(g, o); new VerdictStore(_t + "/v.json").Apply(r);
        o.Add("Rullino/2022/01/IMG_20220101_000001.jpg", "diversa");
        d = await SafeDelete.RunAsync(r, r.ConfirmedSame.ToList(), null, null, null, null, default);
        Assert.Equal((0, 4), (d.Deleted.Count, g.F.Count));
    }

    [Fact]
    public async Task ResultStore_RoundTrip_StaysUsable()
    {
        var (g, o) = Two();
        var r = await Search(g, o);
        var s = new ResultStore(_t + "/r");
        s.Save(r);
        var info = Assert.Single(s.List());
        var x = (SearchResult)s.Load(info.Id, (i, _) => i == "g" ? g : o);
        Assert.Equal((r.Rows.Count, r.When, r.Title), (x.Rows.Count, x.When, x.Title));
        Assert.Equal(r.ToReview.Single().Similar[0].Path, x.ToReview.Single().Similar[0].Path);
        var d = await SafeDelete.RunAsync(x, x.Deletable(false).ToList(), null, null, null, null, default);
        Assert.Single(d.Deleted);
        s.Save(x);
        Assert.Single(s.List());
        var m = (SearchResult)s.Load(info.Id, (_, _) => null); // drive scollegati: si legge, non si cancella
        Assert.False(SafeDelete.IsAvailable(m)); Assert.False(DriveTransfer.IsAvailable(m)); Assert.Equal(3, m.Rows.Count);
        // stesso drive: le regole di sovrapposizione sopravvivono
        var one = new FakeDrive("o", "quickxor").Add("A/a.jpg", "zz").Add("A/b/a.jpg", "zz").Add("A/c.jpg", "k").Add("B/c.jpg", "k");
        var r1 = await Search(one, one, "A"); s.Save(r1);
        var r2 = (SearchResult)s.Load(r1.StoreId!, (_, _) => one);
        Assert.Equal(["c.jpg"], r2.Deletable(false).Select(q => q.Source.Path));
        var dup = await new CompareEngine().DuplicatesAsync(new Location(one, ""), Opt, null, default); s.Save(dup);
        Assert.Equal(dup.Wasted, ((DuplicatesResult)s.Load(dup.StoreId!, (_, _) => one)).Wasted);
        var cmp = await new CompareEngine().CompareAsync(new Location(one, "A"), new Location(one, "B"), Opt, null, default); s.Save(cmp);
        Assert.Equal(cmp.Rows.Count, ((CompareResult)s.Load(cmp.StoreId!, (_, _) => one)).Rows.Count);
    }

    private static FakeDrive Messy() => new FakeDrive("o", "quickxor")
        .Add("SkyDrive camera roll/2024/06/IMG_20240602_093000.jpg", "gia a posto").Add("Immagini/Camera/IMG_20240602_093000.jpg", "altra con lo stesso nome")
        .Add("Immagini/WhatsApp Images/IMG-20230304-WA0001.jpg", "wa").Add("Immagini/DCIM/DSC1.jpg", "exif", null, new(2018, 7, 1, 0, 0, 0, TimeSpan.Zero))
        .Add("Immagini/DCIM/DSC2.jpg", "senza data").Add("Immagini/Camera/copia/IMG_20240602_093000.jpg", "gia a posto").Add("Foto/Battesimo Cristina/IMG_20230101_111111.jpg", "festa").Add("Immagini/Camera/note.txt", "x");

    [Fact]
    public async Task Organize_Plan_Run_Undo()
    {
        var o = Messy();
        var before = o.F.ToDictionary(k => k.Key, v => v.Value.Id);
        var files = await PhotoOrganizer.ListAsync(o, null, null, default);
        var b = YearMonth.Detect(files)!;
        Assert.Equal("SkyDrive camera roll", b);
        var folders = PhotoOrganizer.Folders(files, b);
        Assert.Equal(["Immagini/Camera", "Immagini/DCIM", "Immagini/WhatsApp Images"], folders.Where(f => f.Suggested).Select(f => f.Path).Order());
        var sel = folders.Where(f => f.Suggested || f.Path.EndsWith("copia")).Select(f => f.Path).ToHashSet();
        var p = PhotoOrganizer.Plan(files, b, sel, false);
        Assert.Equal((3, 1, 1, 1), (p.Moves.Count, p.Identical.Count, p.Unsure.Count, p.Renamed));
        var r = await PhotoOrganizer.RunAsync(o, p, _t + "/j", null, null, null, default);
        Assert.Equal((3, 0), (r.Moved, r.Kept.Count));
        Assert.Contains("SkyDrive camera roll/2024/06/IMG_20240602_093000 (2).jpg", o.F.Keys);
        Assert.Contains("SkyDrive camera roll/2018/07/DSC1.jpg", o.F.Keys);
        Assert.Contains("Foto/Battesimo Cristina/IMG_20230101_111111.jpg", o.F.Keys);
        Assert.Equal(before.Count, o.F.Count);
        var u = await PhotoOrganizer.UndoAsync(o, r.Journal!, null, null, null, default);
        Assert.Equal(3, u.Moved);
        Assert.Equal(before.OrderBy(x => x.Key), o.F.ToDictionary(k => k.Key, v => v.Value.Id).OrderBy(x => x.Key));
        Assert.True(PhotoOrganizer.Journals(_t + "/j").Single().J.Undone);
    }

    [Fact]
    public async Task Organize_Interrupted_ReportsReal_AndCanBeUndone()
    {
        var o = Messy(); o.MoveLimit = 1;
        var files = await PhotoOrganizer.ListAsync(o, null, null, default);
        var p = PhotoOrganizer.Plan(files, "SkyDrive camera roll", new HashSet<string> { "Immagini/Camera", "Immagini/DCIM", "Immagini/WhatsApp Images" }, true);
        o.F.Remove("Immagini/DCIM/DSC2.jpg"); // sparito dopo l'anteprima
        var r = await PhotoOrganizer.RunAsync(o, p, _t + "/j", null, null, null, default);
        Assert.Equal((1, 3), (r.Moved, r.Kept.Count));
        o.MoveLimit = 99;
        Assert.Equal(1, (await PhotoOrganizer.UndoAsync(o, r.Journal!, null, null, null, default)).Moved);
        Assert.Contains("Immagini/Camera/IMG_20240602_093000.jpg", o.F.Keys);
    }

    private sealed class Tok : IAccessTokenProvider { public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("t"); public Task InvalidateAsync() => Task.CompletedTask; }

    [Fact]
    public async Task Graph_Move_CreatesFolders_KeepsDate_ReportsConflict()
    {
        var calls = new List<string>(); var made = new HashSet<string> { "root" };
        var http = new HttpClient(new StubHandler(async r =>
        {
            var u = Uri.UnescapeDataString(r.RequestUri!.ToString()); var body = r.Content == null ? "" : await r.Content.ReadAsStringAsync();
            lock (calls) calls.Add($"{r.Method} {u.Replace("https://graph.microsoft.com/v1.0/me/drive/", "")} {body}");
            if (r.Method == HttpMethod.Get) return u.Contains("root:/Base/2024?") || u.Contains("root:/Base/2024/06?") ? new(HttpStatusCode.NotFound) { Content = new StringContent("{}") } : StubHandler.Json("""{"id":"BASE"}""");
            if (r.Method == HttpMethod.Post) return StubHandler.Json(body.Contains("2024") ? """{"id":"Y"}""" : """{"id":"M"}""");
            return u.EndsWith("/b") ? new(HttpStatusCode.Conflict) { Content = new StringContent("{}") } : StubHandler.Json("{}");
        }));
        FileEntry F(string id) => new() { Path = "x/" + id + ".jpg", Size = 1, Id = "drv#" + id, ModTime = new(2024, 6, 2, 9, 30, 0, TimeSpan.Zero) };
        var res = new Dictionary<string, string?>();
        await new OneDriveGraphSource(http, new Tok()) { CanMove = true }.MoveAsync([new(F("a"), "Base/2024/06/a.jpg"), new(F("b"), "Base/2024/06/b.jpg")], (m, w) => { lock (res) res[m.To] = w; }, default);
        Assert.Null(res["Base/2024/06/a.jpg"]); Assert.Contains("già un file", res["Base/2024/06/b.jpg"]);
        Assert.Equal(2, calls.Count(c => c.StartsWith("POST")));
        Assert.Contains(calls, c => c.StartsWith("POST items/Y/children") && c.Contains("\"06\"") && c.Contains("fail"));
        Assert.Contains(calls, c => c.StartsWith("PATCH items/a ") && c.Contains("\"id\":\"M\"") && c.Contains("2024-06-02T09:30:00Z"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OneDriveGraphSource(http, new Tok()).MoveAsync([], (_, _) => { }, default));
    }

    [Fact]
    public async Task Previews_ReadThumbnail_AndNeverSendTokenElsewhere()
    {
        var auth = new List<string>(); var link = "https://lh3.googleusercontent.com/abc=s220";
        var http = new HttpClient(new StubHandler(r =>
        {
            auth.Add(r.RequestUri!.Host + (r.Headers.Authorization != null ? "+" : "-") + r.RequestUri.AbsolutePath);
            return Task.FromResult(r.RequestUri.Host == "www.googleapis.com"
                ? StubHandler.Json("""{"thumbnailLink":"LINK","webViewLink":"https://drive.google.com/x","imageMediaMetadata":{"width":4000,"height":3000,"time":"2024:06:02 09:30:00"}}""".Replace("LINK", link))
                : r.RequestUri.Host == "graph.microsoft.com" ? StubHandler.Json("""{"webUrl":"https://1drv.ms/x","video":{"duration":61000,"width":1920,"height":1080},"thumbnails":[{"large":{"url":"https://cdn.example/t"}}]}""")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });
        }));
        var f = new FileEntry { Path = "a.jpg", Size = 1, Id = "d#1" };
        var p = (await new GoogleDriveSource(http, new Tok()).PreviewAsync("", f, default))!;
        Assert.Equal((4000, 2, 9), (p.Width, p.Image!.Length, p.Taken!.Value.Hour));
        Assert.Contains("lh3.googleusercontent.com+/abc=s1000", auth);
        link = "https://evil.example/abc=s220"; auth.Clear();
        Assert.Null((await new GoogleDriveSource(http, new Tok()).PreviewAsync("", f, default))!.Image);
        Assert.Single(auth);
        var v = (await new OneDriveGraphSource(http, new Tok()).PreviewAsync("", f, default))!;
        Assert.Equal((61.0, 1080), (v.Duration!.Value.TotalSeconds, v.Height)); Assert.Contains("cdn.example-/t", auth);
    }

    [Fact]
    public async Task ProtectedFolders_AppsDetected_AndNeverTouched()
    {
        FileEntry F(string p) => new() { Path = p, Size = 1 };
        Assert.Equal(["App/Una", "Due"], FolderRules.DetectApps([F("App/Una/dati/1.json"), F("App/Una/a.jpg"), F("App/foto1.jpg"), F("App/foto2.jpg"), F("App/foto3.jpg"), F("Due/x.db"),
            F("Takeout/Foto/a.jpg"), F("Takeout/Foto/a.jpg.json"), F("Mie/b.jpg"), F("Mie/b.jpg.supplemental-metadata.json"), F("Doc/a.pdf"), F("Doc/b.pdf"), F("Doc/c.json")]));
        var rules = new Dictionary<string, bool>();
        bool P(string p) => FolderRules.IsProtected(rules, "g", ["App/Una"], p);
        Assert.True(P("App/Una/dati")); Assert.False(P("App")); Assert.False(P("App/Una2"));
        FolderRules.Set(rules, "g", "App/Una", false); Assert.False(P("App/Una/dati"));
        FolderRules.Set(rules, "g", "App", true); Assert.True(P("App/Una/dati")); Assert.Single(rules);
        Assert.False(FolderRules.IsProtected(rules, "o", [], "App"));

        var (g, o) = Two();
        var r = await Search(g, o);
        r.IsProtected = f => f.Path.StartsWith("Foto/");
        Assert.Empty(r.Deletable(false)); Assert.Empty(r.ToReview);
        Assert.Equal("Doc/nota.txt", r.Transferable(true).Single().Source.Path);
        // anche se qualcuno passa le righe a mano
        var all = r.Rows.ToList();
        var d = await SafeDelete.RunAsync(r, all, null, null, null, null, default);
        var t = await DriveTransfer.RunAsync(r, all, new TransferOptions { Move = true, Target = new TargetChoice { Name = "B" } }, _t + "/tmp", _t + "/log", null, null, null, default);
        Assert.Equal((0, 1, 3), (d.Deleted.Count, t.Removed, g.F.Count));
    }

    [Fact]
    public void SpaceMap_AreasMatchSizes()
    {
        FileEntry F(string p, long s) => new() { Path = p, Size = s };
        var files = new[] { F("A/x/1.mp4", 500), F("A/2.jpg", 100), F("B/3.pdf", 300), F("4.zip", 90), F("5.boh", 10) }.Concat(Enumerable.Range(0, 60).Select(i => F($"C{i}/a.txt", 1))).ToList();
        var top = SpaceMap.Children(files, "");
        Assert.Equal(["A", "B", "4.zip", "5.boh"], top.Take(4).Select(x => x.Name));
        Assert.Equal((600L, 2), (top[0].Size, top[0].Files));
        Assert.Equal(["x", "2.jpg"], SpaceMap.Children(files, "A").Select(x => x.Name));
        var tiles = SpaceMap.Layout(top);
        Assert.True(tiles[^1].Item.Other); Assert.Equal(1060, tiles.Sum(t => t.Item.Size));
        Assert.Equal(10000, tiles.Sum(t => t.W * t.H), 3);
        Assert.All(tiles, t => { Assert.Equal(t.Item.Size / 1060.0 * 10000, t.W * t.H, 3); Assert.InRange(t.X + t.W, 0, 100.001); Assert.InRange(t.Y + t.H, 0, 100.001); });
        foreach (var a in tiles) foreach (var b in tiles.Where(b => b != a))
            Assert.False(a.X + a.W > b.X + 1e-6 && b.X + b.W > a.X + 1e-6 && a.Y + a.H > b.Y + 1e-6 && b.Y + b.H > a.Y + 1e-6);
        Assert.Empty(SpaceMap.Layout([]));
        Assert.Equal(["Video", "Documenti", "Foto", "Archivi", "Altro"], SpaceMap.Types(files).Select(x => x.Name));
    }

    /// <summary>Google Drive: due file con lo stesso nome nella stessa cartella, più uno diverso con lo stesso nome.</summary>
    [Fact]
    public async Task SameNameInSameFolder_IsHandledById()
    {
        if (!File.Exists("/usr/local/bin/rclone")) return;
        // rclone finto: solo l'elenco; ogni altro comando fallisce, così si vede che non viene usato
        string Md5(string x) => FakeSource.Hash(Encoding.UTF8.GetBytes(x), "md5");
        var files = new Dictionary<string, string> { ["A"] = "foto", ["B"] = "foto", ["C"] = "unica", ["D"] = "unica" };
        var trashed = new List<string>(); bool denied = false; int tokens = 0;
        void Write() => File.WriteAllText(_t + "/ls.json", "[" + string.Join(",", files.Keys.Except(trashed).Select(i => $$"""{"Path":"Matrimonio/{{(i is "A" or "B" ? "x" : "y")}}.jpg","Size":{{files[i].Length}},"ModTime":"2025-12-13T15:5{{i[0] - 'A'}}:00Z","ID":"{{i}}","Hashes":{"md5":"{{Md5(files[i])}}"} }""")) + "]");
        Write();
        var exe = _t + "/rclone.sh";
        File.WriteAllText(exe, $"#!/bin/sh\nif [ \"$1\" = lsjson ]; then cat {_t}/ls.json; elif [ \"$1\" = config ]; then echo '{{}}'; else echo \"$@\" >> {_t}/usati; exit 1; fi\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var http = new HttpClient(new StubHandler(async r =>
        {
            var id = r.RequestUri!.AbsolutePath.Split('/').Last();
            if (r.Method != HttpMethod.Patch) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(files[id]) };
            if (denied) return new(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
            Assert.Equal("""{"trashed":true}""", await r.Content!.ReadAsStringAsync());
            trashed.Add(id); Write();
            return StubHandler.Json("{}");
        }));
        var g = new RcloneSource(new RcloneRunner(exe), "gd", "drive") { Previews = new GoogleDriveSource(http, new CountTok(() => tokens++)) };
        var o = new FakeDrive("o", "quickxor").Add("Immagini/Download/x.jpg", "foto");
        var r = await Search(g, o);
        Assert.Equal(2, r.Deletable(false).Count());
        // il giro sul disco non perde la distinzione
        var st = new ResultStore(_t + "/r"); st.Save(r); r = (SearchResult)st.Load(r.StoreId!, (i, _) => i == g.Id ? g : o);
        denied = true;
        var d = await SafeDelete.RunAsync(r, r.Deletable(false).ToList(), null, null, null, null, default);
        Assert.Equal((0, 1), (d.Deleted.Count, tokens)); // rifiutato: un solo nuovo tentativo, nulla di cancellato
        denied = false;
        d = await SafeDelete.RunAsync(r, r.Deletable(false).Take(1).ToList(), null, null, null, null, default);
        Assert.Equal(("A", 1), (Assert.Single(trashed), d.Deleted.Count)); // il gemello resta
        d = await SafeDelete.RunAsync(r, r.Deletable(false).ToList(), null, null, null, null, default);
        Assert.Equal(["A", "B"], trashed);
        // i due mancanti con lo stesso nome: una sola copia, poi via entrambi
        var t = await Move(r, true);
        Assert.Equal((1, 1, 2, 2), (t.Copied, t.AlreadyThere, t.Removed, o.F.Count));
        Assert.Equal(4, trashed.Count);
        Assert.False(File.Exists(_t + "/usati"), File.Exists(_t + "/usati") ? File.ReadAllText(_t + "/usati") : "");
        // senza identificativi resta bloccato
        trashed.Clear(); Write();
        var blind = await Search(new RcloneSource(new RcloneRunner(exe), "gd", "drive"), o);
        Assert.Empty(blind.Deletable(false)); Assert.Empty(blind.Transferable(true));
    }

    private sealed class CountTok(Action inv) : IAccessTokenProvider { public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("t"); public Task InvalidateAsync() { inv(); return Task.CompletedTask; } }

    [Theory]
    [InlineData(true, "Backup/BCK_20261228/Foto/IMG_20240602_093000.jpg")] [InlineData(false, "Backup/BCK_20261228/IMG_20240602_093000.jpg")]
    public async Task Transfer_ChosenFiles_ToNewFolder(bool keep, string expected)
    {
        var (g, o) = Two();
        var r = await Search(g, o);
        var t = new TargetChoice { Parent = "Backup", Name = "BCK_20261228", KeepFolders = keep };
        // scelto a mano un file già identico: di norma non si ricopia, su richiesta sì
        var rows = r.Rows.Where(x => x.Source.Path.Contains("20240602")).ToList();
        Task<TransferOutcome> Run(bool even, bool move) => DriveTransfer.RunAsync(r, rows, new TransferOptions { Target = t, EvenIfPresent = even, Move = move }, _t + "/tmp", _t + "/log", null, null, null, default);
        Assert.Equal((0, 1), (await Run(false, false)) is var a ? (a.Copied, a.AlreadyThere) : default);
        Assert.Equal(2, o.F.Count);
        Assert.Equal((1, 1), (await Run(true, true)) is var b ? (b.Copied, b.Removed) : default);
        Assert.Contains(expected, o.F.Keys);
        Assert.Equal((3, 3), (g.F.Count, o.F.Count)); // gli altri non scelti restano
        t.Name = "a/b";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(true, true));
    }

    [Fact]
    public async Task Organize_ToOneFolder_OnlyChosen_AndUndo()
    {
        var o = Messy();
        var files = await PhotoOrganizer.ListAsync(o, null, null, default);
        var t = new TargetChoice { Name = "BCK_20261228", KeepFolders = false };
        var p = PhotoOrganizer.Plan(files, "SkyDrive camera roll", new HashSet<string> { "Immagini/Camera", "Immagini/Camera/copia", "Immagini/DCIM" }, false, t);
        Assert.Equal((4, "BCK_20261228"), (p.Moves.Count, p.Base)); // anche senza data; stesso nome → (2)
        Assert.Contains(p.Moves, m => m.To == "BCK_20261228/IMG_20240602_093000 (2).jpg");
        p.Moves.RemoveAll(m => !m.File.Path.Contains("DSC"));
        var r = await PhotoOrganizer.RunAsync(o, p, _t + "/j", null, null, null, default);
        Assert.Equal((2, true), (r.Moved, o.F.ContainsKey("BCK_20261228/DSC2.jpg")));
        Assert.Equal(2, (await PhotoOrganizer.UndoAsync(o, r.Journal!, null, null, null, default)).Moved);
    }

    [Fact]
    public async Task Links_OpenFileOrFolder()
    {
        var urls = new List<string>();
        var http = new HttpClient(new StubHandler(r =>
        {
            var u = Uri.UnescapeDataString(r.RequestUri!.PathAndQuery); urls.Add(u);
            return Task.FromResult(StubHandler.Json(u.Contains("/drive/v3/") ? """{"webViewLink":"https://drive.google.com/file/d/1/view","parents":["P1"]}"""
                : u.Contains("items/PAR") ? """{"webUrl":"https://onedrive.live.com/cartella"}""" : """{"webUrl":"https://onedrive.live.com/file","parentReference":{"id":"PAR"} }"""));
        }));
        var f = new FileEntry { Path = "b/a.jpg", Size = 1, Id = "d#1" };
        var g = new GoogleDriveSource(http, new Tok()); var o = new OneDriveGraphSource(http, new Tok());
        Assert.Equal("https://drive.google.com/drive/folders/P1", await g.LinkAsync("", f, true, default));
        Assert.Equal("https://drive.google.com/file/d/1/view", await g.LinkAsync("", f, false, default));
        Assert.Equal("https://onedrive.live.com/cartella", await o.LinkAsync("", f, true, default));
        Assert.Equal("https://onedrive.live.com/file", await o.LinkAsync("x", new FileEntry { Path = "b/a.jpg" }, false, default));
        Assert.Contains(urls, u => u.Contains("root:/x/b/a.jpg:")); // senza id si va per percorso
        Directory.CreateDirectory(_t + "/l"); File.WriteAllText(_t + "/l/n.txt", "prova è");
        var l = new RcloneSource(new RcloneRunner("rclone"), null);
        Assert.Equal("mostra:" + Path.GetFullPath(_t + "/l/n.txt"), await l.LinkAsync(_t + "/l", new FileEntry { Path = "n.txt" }, true, default));
        if (File.Exists("/usr/local/bin/rclone")) Assert.Equal("prova è", (await l.PreviewAsync(_t + "/l", new FileEntry { Path = "n.txt", Size = 8 }, default))!.Text);
    }

    /// <summary>Con il vero rclone, su cartelle di prova.</summary>
    [Fact]
    public async Task RealRclone_Transfer_Organize()
    {
        if (!File.Exists("/usr/local/bin/rclone")) return;
        string gd = _t + "/gd", od = _t + "/od", conf = _t + "/r.conf";
        void W(string p, string s) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, s); File.SetLastWriteTimeUtc(p, new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc)); }
        W(gd + "/Foto è/IMG_20240602_093000 (1) [x].jpg", "uno"); W(gd + "/Foto è/perché?.txt", "due"); W(gd + "/uguale.jpg", "stesso"); W(od + "/Immagini/Camera/IMG_20200101_101010.jpg", "stesso");
        W(od + "/Rullino/2019/01/a.jpg", "z"); File.SetLastWriteTimeUtc(od + "/Rullino/2019/01/a.jpg", new DateTime(2019, 1, 1));
        File.WriteAllText(conf, $"[gd]\ntype = alias\nremote = {gd}\nscope = drive.readonly\n[od]\ntype = alias\nremote = {od}\n");
        var rc = new RcloneRunner("rclone", conf);
        var g = new RcloneSource(rc, "gd", "drive"); var o = new RcloneSource(rc, "od", "onedrive");
        Assert.True(await g.IsReadOnlyAsync(default)); Assert.False(await o.IsReadOnlyAsync(default));
        var r = await Search(g, o);
        Assert.Equal(2, r.Transferable(false).Count());
        var t = await Move(r, true);
        Assert.Equal((2, 2, 0), (t.Copied, t.Removed, t.Kept.Count));
        var img = od + "/Rullino/2024/06/IMG_20240602_093000 (1) [x].jpg";
        Assert.Equal("uno", File.ReadAllText(img)); Assert.Equal(2021, File.GetLastWriteTimeUtc(img).Year);
        Assert.Equal("due", File.ReadAllText(od + "/Da G/Foto è/perché?.txt"));
        Assert.False(File.Exists(gd + "/Foto è/perché?.txt")); Assert.True(File.Exists(gd + "/uguale.jpg"));
        Assert.Null(await o.StatAsync("Rullino/no.jpg", default)); Assert.Null(await o.StatAsync("no/no.jpg", default));
        Assert.Empty(Directory.GetFiles(_t + "/tmp"));
        var files = await PhotoOrganizer.ListAsync(o, null, null, default);
        var p = PhotoOrganizer.Plan(files, "Rullino", new HashSet<string> { "Immagini/Camera" }, false);
        var m = await PhotoOrganizer.RunAsync(o, p, _t + "/j", null, null, null, default);
        Assert.Equal(1, m.Moved); Assert.True(File.Exists(od + "/Rullino/2020/01/IMG_20200101_101010.jpg"));
        Assert.Equal(1, (await PhotoOrganizer.UndoAsync(o, m.Journal!, null, null, null, default)).Moved);
        Assert.NotNull((await o.PreviewAsync("Rullino", new FileEntry { Path = "2019/01/a.jpg", Size = 1 }, default))!.Image);
    }
}
