using System.Text.Json;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Reports;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

public class QuickXorTests
{
    [Theory]
    [InlineData(0, "0000000000000000000000000000000000000000")]
    [InlineData(1, "0300000000000000000000000100000000000000")]
    [InlineData(5, "0350400430f00100000000000500000000000000")]
    [InlineData(159, "be702d74409ec1b67ef631d6ad32e0a09f760e62")]
    [InlineData(160, "be702d74409ec1b67ef631d69232e0a09f760e6c")]
    [InlineData(161, "c9702d74409ec1b67ef631d69332e0a09f760e6c")]
    [InlineData(1000, "5f00b05b0f923e3a7d0fcf8d0917be3ca08f62fc")]
    [InlineData(1048583, "413e0e333d593a655d7e32fed99406ee6b9d464a")]
    public async Task MatchesRclone_InChunks(int n, string expected)
    {
        var data = Enumerable.Range(0, n).Select(i => (byte)((i * 7 + 3) % 251)).ToArray();
        using (var h = new QuickXorHash())
            Assert.Equal(expected, HashUtil.ToHex(h.ComputeHash(data)));
        // a blocchi irregolari, come durante uno streaming
        var s = new ChunkyStream(data, 37);
        Assert.Equal(expected, await HashUtil.ComputeAsync(s, "quickxor", null, default));
    }

    [Fact]
    public void Base64ToHex_GraphFormat()
    {
        var hex = "0350400430f00100000000000500000000000000";
        var b64 = Convert.ToBase64String(Convert.FromHexString(hex));
        Assert.Equal(hex, HashUtil.Base64ToHex(b64));
    }

    private sealed class ChunkyStream(byte[] data, int max) : MemoryStream(data)
    {
        private int _i;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1 + (_i++ * 13) % max)], ct);
    }
}

public class SearchTests
{
    private static readonly DateTimeOffset T = new(2024, 5, 1, 12, 0, 0, TimeSpan.Zero);
    private static byte[] Bytes(int n, int seed) => Enumerable.Range(0, n).Select(i => (byte)(i * seed % 256)).ToArray();

    private static (FakeSource g, FakeSource o) Drives()
    {
        var x = Bytes(5000, 3); var y = Bytes(4000, 5); var z = Bytes(3000, 7);
        var z2 = (byte[])z.Clone(); z2[10] ^= 1;
        var g = new FakeSource("gdrive", true, "md5")
            .Add("Foto/IMG_001.jpg", x, T).Add("Foto/IMG_002.jpg", y, T).Add("Foto/IMG_003.jpg", z, T)
            .Add("Foto/VID_004.mp4", Bytes(6000, 11), T).Add("Foto/IMG_005.jpg", Bytes(900, 13), T)
            .Add("Documenti/nota.txt", "ciao", T);
        var o = new FakeSource("onedrive", true, "quickxor")
            .Add("Immagini/2024/IMG_001.jpg", x, T.AddSeconds(30)).Add("Immagini/copia/IMG_001.jpg", x, T)
            .Add("Immagini/20240501_120000.jpg", y, T).Add("Immagini/IMG_003.jpg", z2, T)
            .Add("Immagini/IMG_005.jpg", Bytes(950, 13), T);
        return (g, o);
    }

    [Fact]
    public async Task Search_WithoutVerify_UsesNameSizeDate()
    {
        var (g, o) = Drives();
        var r = await new CompareEngine().SearchAsync(new Location(g, ""), new Location(o, ""),
            new AnalysisOptions { MediaOnly = true }, null, default);
        var st = r.Rows.ToDictionary(x => x.Source.Path, x => x.Status);
        Assert.Equal(5, r.Rows.Count); // nota.txt esclusa da "solo media"
        Assert.Equal(MatchStatus.NameSizeDate, st["Foto/IMG_001.jpg"]);
        Assert.Equal(MatchStatus.RenamedSizeDate, st["Foto/IMG_002.jpg"]);
        Assert.Equal(MatchStatus.NameSizeDate, st["Foto/IMG_003.jpg"]);
        Assert.Equal(MatchStatus.Missing, st["Foto/VID_004.mp4"]);
        Assert.Equal(MatchStatus.NameOnly, st["Foto/IMG_005.jpg"]);
        Assert.Null(r.HashUsed);
        Assert.Null(r.PendingVerify);
    }

