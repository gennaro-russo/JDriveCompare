using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JDriveCompare.Core.Update;
using Xunit;

namespace JDriveCompare.Tests;

public class FileUpdateTests
{
    private readonly string _app = Directory.CreateTempSubdirectory("jdc-app").FullName;
    private readonly string _stage = Path.Combine(Path.GetTempPath(), "jdc-st-" + Guid.NewGuid());
    private readonly Dictionary<string, byte[]> _blobs = new();
    private readonly List<string> _downloads = [];
    private string _manifest = "";

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    private void Publish(int build, params (string P, string C)[] files)
    {
        foreach (var (_, c) in files)
        {
            var d = Encoding.UTF8.GetBytes(c); var ms = new MemoryStream();
            using (var g = new GZipStream(ms, CompressionMode.Compress)) g.Write(d);
            _blobs[Sha(d)] = ms.ToArray();
        }
        _manifest = JsonSerializer.Serialize(new { version = "9.0", build, notes = "n", files = files.Select(f =>
            new { path = f.P, sha256 = Sha(Encoding.UTF8.GetBytes(f.C)), size = Encoding.UTF8.GetByteCount(f.C) }) });
    }
    private FileUpdateClient Client() => new(new HttpClient(new StubHandler(r =>
    {
        var n = Path.GetFileName(r.RequestUri!.AbsolutePath);
        if (n == FileUpdateClient.ManifestName) return Task.FromResult(StubHandler.Json(_manifest));
        _downloads.Add(n);
        return Task.FromResult(_blobs.TryGetValue(n[..^3], out var b)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(b) } : new HttpResponseMessage(HttpStatusCode.NotFound));
    })), ["https://x/u/"]);
    private void Old(string p, string c) { var f = Path.Combine(_app, p); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, c); }
    private string Read(string p) => File.ReadAllText(Path.Combine(_app, p));

    [Fact]
    public async Task DownloadsOnlyChangedFiles_AndCleansUp()
    {
        Old("app.exe", "v1"); Old("rclone.exe", "uguale"); Old("wwwroot/a.css", "css1");
        Publish(6, ("app.exe", "v2"), ("rclone.exe", "uguale"), ("wwwroot/a.css", "css2"), ("nuovo/x.dll", "x"));
        var c = Client();
        Assert.Equal(UpdateCheckStatus.UpToDate, (await c.CheckAsync(6, default)).Status);
        Assert.Equal(UpdateCheckStatus.Available, (await c.CheckAsync(5, default)).Status);
        using (var inUse = new FileStream(Path.Combine(_app, "app.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            Assert.Equal(3, await c.InstallAsync(6, _app, _stage, null, default));
        Assert.Equal(3, _downloads.Count);
        Assert.Equal(("v2", "css2", "x", "uguale"), (Read("app.exe"), Read("wwwroot/a.css"), Read("nuovo/x.dll"), Read("rclone.exe")));
        FileUpdateClient.CleanUp(_app);
        Assert.False(Directory.Exists(Path.Combine(_app, FileUpdateClient.OldFolder)));
    }

    [Fact]
    public async Task CorruptOrMissingDownload_LeavesAppUntouched()
    {
        Old("a.dll", "v1"); Old("b.dll", "v1");
        Publish(6, ("a.dll", "v2"), ("b.dll", "v3"));
        _blobs[Sha("v3"u8.ToArray())] = _blobs[Sha("v2"u8.ToArray())];
        var c = Client(); await c.CheckAsync(5, default);
        await Assert.ThrowsAsync<UpdateException>(() => c.InstallAsync(6, _app, _stage, null, default));
        _blobs.Remove(Sha("v3"u8.ToArray()));
        await Assert.ThrowsAsync<UpdateException>(() => c.InstallAsync(6, _app, _stage, null, default));
        Assert.Equal(("v1", "v1"), (Read("a.dll"), Read("b.dll")));
    }

    [Fact]
    public async Task SwapFailure_RollsBack()
    {
        Old("a.dll", "v1"); Directory.CreateDirectory(Path.Combine(_app, "b.dll")); // una cartella al posto del file: la copia fallisce
        Publish(6, ("a.dll", "v2"), ("b.dll", "v2"));
        var c = Client(); await c.CheckAsync(5, default);
        var ex = await Assert.ThrowsAsync<UpdateException>(() => c.InstallAsync(6, _app, _stage, null, default));
        Assert.Contains("rimasta com'era", ex.Message);
        Assert.Equal("v1", Read("a.dll"));
    }

    [Theory]
    [InlineData("../fuori.exe")] [InlineData("C:/x.exe")] [InlineData("/etc/x")] [InlineData("a\\..\\x")]
    public async Task UnsafePaths_AreRejected(string p)
    {
        Publish(6, (p, "x"));
        Assert.Equal(UpdateCheckStatus.InvalidManifest, (await Client().CheckAsync(5, default)).Status);
    }
}
