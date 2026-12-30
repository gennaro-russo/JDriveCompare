using System.Text;
using JDriveCompare.Core;
using JDriveCompare.Core.Analysis;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;
using JDriveCompare.Core.Update;
using JDriveCompare.UI.Services;

// Anteprima dell'interfaccia con dati finti, per le schermate con Playwright.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), "jdc-preview", "impostazioni.json"));
if (Environment.GetEnvironmentVariable("PREVIEW_THEME") is { } th) settings.Current.Theme = th;
var platform = new PreviewPlatform(Environment.GetEnvironmentVariable("PREVIEW_PLATFORM") ?? "windows");
var net = new JDriveCompare.Core.Net.ConnectionManager(new JDriveCompare.Core.Net.DnsNetworkProbe());
var state = new AppState(settings, net, platform);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(state);
builder.Services.AddSingleton<IPlatform>(platform);
var app = builder.Build();
app.UseStaticFiles();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<JDriveCompare.Preview.Components.App>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(JDriveCompare.UI.Routes).Assembly);

// risultato di esempio
var mode = Environment.GetEnvironmentVariable("PREVIEW_RESULT") ?? "cerca";
var srcs = await platform.GetSourcesAsync(default);
var o = new AnalysisOptions { MediaOnly = true };
if (mode == "doppioni") await state.StartAsync(JobKind.Doppioni, new Location(srcs[1].Source, ""), null, o);
else if (mode == "confronta") await state.StartAsync(JobKind.Confronta, new Location(srcs[0].Source, "Foto"), new Location(srcs[1].Source, "Immagini"), o);
else
{
    await state.StartAsync(JobKind.Cerca, new Location(srcs[0].Source, "Foto"), new Location(srcs[1].Source, ""), new AnalysisOptions { Verify = true });
    if (Environment.GetEnvironmentVariable("PREVIEW_CONFIRM") != "1") await state.VerifyAsync();
}
if (Environment.GetEnvironmentVariable("PREVIEW_KEEPJOB") != "1" && state.Phase == JobPhase.Done) state.Reset();
app.Run();

sealed class PreviewPlatform(string kind) : IPlatform
{
    private readonly List<SourceOption> _sources = Build();

    private static List<SourceOption> Build()
    {
        var t = new DateTimeOffset(2024, 6, 2, 9, 30, 0, TimeSpan.Zero);
        var g = new MemSource("gdrive", "Google Drive", "md5");
        var od = new MemSource("onedrive", "OneDrive", "quickxor");
        var rnd = new Random(4);
        for (int i = 0; i < 60; i++)
        {
            var data = new byte[rnd.Next(200_000, 9_000_000) / 1000];
            rnd.NextBytes(data);
            var name = i % 7 == 0 ? $"VID_2024{i:0000}.mp4" : $"IMG_2024{i:0000}.jpg";
            long fake = data.Length * 1000L;
            g.Add($"Foto/2024/{name}", data, fake, t.AddHours(i));
            if (i % 5 == 1) continue;                                   // mancanti
            if (i % 9 == 2) { od.Add($"Immagini/Rullino/2024_{i}.jpg", data, fake, t.AddHours(i)); continue; } // rinominati
            var d2 = i % 11 == 3 ? data.Select((b, k) => k == 0 ? (byte)(b ^ 1) : b).ToArray() : data;
            od.Add($"Immagini/Rullino/{name}", d2, fake, t.AddHours(i).AddSeconds(5));
            if (i % 4 == 0) od.Add($"Takeout/Google Foto/Foto del 2024/{name}", data, fake, t.AddHours(i));
        }
        for (int i = 0; i < 6; i++) g.Add($"Foto/2023/IMG_202305{i + 10}_101010.jpg", new byte[3000 + i * 7], 3_000_000 + i * 7000, t.AddYears(-1).AddDays(i));
        for (int i = 0; i < 3; i++) od.Add($"SkyDrive camera roll/2023/05/IMG_202305{i + 10}_101010.jpg", new byte[900 + i], 900_000 + i * 1000, t.AddYears(-1).AddDays(i));
        for (int i = 0; i < 12; i++) g.Add($"Foto/MiaApp/dati/r{i}.json", new byte[40 + i], 4000 + i, t);
        g.Add("Foto/MiaApp/foto/IMG_1.jpg", new byte[333], 333000, t);
        od.Add("Immagini/WhatsApp Images/IMG-20230304-WA0001.jpg", new byte[77], 77000, t);
        od.Add("Foto/Battesimo Cristina/IMG_20220911_111111.jpg", new byte[78], 78000, t);
        var zs = new MemoryStream();
        using (var za = new System.IO.Compression.ZipArchive(zs, System.IO.Compression.ZipArchiveMode.Create, true))
            for (int i = 0; i < 40; i++)
            {
                var d = new byte[20000 + i * 10]; rnd.NextBytes(d);
                using (var e = za.CreateEntry($"Takeout/Google Foto/Foto del {2023 + i % 2}/IMG_{2023 + i % 2}{i % 5 + 1:00}{i % 27 + 1:00}_101010.jpg").Open()) e.Write(d);
                if (i % 5 != 2 || i == 7) od.Add($"Immagini/Rullino/z{i}.jpg", d, d.Length, t);
            }
        od.Add("Backup/takeout-20240701T000000Z-001.zip", zs.ToArray(), zs.Length, t);
        od.Add("Video/VID_1.mp4", new byte[1234567], 1234567, t);
        return
        [
            new SourceOption(g, "gdrive  (Google Drive)", "add_to_drive", "Google Drive: hash MD5."),
            new SourceOption(od, "onedrive  (OneDrive)", "cloud", "OneDrive: hash QuickXor."),
            new SourceOption(new TakeoutZipSource(od), "Zip di Takeout su OneDrive", "folder_zip", "Foto e video dentro gli archivi takeout-….zip, letti senza estrarli."),
            new SourceOption(new PhoneUsbSource(new DemoPhone()), "OPPO  (USB)", "smartphone", "Letto dal cavo in sola lettura: tienilo sbloccato durante l'analisi.", "Memoria interna/DCIM"),
        ];
    }

