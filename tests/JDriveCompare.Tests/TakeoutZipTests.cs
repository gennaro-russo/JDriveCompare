using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

public class TakeoutZipTests
{
    private readonly string _t = Directory.CreateTempSubdirectory("jdc-z").FullName;
    private static byte[] R(int seed, int n) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    private static string Json(DateTime utc) => $$"""{"title":"x","photoTakenTime":{"timestamp":"{{new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeSeconds()}}"} }""";

    private void Zip(string name, params (string P, object D)[] files)
    {
        using var z = ZipFile.Open(Path.Combine(_t, name), ZipArchiveMode.Create);
        foreach (var (p, d) in files)
        {
            using var s = z.CreateEntry(p, d is string ? CompressionLevel.Optimal : CompressionLevel.NoCompression).Open();
            s.Write(d is string x ? System.Text.Encoding.UTF8.GetBytes(x) : (byte[])d);
        }
    }

    private const string Y = "Takeout/Google Foto/Foto del 2023/";

    private void Sample()
    {
        Zip("takeout-20240101T000000Z-001.zip", (Y + "DSC1.jpg", R(1, 5_000_000)), (Y + "IMG_20230510_101010.jpg", R(2, 3_000_000)), (Y + "DSC2.jpg", R(3, 2_000_000)), ("Takeout/archive_browser.html", "x"), ("Takeout/Drive/Matrimonio/x.jpg", R(50, 700)));
        // il json di DSC1 è nell'altro archivio
        Zip("takeout-20240101T000000Z-002.zip", (Y + "DSC1.jpg.supplemental-metadata.json", Json(new(2023, 6, 15, 10, 0, 0))), (Y + "DSC2.jpg.json", Json(new(2023, 6, 20, 10, 0, 0))),
            (Y + "DSC3(1).jpg", R(4, 1000)), (Y + "DSC3.jpg.supplemental-metadata(1).json", Json(new(2023, 7, 1, 10, 0, 0))), (Y + "DSC3.jpg.supplemental-metadata.json", Json(new(1999, 7, 1, 10, 0, 0))));
        File.WriteAllBytes(Path.Combine(_t, "takeout-20240101T000000Z-003.zip"), R(9, 5000)); // rovinato
        File.WriteAllBytes(Path.Combine(_t, "altro.zip"), R(9, 50));
    }

    private sealed class Tok : IAccessTokenProvider { public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("t"); public Task InvalidateAsync() => Task.CompletedTask; }

