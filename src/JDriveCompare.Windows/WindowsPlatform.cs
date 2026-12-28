using System.Diagnostics;
using System.IO;
using System.Reflection;
using JDriveCompare.Core;
using JDriveCompare.Core.Sources;
using JDriveCompare.Core.Update;
using JDriveCompare.UI.Services;

namespace JDriveCompare.Windows;

/// <summary>Windows: le sorgenti sono i remote di rclone più le cartelle locali.</summary>
public sealed class WindowsPlatform : IPlatform
{
    private readonly SettingsStore _settings;
    private RcloneRunner _rc;

    private readonly JDriveCompare.Core.Net.ConnectionManager _net;

    public WindowsPlatform(SettingsStore settings, string dataDir, JDriveCompare.Core.Net.ConnectionManager net)
    {
        _settings = settings;
        _net = net;
        DataDir = dataDir;
        _rc = CreateRunner();
    }

    public string Name => "Windows";
    public bool UsesRclone => true;
    public string AppVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
    public int AppBuild { get; } = Assembly.GetExecutingAssembly().GetName().Version?.Revision ?? 0;
    public string DataDir { get; }
    public IReadOnlyList<CloudAccount> Accounts => [];
    private readonly FileUpdateClient _updates = new(new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(20) }, FileUpdateClient.DefaultBaseUrls);
    public IUpdateChecker? Updates => _updates;
    /// <summary>Impostato dalla finestra: impedisce il riavvio durante un'analisi.</summary>
    public Func<bool> IsBusy { get; set; } = () => false;

    private RcloneRunner CreateRunner()
    {
        var path = _settings.Current.RclonePath;
        if (string.IsNullOrWhiteSpace(path) || path == "rclone")
        {
            // rclone.exe accanto all'app ha la precedenza sul PATH
            var local = Path.Combine(AppContext.BaseDirectory, "rclone.exe");
            path = File.Exists(local) ? local : "rclone";
        }
        return new RcloneRunner(path, _settings.Current.RcloneConfig, _net);
    }

    public void SettingsChanged() => _rc = CreateRunner();

    public async Task<IReadOnlyList<SourceOption>> GetSourcesAsync(CancellationToken ct)
    {
        var remotes = await _rc.ListRemotesAsync(ct);
        var graph = remotes.ToDictionary(r => r.Name, IncrementalFor);
        var res = remotes.Select(r => new SourceOption(new RcloneSource(_rc, r.Name, r.Type) { Incremental = graph[r.Name], Previews = (IPreviewSource?)graph[r.Name] ?? GooglePreviews(r) },
                $"{r.Name}  ({r.Description})",
                r.Type switch { "drive" => "add_to_drive", "onedrive" => "cloud", _ => "cloud_circle" },
                r.Type == "drive" ? "Google Drive: hash MD5." : r.Type == "onedrive" ? "OneDrive: hash QuickXor." : null))
            .ToList();
        res.Add(new SourceOption(new RcloneSource(_rc, null) { LocalTrash = MoveToRecycleBin }, "Cartella del PC", "computer",
            "Una cartella sul disco, ad esempio un'esportazione di Google Takeout estratta."));
        foreach (var o in res.Where(o => o.IsOneDrive || o.IsGoogleDrive || !o.Source.IsRemote).ToList())
            res.Add(new SourceOption(new TakeoutZipSource(o.Source, _net), $"Zip di Takeout su {(o.IsOneDrive ? "OneDrive" : o.IsGoogleDrive ? "Google Drive" : "questo PC")}", "folder_zip",
                "Foto e video dentro gli archivi takeout-….zip, letti senza estrarli."));
        res.AddRange(await Task.Run(FindPhones, ct));
        return res;
    }

    private readonly System.Net.Http.HttpClient _graph = new() { Timeout = TimeSpan.FromMinutes(5) };

    private OneDriveGraphSource? IncrementalFor(RcloneRemote r) => r.Type != "onedrive" ? null
        : new OneDriveGraphSource(_graph, new RcloneTokenProvider(_rc, r.Name))
        {
            Net = _net,
            CanMove = true,
            StateFile = Path.Combine(DataDir, "elenchi", "onedrive-" + string.Concat(r.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_')) + ".gz"),
        };

    private IPreviewSource? GooglePreviews(RcloneRemote r) => r.Type != "drive" ? null
        : new GoogleDriveSource(_graph, new RcloneTokenProvider(_rc, r.Name, wholePersonalDrive: false)) { Net = _net };

    private static void MoveToRecycleBin(string path) => Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

    public async Task<(Location Location, string? Note)> ResolveAsync(Location l, IReadOnlyList<SourceOption> sources, CancellationToken ct)
    {
        if (l.Source.IsRemote) return (l, null);
        if (l.Source is TakeoutZipSource zs)
        {
            // zip in una cartella sincronizzata: si leggono dal cloud, senza riempire il disco
            var (li, note) = await ResolveAsync(new Location(zs.Inner, l.Root), sources, ct);
            return li.Source.IsRemote && sources.FirstOrDefault(s => s.Id == TakeoutZipSource.Prefix + li.Source.Id) is { } zo ? (new Location(zo.Source, li.Root), note) : (l, null);
        }
        var path = Path.GetFullPath(l.Root);
        var root = new[] { "OneDrive", "OneDriveConsumer" }.Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(r => !string.IsNullOrEmpty(r) && PathUtil.RelativeTo(path, r) != null);
        if (root == null || sources.FirstOrDefault(s => s.IsOneDrive) is not { } od) return (l, null);
        // è davvero lo stesso account? le cartelle principali devono corrispondere
        var local = Directory.EnumerateDirectories(root).Select(d => Path.GetFileName(d)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cloud = (await od.Source.ListFoldersAsync("", ct)).Select(f => f.Name).ToList();
        if (cloud.Count == 0 || cloud.Count(local.Contains) < cloud.Count * 0.6) return (l, null);
        var rel = PathUtil.RelativeTo(path, root)!;
        return (new Location(od.Source, rel), $"«{l.Root}» è sincronizzata con OneDrive: l'analisi usa direttamente la cartella nel cloud, che contiene gli stessi file.");
    }

    private static List<SourceOption> FindPhones()
    {
        var res = new List<SourceOption>();
        List<MtpPhone> phones;
        try { phones = MtpPhone.Find(); }
        catch (Exception) { return res; } // servizio dispositivi portatili non disponibile
        foreach (var p in phones)
        {
            string? dcim = null;
            try { dcim = p.FindDcim(); } catch (Exception) { }
            res.Add(new SourceOption(new PhoneUsbSource(p), $"{p.Name}  (USB)", "smartphone",
                dcim != null ? "Letto dal cavo in sola lettura: tienilo sbloccato durante l'analisi." : PhoneUsbSource.NotReady,
                dcim ?? ""));
        }
        return res;
    }

    public Task<string> RcloneStatusAsync(CancellationToken ct) => _rc.VersionAsync(ct)
        .ContinueWith(t => t.IsFaulted ? throw t.Exception!.InnerException! : $"{t.Result} — percorso: {_rc.Exe}", ct);

    public async Task<string> SaveFileAsync(string fileName, byte[] content, string mime)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JDriveCompare");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        await File.WriteAllBytesAsync(path, content);
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        return $"Salvato in {path}";
    }

    public Task OpenUrlAsync(string url)
    {
        if (url.StartsWith("mostra:"))
        {
            // mostra il file in Esplora risorse, senza mai eseguirlo
            var path = url["mostra:".Length..];
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.Arguments = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\"";
            Process.Start(psi);
        }
        else if (url == "rclone:config")
        {
            // apre una console con la configurazione guidata di rclone
            var cfg = string.IsNullOrWhiteSpace(_settings.Current.RcloneConfig) ? "" : $" --config \"{_settings.Current.RcloneConfig}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"\"{_rc.Exe}\" config{cfg}\"") { UseShellExecute = true });
        }
        else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    public async Task InstallUpdateAsync(UpdateManifest manifest, IProgress<double> progress, CancellationToken ct)
    {
        const string busy = "C'è un'analisi in corso: aspetta che finisca, poi installa l'aggiornamento.";
        if (IsBusy()) throw new UpdateException(busy);
        var staging = Path.Combine(DataDir, "aggiornamento", manifest.Build.ToString());
        await Task.Run(() => _updates.InstallAsync(manifest.Build, AppContext.BaseDirectory, staging, progress, ct), ct);
        if (IsBusy()) throw new UpdateException("Aggiornamento installato: si attiva al prossimo avvio dell'app.");
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        System.Windows.Application.Current.Dispatcher.Invoke(System.Windows.Application.Current.Shutdown);
    }
}