    [Fact]
    public async Task Search_Verify_DownloadsOnlySourceCandidates_AndDetectsDifferences()
    {
        var (g, o) = Drives();
        var engine = new CompareEngine();
        var r = await engine.SearchAsync(new Location(g, ""), new Location(o, ""),
            new AnalysisOptions { MediaOnly = true, Verify = true }, null, default);
        Assert.NotNull(r.PendingVerify);
        Assert.Equal("quickxor", r.PendingVerify!.HashType);
        Assert.Equal(3, r.PendingVerify.NeedA.Count); // 001, 002, 003: solo i file con candidati
        Assert.Empty(r.PendingVerify.NeedB);           // OneDrive ha già il QuickXor
        await engine.VerifySearchAsync(r, null, default);
        Assert.Equal(3, g.Downloaded);
        Assert.Equal(0, o.Downloaded);
        var st = r.Rows.ToDictionary(x => x.Source.Path, x => x.Status);
        Assert.Equal(MatchStatus.IdenticalHash, st["Foto/IMG_001.jpg"]);
        Assert.Equal(MatchStatus.IdenticalHash, st["Foto/IMG_002.jpg"]);
        Assert.Equal(MatchStatus.ContentDifferent, st["Foto/IMG_003.jpg"]);
        Assert.Equal(2, r.Deletable(false).Count());
        Assert.Equal(2, r.ToCopy.Count());
        Assert.Equal("Immagini/20240501_120000.jpg", r.Rows.Single(x => x.Source.Path == "Foto/IMG_002.jpg").Match!.Path);
    }

    [Fact]
    public async Task Search_CommonHash_NoDownloadNeeded()
    {
        var (_, o) = Drives();
        var takeout = new FakeSource("onedrive", true, "quickxor")
            .Add("Takeout/Google Foto/IMG_001.jpg", Bytes(5000, 3), T)
            .Add("Takeout/Google Foto/IMG_003.jpg", Bytes(3000, 7), T);
        var r = await new CompareEngine().SearchAsync(new Location(takeout, "Takeout"), new Location(o, "Immagini"),
            new AnalysisOptions { Verify = true }, null, default);
        Assert.Equal("quickxor", r.HashUsed);
        Assert.Null(r.PendingVerify);
        Assert.Equal(MatchStatus.IdenticalHash, r.Rows.Single(x => x.Source.Name == "IMG_001.jpg").Status);
        Assert.Equal(MatchStatus.ContentDifferent, r.Rows.Single(x => x.Source.Name == "IMG_003.jpg").Status);
    }

    [Fact]
    public async Task Search_MinSize_FiltersOnlySource()
    {
        var (g, o) = Drives();
        var r = await new CompareEngine().SearchAsync(new Location(g, "Foto"), new Location(o, ""),
            new AnalysisOptions { MinSize = 4500 }, null, default);
        Assert.Equal(["IMG_001.jpg", "VID_004.mp4"], r.Rows.Select(x => x.Source.Name).OrderBy(x => x));
    }

    [Fact]
    public async Task Takeout_DateFromJson()
    {
        var src = new FakeSource("local", false)
            .Add("Foto/IMG_9.jpg", Bytes(100, 3), DateTimeOffset.UtcNow)
            .Add("Foto/IMG_9.jpg.json", JsonSerializer.Serialize(new { title = "IMG_9.jpg", photoTakenTime = new { timestamp = "1700000000" } }));
        var files = await new CompareEngine().LoadAsync(new Location(src, ""), new AnalysisOptions { UseTakeout = true }, true, null, default);
        var f = Assert.Single(files);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), f.Date);
    }
}

public class CompareAndDuplicatesTests
{
    [Fact]
    public async Task Compare_ByRelativePath()
    {
        var a = new FakeSource("a", true, "md5").Add("x/1.txt", "uno").Add("x/2.txt", "due").Add("x/3.txt", "tre");
        var b = new FakeSource("b", true, "md5").Add("y/1.txt", "uno").Add("y/2.txt", "DUE").Add("y/4.txt", "quattro");
        var r = await new CompareEngine().CompareAsync(new Location(a, "x"), new Location(b, "y"), new AnalysisOptions(), null, default);
        var st = r.Rows.ToDictionary(x => x.Any.Path, x => x.Status);
        Assert.Equal(CompareStatus.SameHash, st["1.txt"]);
        Assert.Equal(CompareStatus.ContentDifferent, st["2.txt"]);
        Assert.Equal(CompareStatus.OnlyInA, st["3.txt"]);
        Assert.Equal(CompareStatus.OnlyInB, st["4.txt"]);
    }

    [Fact]
    public async Task Compare_Verify_DifferentHashTypes()
    {
        var a = new FakeSource("g", true, "md5").Add("1.txt", "uno").Add("2.txt", "due");
        var b = new FakeSource("o", true, "quickxor").Add("1.txt", "uno").Add("2.txt", "DUE");
        var e = new CompareEngine();
        var r = await e.CompareAsync(new Location(a, ""), new Location(b, ""), new AnalysisOptions { Verify = true }, null, default);
        Assert.Equal(2, r.PendingVerify!.NeedA.Count);
        await e.VerifyCompareAsync(r, null, default);
        Assert.Equal(CompareStatus.SameHash, r.Rows.Single(x => x.Any.Path == "1.txt").Status);
        Assert.Equal(CompareStatus.ContentDifferent, r.Rows.Single(x => x.Any.Path == "2.txt").Status);
    }