    public string Name => kind == "android" ? "Android" : "Windows";
    public bool UsesRclone => kind != "android";
    public string AppVersion => "1.0.0";
    public int AppBuild => 1;
    public string DataDir => Path.GetTempPath();
    public IReadOnlyList<CloudAccount> Accounts { get; } = kind == "android"
        ? [new CloudAccount("onedrive", "OneDrive", "cloud", null!, null!), new CloudAccount("gdrive", "Google Drive", "add_to_drive", null!, null!)]
        : [];
    public IUpdateChecker? Updates => null;
    public Task<IReadOnlyList<SourceOption>> GetSourcesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SourceOption>>(_sources);
    public Task<string> SaveFileAsync(string fileName, byte[] content, string mime) => Task.FromResult($"Salvato in Documenti\\JDriveCompare\\{fileName}");
    public Task OpenUrlAsync(string url) { Console.WriteLine("APERTO " + url); return Task.CompletedTask; }
    public Task InstallUpdateAsync(UpdateManifest manifest, IProgress<double> progress, CancellationToken ct) => Task.CompletedTask;
    public Task<string> RcloneStatusAsync(CancellationToken ct) => Task.FromResult("rclone v1.71.2 — percorso: C:\\rclone\\rclone.exe");
    public void SettingsChanged() { }
}

