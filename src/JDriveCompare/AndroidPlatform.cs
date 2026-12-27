using Android.Content;
using JDriveCompare.Core;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Sources;
using JDriveCompare.Core.Update;
using JDriveCompare.UI.Services;
using AndroidUri = Android.Net.Uri;

namespace JDriveCompare.App;

/// <summary>Android: OneDrive e Google Drive letti tramite le API ufficiali (niente rclone).</summary>
public sealed class AndroidPlatform : IPlatform
{
    private readonly SettingsStore _settings;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly List<CloudAccount> _accounts;
    private readonly OAuthAccount _ms;

    public AndroidPlatform(SettingsStore settings, JDriveCompare.Core.Net.ConnectionManager net)
    {
        _settings = settings;
        var store = new SecureSecretStore();
        var browser = new MauiBrowserAuthenticator();
        _ms = new OAuthAccount("onedrive", OAuthProvider.Microsoft(settings.Current.MicrosoftTenant),
            () => _settings.Current.MicrosoftClientId, () => OAuthProvider.MicrosoftRedirect, _http, store, browser);
        var google = new OAuthAccount("gdrive", OAuthProvider.Google(),
            () => _settings.Current.GoogleClientId, () => OAuthProvider.GoogleRedirect(_settings.Current.GoogleClientId ?? ""),
            _http, store, browser);
        google.PreSignInCheck = () =>
        {
            var built = typeof(AndroidPlatform).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .OfType<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GoogleClientIdPrefix")?.Value;
            var current = (_settings.Current.GoogleClientId ?? "").Trim().Replace(".apps.googleusercontent.com", "", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(built) || built == "unset")
                return "Questa versione dell'app non è compilata con un client ID Google: l'accesso non potrebbe tornare all'app. Serve un APK aggiornato.";
            return built.Equals(current, StringComparison.OrdinalIgnoreCase) ? null
                : $"Il client ID Google inserito è diverso da quello compilato nell'app ({built}…). Correggilo nelle Impostazioni.";
        };
        _accounts =
        [
            new CloudAccount("onedrive", "OneDrive", "cloud", _ms, new OneDriveGraphSource(_http, _ms) { Net = net, StateFile = Path.Combine(DataDir, "elenchi", "onedrive.gz") }),
            new CloudAccount("gdrive", "Google Drive", "add_to_drive", google, new GoogleDriveSource(_http, google) { Net = net }),
        ];
        _updates = new UpdateClient(_http, UpdateClient.DefaultUrls);
    }

    public string Name => "Android";
    public bool UsesRclone => false;
    public string AppVersion => AppInfo.Current.VersionString;
    public int AppBuild => int.TryParse(AppInfo.Current.BuildString, out var b) ? b : 0;
    public string DataDir => FileSystem.AppDataDirectory;
    public IReadOnlyList<CloudAccount> Accounts => _accounts;
    private readonly UpdateClient _updates;
    public IUpdateChecker? Updates => _updates;

    public void SettingsChanged() => _ms.Provider = OAuthProvider.Microsoft(_settings.Current.MicrosoftTenant);

    public async Task<IReadOnlyList<SourceOption>> GetSourcesAsync(CancellationToken ct)
    {
        var res = new List<SourceOption>();
        foreach (var a in _accounts)
            if (await a.Auth.IsSignedInAsync())
                res.Add(new SourceOption(a.Source, a.Auth.AccountName is { } n ? $"{a.Name} ({n})" : a.Name, a.Icon,
                    a.Key == "onedrive" ? "OneDrive: hash QuickXor, nessun download per elencare." : "Google Drive: hash MD5."));
        return res;
    }

    public Task<string> RcloneStatusAsync(CancellationToken ct) => Task.FromResult("Non usato su Android");

    public async Task<string> SaveFileAsync(string fileName, byte[] content, string mime)
    {
        var dir = Path.Combine(FileSystem.CacheDirectory, "exports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        await File.WriteAllBytesAsync(path, content);
        await MainThread.InvokeOnMainThreadAsync(() => Share.Default.RequestAsync(new ShareFileRequest
        {
            Title = fileName,
            File = new ShareFile(path, mime),
        }));
        return $"{fileName} pronto: scegli dove inviarlo o salvarlo.";
    }

    public Task OpenUrlAsync(string url) =>
        MainThread.InvokeOnMainThreadAsync(() => Browser.Default.OpenAsync(url, BrowserLaunchMode.SystemPreferred));

    public async Task InstallUpdateAsync(UpdateManifest manifest, IProgress<double> progress, CancellationToken ct)
    {
        var ctx = Platform.AppContext;
        if (OperatingSystem.IsAndroidVersionAtLeast(26) && !ctx.PackageManager!.CanRequestPackageInstalls())
        {
            var settings = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
                AndroidUri.Parse("package:" + ctx.PackageName));
            settings.AddFlags(ActivityFlags.NewTask);
            ctx.StartActivity(settings);
            throw new InvalidOperationException("Consenti «Installa app sconosciute» per JDriveCompare, poi premi di nuovo Scarica e installa.");
        }
        var apk = await _updates.DownloadAsync(manifest, Path.Combine(FileSystem.CacheDirectory, "updates"), progress, ct);
        var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(ctx, ctx.PackageName + ".fileprovider", new Java.IO.File(apk));
        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
        ctx.StartActivity(intent);
    }
}

internal sealed class SecureSecretStore : ISecretStore
{
    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync(key);
    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);
    public void Remove(string key) => SecureStorage.Default.Remove(key);
}

internal sealed class MauiBrowserAuthenticator : IBrowserAuthenticator
{
    public async Task<Uri> AuthenticateAsync(Uri authorizeUrl, Uri redirectUri, CancellationToken ct)
    {
        var result = await MainThread.InvokeOnMainThreadAsync(() =>
            WebAuthenticator.Default.AuthenticateAsync(new WebAuthenticatorOptions { Url = authorizeUrl, CallbackUrl = redirectUri }));
        var query = string.Join("&", result.Properties.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"{redirectUri.Scheme}://callback?{query}");
    }
}
