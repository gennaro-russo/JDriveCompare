using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

/// <summary>Casi trovati dalla revisione del codice: nessun file deve risultare cancellabile per errore.</summary>
public class RegressionTests
{
    private static byte[] B(int n, int s) => Enumerable.Range(0, n).Select(i => (byte)(i * s % 256)).ToArray();

    [Fact]
    public async Task SameDrive_SameRoot_NeverMatchesItself()
    {
        var od = new FakeSource("onedrive", true, "quickxor").Add("Foto/a.jpg", B(100, 3)).Add("Foto/b.jpg", B(200, 5));
        var r = await new CompareEngine().SearchAsync(new Location(od, ""), new Location(od, ""), new AnalysisOptions { Verify = true }, null, default);
        Assert.All(r.Rows, x => Assert.Equal(MatchStatus.Missing, x.Status));
        Assert.Empty(r.Deletable(true));
    }

    [Fact]
    public async Task SameDrive_SubfolderInsideRoot_FindsOnlyOtherCopies()
    {
        var od = new FakeSource("onedrive", true, "quickxor")
            .Add("Takeout/a.jpg", B(100, 3)).Add("Rullino/a.jpg", B(100, 3)).Add("Takeout/solo.jpg", B(300, 7));
        var r = await new CompareEngine().SearchAsync(new Location(od, "Takeout"), new Location(od, ""), new AnalysisOptions(), null, default);
        var a = r.Rows.Single(x => x.Source.Name == "a.jpg");
        Assert.Equal(MatchStatus.IdenticalHash, a.Status);
        Assert.Equal("Rullino/a.jpg", a.Match!.Path);
        Assert.Equal(MatchStatus.Missing, r.Rows.Single(x => x.Source.Name == "solo.jpg").Status);
    }

    [Fact]
    public async Task EmptyFiles_NeverIdenticalByHash()
    {
        var a = new FakeSource("g", true, "md5").Add("x/.nomedia", []);
        var b = new FakeSource("o", true, "md5").Add("y/marker", []);
        var r = await new CompareEngine().SearchAsync(new Location(a, ""), new Location(b, ""), new AnalysisOptions(), null, default);
        Assert.Equal(MatchStatus.Missing, Assert.Single(r.Rows).Status);
        Assert.Empty(r.Deletable(true));
    }

    [Fact]
    public void DuplicatePathInSource_NotExported()
    {
        var src = new FakeSource("g", true);
        var dst = new FakeSource("o", true);
        FileEntry F(string p, string h, string id) { var e = new FileEntry { Path = p, Size = 10, Id = id }; e.Hashes["md5"] = h; return e; }
        var A = new List<FileEntry> { F("Foto/x.jpg", "aa", "1"), F("Foto/x.jpg", "bb", "2") };
        var Bl = new List<FileEntry> { F("Foto/x.jpg", "aa", "9") };
        var r = CompareEngine.Match(new Location(src, ""), new Location(dst, ""), A, Bl, new AnalysisOptions());
        Assert.Equal(MatchStatus.IdenticalHash, r.Rows.Single(x => x.Source.Id == "1").Status);
        Assert.Equal(MatchStatus.ContentDifferent, r.Rows.Single(x => x.Source.Id == "2").Status);
        Assert.Empty(r.Deletable(true)); // percorso ambiguo: fuori dalle liste
    }

    [Fact]
    public void PartialHashes_CandidateWithoutHashIsVerifiedNotDismissed()
    {
        var src = new FakeSource("g", true);
        var dst = new FakeSource("o", true);
        FileEntry F(string p, string? qx) { var e = new FileEntry { Path = p, Size = 50, Id = p }; if (qx != null) e.Hashes["quickxor"] = qx; return e; }
        var A = new List<FileEntry> { new() { Path = "a.jpg", Size = 50, Id = "a" } };
        var Bl = new List<FileEntry> { F("x.jpg", "11"), F("y.jpg", "22"), F("copia.jpg", null) };
        var o = new AnalysisOptions { Verify = true };
        var r = CompareEngine.Match(new Location(src, ""), new Location(dst, ""), A, Bl, o);
        var plan = CompareEngine.PlanSearchVerify(r, A, Bl, o)!;
        Assert.Contains(plan.NeedB, b => b.Path == "copia.jpg");
        // se la verifica calcola per A un hash diverso da x e y, ma copia.jpg non ha hash: niente "Mancante" affrettato
        A[0].Hashes["quickxor"] = "33";
        CompareEngine.ApplySearchVerify(r, "quickxor");
        Assert.NotEqual(MatchStatus.Missing, r.Rows[0].Status);
    }

    [Fact]
    public async Task Compare_DuplicatePaths_AreShownNotDropped()
    {
        var a = new FakeSource("a", true, "md5").Add("Foto/x.jpg", "1").Add("foto/X.JPG", "2");
        var b = new FakeSource("b", true, "md5").Add("Foto/x.jpg", "1");
        var r = await new CompareEngine().CompareAsync(new Location(a, ""), new Location(b, ""), new AnalysisOptions(), null, default);
        Assert.Equal(3, r.Rows.Count);
        Assert.All(r.Rows, x => Assert.Equal(CompareStatus.Ambiguous, x.Status));
    }

    [Fact]
    public void RcloneLocal_DriveRootKeepsBackslash()
    {
        var s = new RcloneSource(new RcloneRunner("rclone"), null);
        Assert.Equal("D:\\", s.Target("D:"));
        Assert.Equal("D:\\", s.Target("D:\\"));
        Assert.Equal("D:\\Takeout", s.Target("D:\\Takeout\\"));
    }
}