sealed class MemSource(string id, string name, string hash) : IFileSource, IFileDeleter, IFileFetcher, IFileStore, IFileMover, IWriteAccess, IPreviewSource, ILinkSource, IQuotaSource, ISeekableSource
{
    public Task<Stream> OpenSeekableAsync(string root, FileEntry f, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream(_f[f.Id!].D));
    public Task<string?> LinkAsync(string root, FileEntry f, bool folder, CancellationToken ct) => id == "gdrive" ? Task.FromResult<string?>("https://example.com/" + folder) : throw new DriveApiException(404, "x");
    public async Task<DriveQuota?> QuotaAsync(CancellationToken ct) { await Task.Delay(200, ct); return id == "gdrive" ? new(107374182400, 14000000000, 1750000000, 900000000, 91600000000) : new(1099511627776, 610000000000, 489511627776, 3000000000, null); }
    private bool _ro = id == "gdrive";
    public async Task<bool> IsReadOnlyAsync(CancellationToken ct) { await Task.Delay(100, ct); return _ro; }
    public async Task GrantWriteAsync(CancellationToken ct) { await Task.Delay(700, ct); _ro = false; }
    public bool CanDelete => true; public bool IsPermanent => false; public string TrashNote => $"I file vanno nel Cestino di {name}.";
    public Task DeleteAsync(string root, IReadOnlyList<FileEntry> files, IProgress<HashProgress>? p, Action<FileEntry> ok, CancellationToken ct) { foreach (var f in files) _f.Remove(PathUtil.Combine(root, f.Path)); return Task.CompletedTask; }
    // i dati finti sono più corti della dimensione mostrata: si scrive un file sparso
    public Task DownloadAsync(string root, FileEntry f, string local, CancellationToken ct) => throw new InvalidOperationException("anteprima: copia finta non disponibile");
    public bool CanStore => true;
    public Task UploadAsync(string l, string p, CancellationToken ct) { var d = File.ReadAllBytes(l); lock (_f) _f[p] = (d, d.Length, DateTimeOffset.Now); return Task.CompletedTask; }
    public Task<FileEntry?> StatAsync(string p, CancellationToken ct) { lock (_f) { if (!_f.TryGetValue(p, out var v)) return Task.FromResult<FileEntry?>(null); var e = new FileEntry { Path = p, Size = v.Size }; e.Hashes[hash] = H(v.D, hash); return Task.FromResult<FileEntry?>(e); } }
    public Task<long?> FreeSpaceAsync(CancellationToken ct) => Task.FromResult<long?>(null);
    public bool CanMove => true;
    public async Task MoveAsync(IReadOnlyList<MoveOp> moves, Action<MoveOp, string?> done, CancellationToken ct)
    { foreach (var m in moves) { await Task.Delay(20, ct); var v = _f[m.File.Path]; _f.Remove(m.File.Path); _f[m.To] = v; done(m, null); } }
    public async Task<FilePreview?> PreviewAsync(string root, FileEntry f, CancellationToken ct)
    {
        await Task.Delay(300, ct);
        var hue = f.Size % 360;
        var svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='400' height='300'><rect width='400' height='300' fill='hsl({hue},45%,70%)'/><circle cx='310' cy='70' r='34' fill='#fff6c8'/><path d='M0 300 L130 130 L220 230 L290 160 L400 300Z' fill='hsl({hue},35%,40%)'/></svg>";
        return new FilePreview(Encoding.UTF8.GetBytes(svg), "image/svg+xml") { Width = id == "gdrive" ? 4000 : 1600, Height = id == "gdrive" ? 3000 : 1200, Url = "https://example.com" };
    }

    private readonly Dictionary<string, (byte[] D, long Size, DateTimeOffset M)> _f = new();
    public void Add(string p, byte[] d, long size, DateTimeOffset m) => _f[p] = (d, size, m);
    public string Id => id;
    public string DisplayName => name;
    public bool IsRemote => true;
    public string DisplayPath(string root) => $"{id}:{root}";
    public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FolderEntry>>(_f.Keys.Select(k => PathUtil.RelativeTo(k, path)).Where(r => r != null && r.Contains('/'))
            .Select(r => r!.Split('/')[0]).Distinct().Select(n => new FolderEntry(PathUtil.Combine(path, n), n)).ToList());
    public Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report($"{name}: letti {_f.Count} elementi.");
        var l = new List<FileEntry>();
        foreach (var (p, v) in _f)
            if (PathUtil.RelativeTo(p, root) is { Length: > 0 } rel)
            {
                var e = new FileEntry { Path = rel, Size = v.Size, ModTime = v.M, Id = p };
                e.Hashes[hash] = H(v.D, hash);
                l.Add(e);
            }
        return Task.FromResult(l);
    }
    private static string H(byte[] d, string t) { using var h = HashUtil.Create(t); return HashUtil.ToHex(h.ComputeHash(d)); }
    public async Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files, string t, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var r = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance);
        foreach (var f in files) { r[f] = H(_f[f.Id!].D, t); }
        await Task.Delay(10, ct);
        return r;
    }
    public Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct) => Task.FromResult<Stream?>(null);
}

sealed class DemoPhone : IPhoneConnector, IPhoneSession
{
    public string DeviceId => "demo"; public string Name => "OPPO";
    public IPhoneSession Connect(bool write = false) => this;
    private readonly List<string> _f = ["VID_1.mp4", "VID_2.mp4"];
    public bool Exists(string p) => _f.Contains(Path.GetFileName(p));
    public void Delete(PhoneFile f) => _f.Remove(f.Id);
    public IEnumerable<string> Folders(string p) => p switch { "" => ["Memoria interna"], "Memoria interna" => ["DCIM"], "Memoria interna/DCIM" => ["Camera"], _ => [] };
    public IEnumerable<PhoneFile> Files(string p) => p.EndsWith("Camera") ? [.. _f.Select(n => new PhoneFile(p + "/" + n, 1234567, new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.Zero), n))] : [];
    public Stream Open(PhoneFile f) => new MemoryStream(new byte[f.Size]);
    public void Dispose() { }
}
