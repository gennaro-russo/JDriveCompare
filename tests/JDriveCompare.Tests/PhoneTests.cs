using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

public class PhoneTests
{
    private sealed class FakePhone : IPhoneConnector, IPhoneSession
    {
        public Dictionary<string, byte[]> F = new();
        public int OpenedAt, UnplugAfter = int.MaxValue; public bool Truncate, Locked;
        public string DeviceId => "oppo"; public string Name => "OPPO";
        public int Deleted, FailDelete = int.MaxValue, PerSession = int.MaxValue, Sessions; public bool Wrote, DeadAfterDelete; private int _now;
        public bool Exists(string x) => F.ContainsKey(x);
        public void Delete(PhoneFile f) { if (!Wrote) throw new IOException("sola lettura"); if (Deleted >= FailDelete) throw new IOException("scollegato"); if (_now++ >= PerSession) return; Deleted++; F.Remove(f.Path); }
        public IPhoneSession Connect(bool write = false) => (Wrote = write) == write && (_now = 0) == 0 && (write ? ++Sessions : 0) >= 0 && (Locked || (DeadAfterDelete && !write && Deleted > 0)) ? throw new IOException("bloccato") : this;
        public void Dispose() { }
        private IEnumerable<string> Rel(string p) => F.Keys.Select(k => PathUtil.RelativeTo(k, p)).Where(r => !string.IsNullOrEmpty(r))!;
        public IEnumerable<string> Folders(string p) => Rel(p).Where(r => r.Contains('/')).Select(r => r.Split('/')[0]).Distinct();
        public IEnumerable<PhoneFile> Files(string p) => Rel(p).Where(r => !r.Contains('/'))
            .Select(r => { var k = PathUtil.Combine(p, r); return new PhoneFile(k, F[k].Length, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), k); });
        public Stream Open(PhoneFile f)
        {
            if (OpenedAt++ >= UnplugAfter) throw new IOException("scollegato");
            var d = F[f.Path];
            return new MemoryStream(Truncate ? d[..(d.Length / 2)] : d);
        }
    }

    private const string Cam = "Memoria interna/DCIM/Camera/";
    private static byte[] B(int n, int s) => Enumerable.Range(0, n).Select(i => (byte)(i * s)).ToArray();

    private static (FakePhone, FakeSource) Make()
    {
        var p = new FakePhone();
        p.F[Cam + "a.mp4"] = B(900, 3); p.F[Cam + "b.mp4"] = B(800, 5); p.F[Cam + "c.mp4"] = B(700, 7); p.F[Cam + "f.jpg"] = B(90, 7);
        var diff = B(800, 5); diff[9] ^= 1;
        var od = new FakeSource("rclone:onedrive", true, "quickxor").Add("Video/rinominato.mp4", B(900, 3)).Add("Video/b.mp4", diff);
        return (p, od);
    }

    private static async Task<SearchResult> Run(FakePhone p, FakeSource od)
    {
        var e = new CompareEngine(new ConnectionManager(new Online()));
        var r = await e.SearchAsync(new Location(new PhoneUsbSource(p) { Pause = TimeSpan.Zero }, "Memoria interna/DCIM"), new Location(od, ""),
            new AnalysisOptions { Verify = true, Extensions = JDriveCompare.Core.Models.MediaTypes.Video }, null, default);
        await e.VerifySearchAsync(r, null, default);
        return r;
    }
    private sealed class Online : INetworkProbe { public Task<bool> IsOnlineAsync(CancellationToken ct) => Task.FromResult(true); }

    [Fact]
    public async Task OnlyVerifiedVideosAreDeletable()
    {
        var (p, od) = Make();
        var r = await Run(p, od);
        Assert.Equal(["Camera/a.mp4"], r.Deletable(false).Select(x => x.Source.Path));
        Assert.Equal(MatchStatus.ContentDifferent, r.Rows.Single(x => x.Source.Name == "b.mp4").Status);
        Assert.Equal(MatchStatus.Missing, r.Rows.Single(x => x.Source.Name == "c.mp4").Status);
        Assert.Equal(0, od.Downloaded);   // niente scaricato da OneDrive
        Assert.Equal(2, p.OpenedAt);      // letti dal cavo solo i candidati
    }

    [Fact]
    public async Task Unplugged_KeepsPartialAndWarns()
    {
        var (p, od) = Make(); p.UnplugAfter = 1;
        var r = await Run(p, od);
        Assert.Single(r.Deletable(false));
        Assert.Contains(r.Notes, n => n.Contains("non verificati"));
    }

    [Fact]
    public async Task TruncatedRead_IsNeverDeletable()
    {
        var (p, od) = Make(); p.Truncate = true;
        var r = await Run(p, od);
        Assert.Empty(r.Deletable(false));
        Assert.Equal(MatchStatus.SizeOnly, r.Rows.Single(x => x.Source.Name == "a.mp4").Status);
    }

    [Fact]
    public async Task LockedPhone_ExplainsWhatToDo_WithoutNetworkRetries()
    {
        var src = new PhoneUsbSource(new FakePhone { Locked = true });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => src.ListFilesAsync("", new ListContext(), null, default));
        Assert.Contains("Trasferimento file", ex.Message);
        Assert.False(ConnectionManager.IsNetworkError(ex));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PhoneUsbSource(new FakePhone()).ListFoldersAsync("", default));
    }

    private static Task<DeleteOutcome> Del(SearchResult r, IReadOnlyCollection<MatchRow>? rows = null, Action? log = null) =>
        SafeDelete.RunAsync(r, rows ?? r.Rows.ToList(), null, null, null, _ => log?.Invoke(), default);

    [Fact]
    public async Task Delete_OnlyVerified_EvenIfAskedForAll()
    {
        var (p, od) = Make(); var r = await Run(p, od); int before = p.F.Count;
        var d = await Del(r);
        Assert.Equal(["Camera/a.mp4"], d.Deleted.Select(x => x.Source.Path));
        Assert.Equal((before - 1, 2), (p.F.Count, d.Kept.Count));
        Assert.DoesNotContain(r.Rows, x => x.Source.Name == "a.mp4");
    }

    [Theory] [InlineData("copia sparita")] [InlineData("copia cambiata")] [InlineData("originale cambiato")] [InlineData("registro")]
    public async Task Delete_ChangedSinceAnalysis_TouchesNothing(string what)
    {
        var (p, od) = Make(); var r = await Run(p, od); int before = p.F.Count;
        if (what == "copia sparita") od.Remove("Video/rinominato.mp4");
        if (what == "copia cambiata") od.Add("Video/rinominato.mp4", B(900, 9));
        if (what == "originale cambiato") p.F[Cam + "a.mp4"] = B(901, 3);
        if (what == "registro") await Assert.ThrowsAsync<IOException>(() => Del(r, null, () => throw new IOException("disco pieno")));
        else Assert.Empty((await Del(r)).Deleted);
        Assert.Equal((before, 0), (p.F.Count, p.Deleted));
    }

    [Fact]
    public async Task Delete_PhoneUnplugged_ReportsOnlyWhatIsGone()
    {
        var (p, od) = Make(); p.F[Cam + "a2.mp4"] = B(901, 3); od.Add("Video/a2.mp4", B(901, 3));
        var r = await Run(p, od); p.FailDelete = 1;
        var d = await Del(r);
        Assert.Single(d.Deleted);
        Assert.Contains(d.Kept, k => k.Row.Status == MatchStatus.IdenticalHash);
    }

    [Fact]
    public async Task SyncedPcFolder_IsTheSameFile_NeverDeletable()
    {
        // il caso reale: C:\\Users\\genna\\OneDrive\\SkyDrive camera roll contro OneDrive
        var pc = new FakeSource("local", false, "quickxor").Add("C:/Users/genna/OneDrive/Rullino/a.jpg", B(50, 3)).Add("C:/Users/genna/OneDrive/Rullino/b.jpg", B(60, 3)).Add("C:/Users/genna/OneDrive/Rullino/b2.jpg", B(60, 3));
        var od = new FakeSource("onedrive", true, "quickxor").Add("Rullino/a.jpg", B(50, 3)).Add("Rullino/b.jpg", B(60, 3)).Add("Rullino/b2.jpg", B(60, 3));
        async Task<int> N(IFileSource s, string root) => (await new CompareEngine().SearchAsync(new Location(s, root), new Location(od, ""), new AnalysisOptions(), null, default)).Deletable(true).Count();
        Assert.Equal(0, await N(pc, @"C:\Users\genna\OneDrive\Rullino"));
        Assert.Equal(0, await N(od, "Rullino")); // b e b2 sono copie tra loro: cancellandole entrambe non resterebbe nulla
        od.Add("Takeout/a.jpg", B(50, 3));
        Assert.Equal(1, await N(pc, @"C:\Users\genna\OneDrive\Rullino"));
        Assert.Equal(1, await N(od, "Rullino"));
    }

    private static (FakePhone, FakeSource) Many(int n)
    {
        var p = new FakePhone(); var od = new FakeSource("rclone:onedrive", true, "quickxor");
        for (int i = 0; i < n; i++) { p.F[$"{Cam}v{i}.mp4"] = B(100 + i, 3); od.Add($"V/v{i}.mp4", B(100 + i, 3)); }
        return (p, od);
    }

    [Fact]
    public async Task Delete_PhoneSilentlyStops_ReconnectsAndFinishes()
    {
        // il caso reale: dopo un po' il telefono ignora le cancellazioni senza dare errore
        var (p, od) = Many(120); p.PerSession = 17;
        var d = await Del(await Run(p, od));
        Assert.Equal((120, 0, 0), (d.Deleted.Count, d.Kept.Count, p.F.Count));
        Assert.True(p.Sessions > 5);
    }

    [Fact]
    public async Task Delete_PhoneAlwaysRefuses_SaysSo()
    {
        var (p, od) = Many(5); p.PerSession = 0;
        var d = await Del(await Run(p, od));
        Assert.Empty(d.Deleted);
        Assert.All(d.Kept, k => Assert.Contains("non accetta", k.Why));
        Assert.Equal(5, p.F.Count);
    }

    [Fact]
    public async Task Delete_CannotReread_StillReportsWhatIsGone_ThenAlreadyGone()
    {
        var (p, od) = Many(10); var r = await Run(p, od);
        p.DeadAfterDelete = true; p.FailDelete = 6;
        var d = await Del(r);
        Assert.Equal((6, 4), (d.Deleted.Count, d.Kept.Count));
        var (p2, od2) = Many(10); var r2 = await Run(p2, od2);
        for (int i = 0; i < 4; i++) p2.F.Remove($"{Cam}v{i}.mp4");
        var d2 = await Del(r2);
        Assert.Equal((6, 4, 0, 0), (d2.Deleted.Count, d2.AlreadyGone, d2.Kept.Count, r2.Rows.Count));
    }

    [Fact]
    public async Task Preview_ReadsPhotoFromPhone()
    {
        var p = new FakePhone(); p.F[Cam + "a.jpg"] = B(50, 1);
        var s = new PhoneUsbSource(p);
        Assert.Equal(50, (await s.PreviewAsync(Cam.TrimEnd('/'), new JDriveCompare.Core.Models.FileEntry { Path = "a.jpg", Size = 50 }, default))!.Image!.Length);
        Assert.Null(await s.PreviewAsync("", new JDriveCompare.Core.Models.FileEntry { Path = "v.mp4", Size = 50 }, default));
    }
}
