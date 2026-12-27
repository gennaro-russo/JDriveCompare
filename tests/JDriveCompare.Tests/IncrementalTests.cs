using System.Net;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

public class IncrementalTests
{
    private sealed class Tok : IAccessTokenProvider { public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("t"); public Task InvalidateAsync() => Task.CompletedTask; }

    /// <summary>OneDrive finto: prima lettura completa, poi solo le modifiche.</summary>
    private sealed class Graph
    {
        public string Root = "R", Changes = ""; public int Full, Delta; public HttpStatusCode DeltaStatus = HttpStatusCode.OK;
        public string FullItems = Dir("F", "Foto", "R") + "," + File("a", "a.mp4", "F") + "," + File("b", "b.mp4", "F");
        public static string Dir(string id, string n, string p) => $$"""{"id":"{{id}}","name":"{{n}}","folder":{},"parentReference":{"id":"{{p}}"} }""";
        public static string File(string id, string n, string p, int size = 5) => $$"""{"id":"{{id}}","name":"{{n}}","size":{{size}},"file":{},"parentReference":{"id":"{{p}}"} }""";
        public static string Del(string id) => $$"""{"id":"{{id}}","deleted":{} }""";
        public HttpClient Http() => new(new StubHandler(r =>
        {
            var u = r.RequestUri!.ToString();
            if (u.Contains("/root?")) return Task.FromResult(StubHandler.Json($$"""{"id":"{{Root}}"}"""));
            bool delta = u.Contains("token=");
            if (delta) Delta++; else Full++;
            if (delta && DeltaStatus != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(DeltaStatus) { Content = new StringContent("{}") });
            return Task.FromResult(StubHandler.Json($$"""{"value":[{{(delta ? Changes : FullItems)}}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/me/drive/root/delta?token={{Full + Delta}}"}"""));
        }));
    }

    private readonly string _state = Path.Combine(Directory.CreateTempSubdirectory("jdc-d").FullName, "od.gz");
    private async Task<string[]> List(Graph g, string root = "", TimeSpan? every = null) =>
        (await new OneDriveGraphSource(g.Http(), new Tok()) { StateFile = _state, FullEvery = every ?? TimeSpan.FromDays(14) }
            .ListFilesAsync(root, new ListContext(), null, default)).Select(f => f.Path).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task SecondRun_ReadsOnlyChanges()
    {
        var g = new Graph();
        Assert.Equal(["Foto/a.mp4", "Foto/b.mp4"], await List(g));
        // a eliminato, c nuovo, cartella rinominata: i file dentro seguono il nome nuovo
        g.Changes = Graph.Del("a") + "," + Graph.File("c", "c.mp4", "F") + "," + Graph.Dir("F", "Video", "R");
        Assert.Equal(["Video/b.mp4", "Video/c.mp4"], await List(g));
        g.Changes = "";
        Assert.Equal(["b.mp4", "c.mp4"], await List(g, "Video"));
        g.Changes = Graph.Del("F"); // cartella eliminata: spariscono anche i file
        Assert.Empty(await List(g));
        Assert.Equal((1, 3), (g.Full, g.Delta));
    }

    [Theory]
    [InlineData("scaduto")] [InlineData("account")] [InlineData("periodico")] [InlineData("rovinato")]
    public async Task WhenStateIsNotTrustworthy_RereadsEverything(string why)
    {
        var g = new Graph(); await List(g);
        g.FullItems = Graph.File("z", "z.mp4", "R2") + "," + Graph.File("y", "y.mp4", "R");
        if (why == "scaduto") g.DeltaStatus = HttpStatusCode.Gone;
        if (why == "account") g.Root = "R2";
        if (why == "rovinato") File.WriteAllText(_state, "x");
        Assert.Equal([why == "account" ? "z.mp4" : "y.mp4"], await List(g, "", why == "periodico" ? TimeSpan.Zero : null));
        Assert.Equal(2, g.Full);
    }

    [Fact]
    public async Task VerifiedFiles_AreNotReadAgain_UnlessChanged()
    {
        var dir = Directory.CreateTempSubdirectory("jdc-h").FullName;
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        FakeSource Phone() => new FakeSource("tel", true).Add("a.mp4", "AAAA", t).Add("b.mp4", "BBBBB", t).Add("solo.mp4", "mai copiato", t);
        var od = new FakeSource("od", true, "quickxor").Add("x/a.mp4", "AAAA", t).Add("x/b.mp4", "BBBBB", t);
        var o = new AnalysisOptions { Verify = true };
        async Task<(SearchResult, FakeSource)> Run(FakeSource p)
        {
            var e = new CompareEngine(null, dir);
            var r = await e.SearchAsync(new Location(p, ""), new Location(od, ""), o, null, default);
            if (r.PendingVerify != null) await e.VerifySearchAsync(r, null, default);
            return (r, p);
        }
        var (r1, p1) = await Run(Phone());
        Assert.Equal((2, 2), (p1.Downloaded, r1.Deletable(false).Count()));
        var (r2, p2) = await Run(Phone());
        Assert.Equal((0, 2), (p2.Downloaded, r2.Deletable(false).Count()));
        // stesso nome e dimensione ma contenuto e data diversi: va riletto e non è più cancellabile
        var (r3, p3) = await Run(Phone().Add("a.mp4", "ZZZZ", t.AddHours(1)));
        Assert.Equal(1, p3.Downloaded);
        Assert.Equal(MatchStatus.ContentDifferent, r3.Rows.Single(x => x.Source.Name == "a.mp4").Status);
        // copia tolta da OneDrive: l'impronta in memoria non basta a dirlo cancellabile
        od = new FakeSource("od", true, "quickxor").Add("x/b.mp4", "BBBBB", t);
        var (r4, _) = await Run(Phone());
        Assert.Equal(["b.mp4"], r4.Deletable(false).Select(x => x.Source.Path));
    }

    [Fact]
    public void RcloneToken_ParsesPersonal_AndNeverLeaks()
    {
        const string ok = """{"onedrive":{"type":"onedrive","drive_type":"personal","token":"{\"access_token\":\"SEGRETO\",\"expiry\":\"2026-12-27T10:00:00.123+01:00\"}"}}""";
        Assert.Equal("SEGRETO", RcloneTokenProvider.Parse(ok, "onedrive").Item1);
        foreach (var bad in new[] { ok.Replace("personal", "business"), ok.Replace("expiry", "x"), "SEGRETO" })
            Assert.DoesNotContain("SEGRETO", Assert.Throws<InvalidOperationException>(() => RcloneTokenProvider.Parse(bad, "onedrive")).ToString());
    }

    [Fact]
    public async Task RcloneSource_FallsBack_WhenIncrementalFails()
    {
        var rc = new RcloneRunner("rclone");
        try { await rc.VersionAsync(default); } catch (InvalidOperationException) { return; }
        var d = Directory.CreateTempSubdirectory("jdc-f").FullName; File.WriteAllText(Path.Combine(d, "f.txt"), "x");
        var g = new HttpClient(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") })));
        var src = new RcloneSource(rc, null) { Incremental = new OneDriveGraphSource(g, new Tok()) { StateFile = _state } };
        Assert.Equal(["f.txt"], (await src.ListFilesAsync(d, new ListContext(), null, default)).Select(x => x.Path));
    }
}
