using JDriveCompare.Core;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Sources;
using JDriveCompare.Core.Update;

namespace JDriveCompare.UI.Services;

/// <summary>Una sorgente selezionabile nell'interfaccia.</summary>
public sealed record SourceOption(IFileSource Source, string Label, string Icon, string? Hint = null, string DefaultPath = "")
{
    public bool IsPhone => Source is PhoneUsbSource;
    public bool IsOneDrive => Source.Id == "onedrive" || Source is RcloneSource { RemoteType: "onedrive" };
    public string Id => Source.Id;
}

/// <summary>Account cloud gestito dall'app (solo Android: su Windows si usa rclone).</summary>
public sealed record CloudAccount(string Key, string Name, string Icon, OAuthAccount Auth, IFileSource Source);

/// <summary>Servizi che cambiano tra Windows e Android.</summary>
public interface IPlatform
{
    string Name { get; }               // "Windows" o "Android"
    bool UsesRclone { get; }
    string AppVersion { get; }
    int AppBuild { get; }
    string DataDir { get; }

    IReadOnlyList<CloudAccount> Accounts { get; }

    /// <summary>Sorgenti disponibili ora (remote rclone o account collegati).</summary>
    Task<IReadOnlyList<SourceOption>> GetSourcesAsync(CancellationToken ct);

    /// <summary>Salva (Windows) o condivide (Android) un file. Ritorna una descrizione di dove è finito.</summary>
    Task<string> SaveFileAsync(string fileName, byte[] content, string mime);

    Task OpenUrlAsync(string url);

    /// <summary>Solo Android: controllo e installazione aggiornamenti.</summary>
    UpdateClient? Updates { get; }
    Task InstallUpdateAsync(UpdateManifest manifest, IProgress<double> progress, CancellationToken ct);

    /// <summary>Solo Windows: informazioni su rclone ("rclone v1.71" o errore).</summary>
    Task<string> RcloneStatusAsync(CancellationToken ct);

    /// <summary>Riapplica le impostazioni (client ID, percorso rclone) dopo un salvataggio.</summary>
    void SettingsChanged();
}

public static class Links
{
    public const string Guide = "https://gennaro-russo.github.io/JDriveCompare/";
    public const string Privacy = "https://gennaro-russo.github.io/JDriveCompare/privacy.html";
}