    [Fact]
    public async Task Duplicates_ByNativeHash_KeepsOldest()
    {
        var t = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var s = new FakeSource("o", true, "quickxor")
            .Add("Rullino/a.jpg", "AAAA", t.AddDays(5)).Add("Takeout/a.jpg", "AAAA", t).Add("Altro/b.jpg", "AAAA", t.AddDays(9))
            .Add("c.jpg", "BBBB").Add("d.jpg", "CCCCCC");
        var r = await new CompareEngine().DuplicatesAsync(new Location(s, ""), new AnalysisOptions(), null, default);
        var g = Assert.Single(r.Groups);
        Assert.Equal("Takeout/a.jpg", g.Files[0].Path);
        Assert.Equal(3, g.Files.Count);
        Assert.Equal(8, r.Wasted);
    }

    [Fact]
    public async Task Duplicates_NoHash_VerifyComputesMd5()
    {
        var s = new FakeSource("local", false).Add("a/x.jpg", "1234").Add("b/x.jpg", "1234").Add("c/y.jpg", "9999");
        var e = new CompareEngine();
        var r = await e.DuplicatesAsync(new Location(s, ""), new AnalysisOptions { Verify = true }, null, default);
        Assert.Equal("nome + dimensione", Assert.Single(r.Groups).Criterion);
        Assert.Equal(3, r.PendingVerify!.NeedA.Count);
        await e.VerifyDuplicatesAsync(r, null, default);
        Assert.Equal("hash md5", Assert.Single(r.Groups).Criterion);
        Assert.Equal(2, r.Groups[0].Files.Count);
    }

    [Fact]
    public async Task Csv_IsExcelFriendly()
    {
        var a = new FakeSource("a", true, "md5").Add("x;y.txt", "uno");
        var b = new FakeSource("b", true, "md5").Add("x;y.txt", "uno");
        var r = await new CompareEngine().SearchAsync(new Location(a, ""), new Location(b, ""), new AnalysisOptions(), null, default);
        var csv = CsvExport.Search(r);
        Assert.Contains("\"x;y.txt\"", csv);
        Assert.StartsWith("stato;cancellabile", csv);
    }
}

