using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Net;
using JDriveCompare.Core.Sources;
using Xunit;

namespace JDriveCompare.Tests;

public class NetworkTests
{
    private sealed class FakeProbe : INetworkProbe
    {
        public int OfflineChecks;
        public Task<bool> IsOnlineAsync(CancellationToken ct) => Task.FromResult(OfflineChecks-- <= 0);
    }

    private static ConnectionManager Fast(FakeProbe p) => new(p) { PollInterval = TimeSpan.FromMilliseconds(5) };

    [Fact]
    public void RecognizesTheRealRcloneError()
    {
        var err = "2026/12/24 11:52:55 ERROR : Progetti Software/src/x: error listing: couldn't list files: Get \"https://graph.microsoft.com/v1.0/drives/1/items/2/children?$top=1000\": dial tcp: lookup graph.microsoft.com: no such host";
        Assert.True(ConnectionManager.IsNetworkErrorText(err));
        Assert.False(ConnectionManager.IsNetworkErrorText("ERROR : Vault personale: error listing: couldn't list files: invalidRequest: invalidResourceId: ObjectHandle is Invalid"));
    }

    [Fact]
    public async Task ListingFailsTwice_ThenSucceedsAfterNetworkReturns()
    {
        var probe = new FakeProbe { OfflineChecks = 3 };
        var net = Fast(probe);
        int offlineEvents = 0;
        net.Changed += () => { if (net.State == ConnectionState.Offline) offlineEvents++; };
        var src = new FakeSource("onedrive", true, "quickxor").Add("a.jpg", "AAA");
        src.FailListings = 2;
        var e = new CompareEngine(net);
        var r = await e.DuplicatesAsync(new Location(src, ""), new AnalysisOptions(), null, default);
        Assert.Equal(3, src.Listed);
        Assert.Equal(ConnectionState.Online, net.State);
        Assert.True(offlineEvents > 0);
        Assert.Empty(r.Groups);
    }

    [Fact]
    public async Task GivesUpAfterMaxAttempts()
    {
        var net = Fast(new FakeProbe()) ;
        net.MaxAttempts = 3;
        var src = new FakeSource("onedrive", true) { FailListings = 10 };
        await Assert.ThrowsAsync<NetworkException>(() =>
            new CompareEngine(net).DuplicatesAsync(new Location(src, ""), new AnalysisOptions(), null, default));
        Assert.Equal(3, src.Listed);
    }

    [Fact]
    public async Task Cancel_WhileWaitingForNetwork()
    {
        var net = Fast(new FakeProbe { OfflineChecks = int.MaxValue });
        var src = new FakeSource("onedrive", true) { FailListings = 1 };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CompareEngine(net).DuplicatesAsync(new Location(src, ""), new AnalysisOptions(), null, cts.Token));
    }

    [Fact]
    public async Task ListingCache_AvoidsRereadingAfterFailure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jdc-cache-" + Guid.NewGuid());
        var src = new FakeSource("onedrive", true, "quickxor").Add("Foto/a.jpg", "AAA").Add("Foto/b.jpg", "AAA");
        var o = new AnalysisOptions { ReuseListingMinutes = 60 };
        var r1 = await new CompareEngine(null, dir).DuplicatesAsync(new Location(src, ""), o, null, default);
        var r2 = await new CompareEngine(null, dir).DuplicatesAsync(new Location(src, ""), o, null, default);
        Assert.Equal(1, src.Listed);
        Assert.Equal(r1.Wasted, r2.Wasted);
        Assert.Equal("quickxor", r2.HashUsed); // gli hash sono salvati con l'elenco
        await new CompareEngine(null, dir).DuplicatesAsync(new Location(src, ""), new AnalysisOptions(), null, default);
        Assert.Equal(2, src.Listed); // senza riuso rilegge
    }

    [Fact]
    public async Task ExcludedFolders_AreSkippedAtAnyLevel()
    {
        var src = new FakeSource("onedrive", true, "quickxor")
            .Add("Progetti Software/src/app/node_modules/x/index.js", "1")
            .Add("Progetti Software/src/app/main.js", "2")
            .Add("Vault personale/passaporto.jpg", "3");
        var files = await new CompareEngine().LoadAsync(new Location(src, ""), new AnalysisOptions(), true, null, default);
        Assert.Equal(["Progetti Software/src/app/main.js"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task Rclone_Local_ExcludesNodeModules()
    {
        var root = Path.Combine(Path.GetTempPath(), "jdc-rc-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "app", "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(root, "app", "node_modules", "pkg", "i.js"), "x");
        File.WriteAllText(Path.Combine(root, "app", "main.js"), "y");
        var rc = new RcloneRunner("rclone");
        try { await rc.VersionAsync(default); } catch (InvalidOperationException) { return; } // rclone assente
        var files = await new RcloneSource(rc, null).ListFilesAsync(root, new ListContext(), null, default);
        Assert.Equal(["app/main.js"], files.Select(f => f.Path));
    }

    [Fact]
    public void Summarize_KeepsMessagesShort()
    {
        var err = string.Join("\n", Enumerable.Range(0, 50).Select(i => $"2026/12/24 11:52:{i:00} ERROR : cartella{i}: error listing: dial tcp: no such host"));
        var s = RcloneRunner.Summarize(err);
        Assert.Contains("+47 altri errori", s);
        Assert.True(s.Length < 800);
    }
}
