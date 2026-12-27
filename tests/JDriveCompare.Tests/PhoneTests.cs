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
        public IPhoneSession Connect() => Locked ? throw new IOException("bloccato") : this;
        public void Dispose() { }
        private IEnumerable<string> Rel(string p) => F.Keys.Select(k => PathUtil.RelativeTo(k, p)).Where(r => !string.IsNullOrEmpty(r))!;
        public IEnumerable<string> Folders(string p) => Rel(p).Where(r => r.Contains('/')).Select(r => r.Split('/')[0]).Distinct();
        public IEnumerable<PhoneFile> Files(string p) => Rel(p).Where(r => !r.Contains('/'))
            .Select(r => { var k = PathUtil.Combine(p, r); return new PhoneFile(k, F[k].Length, null, k); });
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
        var r = await e.SearchAsync(new Location(new PhoneUsbSource(p), "Memoria interna/DCIM"), new Location(od, ""),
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
}
