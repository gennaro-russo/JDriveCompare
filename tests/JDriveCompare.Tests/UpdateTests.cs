using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using JDriveCompare.Core.Update;
using Xunit;

namespace JDriveCompare.Tests;

public class UpdateTests
{
    private static readonly byte[] Apk = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static string Manifest(int build, string? sha = null) => JsonSerializer.Serialize(new
    {
        version = "1.0." + build, build, notes = "n", apkUrl = "https://x/app.apk", sha256 = sha ?? Sha(Apk), size = Apk.Length,
    });

    private static UpdateClient Client(Func<HttpRequestMessage, HttpResponseMessage> f, params string[] urls) =>
        new(new HttpClient(new StubHandler(r => Task.FromResult(f(r)))), urls.Length > 0 ? urls : ["https://a/latest.json", "https://b/latest.json"]);

    [Fact]
    public async Task NotFoundEverywhere_SaysNotPublished()
    {
        var r = await Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound)).CheckAsync(1, default);
        Assert.Equal(UpdateCheckStatus.NotPublished, r.Status);
        Assert.Contains("Nessun aggiornamento pubblicato", r.Message);
    }

    [Fact]
    public async Task BrokenJson_IsInvalid()
    {
        var r = await Client(_ => StubHandler.Json("{non json")).CheckAsync(1, default);
        Assert.Equal(UpdateCheckStatus.InvalidManifest, r.Status);
    }

    [Fact]
    public async Task SameVersion_UpToDate()
    {
        var r = await Client(_ => StubHandler.Json(Manifest(3))).CheckAsync(3, default);
        Assert.Equal(UpdateCheckStatus.UpToDate, r.Status);
    }

    [Fact]
    public async Task FirstUrlFails_FallsBackToSecond()
    {
        var r = await Client(req => req.RequestUri!.Host == "a"
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : StubHandler.Json(Manifest(5))).CheckAsync(3, default);
        Assert.Equal(UpdateCheckStatus.Available, r.Status);
        Assert.Equal(5, r.Manifest!.Build);
    }

    [Fact]
    public async Task NetworkDown_SaysNetwork()
    {
        var r = await Client(_ => throw new HttpRequestException("down")).CheckAsync(1, default);
        Assert.Equal(UpdateCheckStatus.NetworkError, r.Status);
    }

    [Fact]
    public async Task Download_VerifiesAndReuses()
    {
        int calls = 0;
        var c = Client(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Apk) }; });
        var m = JsonSerializer.Deserialize<UpdateManifest>(Manifest(7))!;
        var dir = Path.Combine(Path.GetTempPath(), "upd" + Guid.NewGuid());
        var p1 = await c.DownloadAsync(m, dir, null, default);
        var p2 = await c.DownloadAsync(m, dir, null, default);
        Assert.Equal(p1, p2);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(p1 + ".part"));
    }

    [Fact]
    public async Task Download_CorruptFile_Throws()
    {
        var c = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        var m = JsonSerializer.Deserialize<UpdateManifest>(Manifest(7))!;
        var dir = Path.Combine(Path.GetTempPath(), "upd" + Guid.NewGuid());
        var ex = await Assert.ThrowsAsync<UpdateException>(() => c.DownloadAsync(m, dir, null, default));
        Assert.Contains("corrotto", ex.Message);
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task Download_Interrupted_Throws()
    {
        var c = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FailingStream()) });
        var m = JsonSerializer.Deserialize<UpdateManifest>(Manifest(7))!;
        var dir = Path.Combine(Path.GetTempPath(), "upd" + Guid.NewGuid());
        await Assert.ThrowsAnyAsync<Exception>(() => c.DownloadAsync(m, dir, null, default));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task Download_Cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var c = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Apk) });
        var m = JsonSerializer.Deserialize<UpdateManifest>(Manifest(7))!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            c.DownloadAsync(m, Path.Combine(Path.GetTempPath(), "upd" + Guid.NewGuid()), null, cts.Token));
    }

    [Fact]
    [Trait("Category", "Rete")]
    public async Task RealGitHub_ManifestReachableOrNotPublished()
    {
        if (Environment.GetEnvironmentVariable("JDC_RETE") != "1") return;
        var r = await new UpdateClient(new HttpClient(), UpdateClient.DefaultUrls).CheckAsync(0, default);
        Assert.True(r.Status is UpdateCheckStatus.Available or UpdateCheckStatus.NotPublished, r.Message);
    }

    private sealed class FailingStream : Stream
    {
        private int _n;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_n++ > 2) throw new HttpRequestException("connessione interrotta");
            return Math.Min(count, 1000);
        }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