public class ParsingTests
{
    [Fact]
    public void Graph_Delta_BuildsPathsAndHashes()
    {
        var hex = "0350400430f00100000000000500000000000000";
        var b64 = Convert.ToBase64String(Convert.FromHexString(hex));
        var json = $$$"""
        {"value":[
          {"id":"R","name":"root","root":{},"folder":{}},
          {"id":"F1","name":"Immagini","folder":{},"parentReference":{"id":"R"}},
          {"id":"F2","name":"Rullino","folder":{},"parentReference":{"id":"F1"}},
          {"id":"A","name":"IMG 1.jpg","size":123,"file":{"hashes":{"quickXorHash":"{{{b64}}}"}},"parentReference":{"id":"F2"},
           "fileSystemInfo":{"lastModifiedDateTime":"2024-05-01T10:00:00Z"}},
          {"id":"B","name":"doc.txt","size":5,"file":{},"parentReference":{"id":"R"}},
          {"id":"C","name":"vecchio.jpg","deleted":{},"parentReference":{"id":"F2"}},
          {"id":"N","name":"Note","package":{"type":"oneNote"},"parentReference":{"id":"R"}}
        ]}
        """;
        using var doc = JsonDocument.Parse(json);
        var items = OneDriveGraphSource.ParseDeltaPage(doc.RootElement).ToList();
        var all = OneDriveGraphSource.BuildEntries(items, "");
        Assert.Equal(2, all.Count);
        var img = all.Single(e => e.Name == "IMG 1.jpg");
        Assert.Equal("Immagini/Rullino/IMG 1.jpg", img.Path);
        Assert.Equal(hex, img.Hashes["quickxor"]);
        Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.Zero), img.ModTime);
        var sub = OneDriveGraphSource.BuildEntries(items, "immagini");
        Assert.Equal("Rullino/IMG 1.jpg", Assert.Single(sub).Path);
    }

    [Fact]
    public void Google_BuildsPaths_SkipsNativeDocs()
    {
        var json = """
        {"files":[
          {"id":"f1","name":"Foto","mimeType":"application/vnd.google-apps.folder","parents":["ROOT"]},
          {"id":"a","name":"a.jpg","mimeType":"image/jpeg","parents":["f1"],"size":"2048","md5Checksum":"ABCDEF","modifiedTime":"2024-01-01T00:00:00.000Z"},
          {"id":"d","name":"Documento","mimeType":"application/vnd.google-apps.document","parents":["ROOT"]},
          {"id":"o","name":"orfano.pdf","mimeType":"application/pdf","parents":["SHARED"],"size":"10"}
        ]}
        """;
        using var doc = JsonDocument.Parse(json);
        var items = GoogleDriveSource.ParsePage(doc.RootElement).ToList();
        var e = GoogleDriveSource.BuildEntries(items, "ROOT", "");
        Assert.Equal(2, e.Count);
        var a = e.Single(x => x.Name == "a.jpg");
        Assert.Equal("Foto/a.jpg", a.Path);
        Assert.Equal(2048, a.Size);
        Assert.Equal("abcdef", a.Hashes["md5"]);
        Assert.Equal("_fuori_da_Il_mio_Drive/orfano.pdf", e.Single(x => x.Name == "orfano.pdf").Path);
    }

    [Fact]
    public void Rclone_ParseLsjsonAndHashsum()
    {
        var json = """[{"Path":"a/b.jpg","Name":"b.jpg","Size":5,"ModTime":"2026-12-24T06:32:03.649377963+01:00","IsDir":false,"Hashes":{"MD5":"5F42","quickxor":"6348"}},{"Path":"a","IsDir":true}]""";
        var e = Assert.Single(RcloneSource.ParseLsjson(json));
        Assert.Equal("5f42", e.Hashes["md5"]);
        Assert.NotNull(e.ModTime);
        var h = RcloneSource.ParseHashsum("abc123  dir/file one.jpg\r\nERROR  x\nUNSUPPORTED  y\n").ToList();
        Assert.Equal(("dir/file one.jpg", "abc123"), Assert.Single(h));
    }

    [Theory]
    [InlineData("100M", 104857600L)]
    [InlineData("1,5G", 1610612736L)]
    [InlineData("", 0L)]
    [InlineData("512", 512L)]
    public void ParseSize(string s, long expected) => Assert.Equal(expected, Format.ParseSize(s));

    [Fact]
    public void PathUtil_RelativeTo()
    {
        Assert.Equal("b/c.txt", PathUtil.RelativeTo("A/b/c.txt", "a"));
        Assert.Null(PathUtil.RelativeTo("Ab/c.txt", "a"));
        Assert.Equal("x", PathUtil.Normalize("\\x\\"));
    }
}

public class OAuthTests
{
    [Fact]
    public void GoogleRedirect_FromIosClientId() =>
        Assert.Equal("com.googleusercontent.apps.123-abc:/oauth2redirect",
            OAuthProvider.GoogleRedirect("123-abc.apps.googleusercontent.com"));

    [Fact]
    public void Pkce_ChallengeIsS256()
    {
        var (v, c) = OAuthAccount.CreatePkce();
        var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(v)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, c);
        Assert.True(v.Length >= 43);
    }

    [Fact]
    public void ParseQuery_AndIdToken()
    {
        var q = OAuthAccount.ParseQuery(new Uri("jdrivecompare://auth?code=A%2FB&state=xyz"));
        Assert.Equal("A/B", q["code"]);
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"email\":\"g@example.com\"}")).TrimEnd('=');
        Assert.Equal("g@example.com", OAuthAccount.AccountFromIdToken($"h.{payload}.s"));
    }

    [Fact]
    public async Task Refresh_UsesRefreshToken()
    {
        var store = new MemStore();
        await store.SetAsync("tok_ms", JsonSerializer.Serialize(new TokenSet { AccessToken = "old", RefreshToken = "R1", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }));
        string? sentForm = null;
        var http = new HttpClient(new StubHandler(async req =>
        {
            sentForm = await req.Content!.ReadAsStringAsync();
            return StubHandler.Json("{\"access_token\":\"new\",\"expires_in\":3600}");
        }));
        var acc = new OAuthAccount("ms", OAuthProvider.Microsoft(), () => "cid", () => OAuthProvider.MicrosoftRedirect, http, store, null);
        Assert.Equal("new", await acc.GetAccessTokenAsync(default));
        Assert.Contains("grant_type=refresh_token", sentForm);
        Assert.Contains("refresh_token=R1", sentForm);
        Assert.Contains("R1", await store.GetAsync("tok_ms")); // il refresh token resta salvato
    }

    private sealed class MemStore : ISecretStore
    {
        private readonly Dictionary<string, string> _d = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(_d.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { _d[key] = value; return Task.CompletedTask; }
        public void Remove(string key) => _d.Remove(key);
    }
}

public sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> f) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => f(request);

    public static HttpResponseMessage Json(string s, System.Net.HttpStatusCode code = System.Net.HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(s, System.Text.Encoding.UTF8, "application/json") };
}