    /// <summary>OneDrive finto con gli zip veri, che risponde a pezzi e ogni tanto cade.</summary>
    private sealed class CloudZips(string dir) : IFileSource, ISeekableSource
    {
        public int Requests, CutAfter = int.MaxValue; public long Bytes;
        public string Id => "onedrive"; public string DisplayName => "OneDrive"; public bool IsRemote => true; public string DisplayPath(string r) => "onedrive:" + r;
        public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string p, CancellationToken ct) => Task.FromResult<IReadOnlyList<FolderEntry>>([]);
        public Task<List<FileEntry>> ListFilesAsync(string root, ListContext c, IProgress<string>? p, CancellationToken ct) => Task.FromResult(Directory.GetFiles(dir).Select(f => new FileEntry { Path = "Backup/" + Path.GetFileName(f), Size = new FileInfo(f).Length, Id = Path.GetFileName(f) }).ToList());
        public Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string r, IReadOnlyList<FileEntry> f, string h, IProgress<HashProgress>? p, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream?> OpenReadAsync(string r, FileEntry f, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenSeekableAsync(string root, FileEntry file, CancellationToken ct) => new OneDriveGraphSource(new HttpClient(new StubHandler(r =>
        {
            Requests++;
            var name = Uri.UnescapeDataString(r.RequestUri!.AbsolutePath.Split('/')[^2]);
            var all = File.ReadAllBytes(Path.Combine(dir, name));
            var g = r.Headers.Range!.Ranges.Single(); long from = g.From!.Value, to = g.To ?? all.Length - 1;
            var part = all[(int)from..(int)(to + 1)];
            Stream body = g.To == null && Requests % CutAfter == 0 ? new Cut(part) : new Count(part, n => Bytes += n);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) { Headers = { ContentRange = new ContentRangeHeaderValue(from, to, all.Length) } } });
        })), new Tok()).OpenSeekableAsync(root, file, ct);
        private class Count(byte[] b, Action<int> on) : MemoryStream(b) { public override int Read(byte[] x, int o, int c) { var n = base.Read(x, o, c); on(n); return n; } public override int Read(Span<byte> x) { var n = base.Read(x); on(n); return n; } }
        private sealed class Cut(byte[] b) : MemoryStream(b[..(b.Length / 2)]) { }
    }

    private static async Task<SearchResult> Search(IFileSource a, IFileSource b, string root, string? cache = null)
    {
        var e = new CompareEngine(null, cache);
        var r = await e.SearchAsync(new Location(a, root), new Location(b, ""), new AnalysisOptions { Verify = true, MediaOnly = true }, null, default);
        if (r.PendingVerify != null) await e.VerifySearchAsync(r, null, default);
        foreach (var w in e.Warnings) r.Notes.Add(w);
        return r;
    }

    private static FakeDrive Dest()
    {
        var o = new FakeDrive("o", "quickxor");
        o.F["Foto/a.jpg"] = (R(1, 5_000_000), DateTimeOffset.UnixEpoch, null, "a");
        o.F["Foto/b.jpg"] = (R(2, 3_000_000), DateTimeOffset.UnixEpoch, null, "b");
        o.F["Foto/c.jpg"] = (R(77, 2_000_000), DateTimeOffset.UnixEpoch, null, "c"); // stessa dimensione, contenuto diverso
        return o;
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task ReadsZips_VerifiesAndReportsMonths(bool cloud)
    {
        Sample();
        var c = new CloudZips(_t) { CutAfter = 3 };
        IFileSource inner = cloud ? c : new RcloneSource(new RcloneRunner("rclone"), null);
        if (!cloud && !File.Exists("/usr/local/bin/rclone")) return;
        var z = new TakeoutZipSource(inner);
        var o = Dest();
        var r = await Search(z, o, cloud ? "" : _t, _t + "/cache");
        Assert.Equal(4, r.Rows.Count);
        MatchRow Row(string n) => r.Rows.Single(x => x.Source.Name == n);
        Assert.Equal(MatchStatus.IdenticalHash, Row("DSC1.jpg").Status);
        Assert.Equal(MatchStatus.IdenticalHash, Row("IMG_20230510_101010.jpg").Status);
        Assert.Equal(MatchStatus.Missing, Row("DSC2.jpg").Status);
        Assert.Contains(r.Notes, n => n.Contains("003.zip") && n.Contains("rovinato"));
        Assert.DoesNotContain(r.Notes, n => n.Contains("altro.zip"));
        // mappa completa: nome, dimensione e hash di ogni file, anche dei mancanti
        Assert.All(r.Rows, x => Assert.True(x.Source.Hashes.ContainsKey("quickxor"), x.Source.Path));
        var map = JDriveCompare.Core.Reports.CsvExport.ZipMap(r).Split('\n');
        Assert.Equal(6, map.Length);
        Assert.Contains(map, l => l.StartsWith((cloud ? "Backup/" : "") + "takeout-20240101T000000Z-001.zip;" + Y + "DSC2.jpg;DSC2.jpg;2000000;quickxor;" + FakeSource.Hash(R(3, 2_000_000), "quickxor") + ";2023-06-20"));
        var m = MonthReport.Build(r);
        Assert.Equal([(2023, 7, 1), (2023, 6, 1), (2023, 5, 0)], m.Select(x => (x.Year, x.Month, x.Left)));
        Assert.False(SafeDelete.IsAvailable(r)); // dagli zip non si cancella

        // salvato e riaperto: si copia direttamente dallo zip in Anno/Mese
        var st = new ResultStore(_t + "/r"); st.Save(r);
        r = (SearchResult)st.Load(r.StoreId!, (i, _) => i == "o" ? o : new TakeoutZipSource(inner));
        var t = await DriveTransfer.RunAsync(r, r.Transferable(true).ToList(), new TransferOptions { Target = new TargetChoice { Mode = TargetMode.YearMonth, PhotoBase = "R" } }, _t + "/tmp", _t + "/log", null, null, null, default);
        Assert.Equal((2, 0), (t.Copied, t.Kept.Count));
        Assert.Equal(R(3, 2_000_000), o.F["R/2023/06/DSC2.jpg"].D); Assert.Equal(2023, o.F["R/2023/06/DSC2.jpg"].M.Year);
        Assert.Contains("R/2023/07/DSC3(1).jpg", o.F.Keys);
        Assert.All(MonthReport.Build(r), x => Assert.Equal(0, x.Left));
        // la seconda analisi non rilegge ciò che ha già verificato
        long before = c.Bytes;
        var again = await new CompareEngine(null, _t + "/cache").SearchAsync(new Location(new TakeoutZipSource(inner), cloud ? "" : _t), new Location(Dest(), ""), new AnalysisOptions { Verify = true, MediaOnly = true }, null, default);
        Assert.Null(again.PendingVerify); Assert.All(again.Rows, x => Assert.NotEmpty(x.Source.Hashes));
        before = c.Bytes;
        await Search(new TakeoutZipSource(inner), Dest(), cloud ? "" : _t, _t + "/cache");
        Assert.True(c.Bytes - before < 4_500_000, (c.Bytes - before).ToString());
    }

    [Fact]
    public async Task Cloud_UsesFewRequests_AndLongDropFails()
    {
        Zip("takeout-1.zip", Enumerable.Range(0, 60).Select(i => ($"{Y}a{i}.jpg", (object)R(i, 200_000))).ToArray());
        var c = new CloudZips(_t);
        var z = new TakeoutZipSource(c);
        var l = await z.ListFilesAsync("", new ListContext(), null, default);
        Assert.Equal((60, 1), (l.Count, c.Requests)); // solo l'indice
        var h = await z.ComputeHashesAsync("", l, "md5", null, default);
        Assert.Equal(60, h.Count); Assert.True(c.Requests <= 3, c.Requests.ToString());
        Assert.All(l, f => Assert.Equal(FakeSource.Hash(R(int.Parse(f.Name[1..^4]), 200_000), "md5"), h[f]));
        Assert.Equal(200_000, (await z.PreviewAsync("", l[7], default))!.Image!.Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TakeoutZipSource(new CloudZips(Directory.CreateTempSubdirectory().FullName)).ListFilesAsync("", new ListContext(), null, default));
    }

    [Fact]
    public void MissingParts_AndFolderDetection()
    {
        Assert.Equal(["takeout-20261229T074144Z-1-002.zip", "takeout-20261229T074144Z-1-004.zip"],
            TakeoutZipSource.MissingParts(["takeout-20261229T074144Z-1-001.zip", "takeout-20261229T074144Z-1-003 (1).zip", "takeout-20261229T074144Z-1-005.zip", "altro.zip", "takeout-20251124T1Z-001.zip"]));
        Assert.False(TakeoutZipSource.LooksLikeZips(_t)); Sample(); Assert.True(TakeoutZipSource.LooksLikeZips(_t));
        File.WriteAllBytes(Path.Combine(_t, "a.JPG"), [1]); Assert.False(TakeoutZipSource.LooksLikeZips(_t)); Assert.False(TakeoutZipSource.LooksLikeZips(_t + "/no"));
    }

    [Theory]
    [InlineData("IMG.jpg.json", "IMG.jpg")] [InlineData("IMG.jpg.supplemental-metadata.json", "IMG.jpg")] [InlineData("IMG.jpg.supplemental-metadata(2).json", "IMG(2).jpg")]
    [InlineData("IMG.jpg(1).json", "IMG(1).jpg")] [InlineData("PXL_20230101_101010123.jpg.supplemental-me.json", "PXL_20230101_101010123.jpg")] [InlineData("IMG.jpg.json", "IMG-modificato.jpg")] [InlineData("a.b.HEIC.suppl.json", "A.b.heic")]
    public void SidecarNames(string json, string photo) => Assert.Equal(TakeoutZipSource.SideKey(json), TakeoutZipSource.PhotoKey(photo));
}
