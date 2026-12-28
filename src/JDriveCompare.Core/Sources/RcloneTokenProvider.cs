using System.Text.Json;
using JDriveCompare.Core.Auth;

namespace JDriveCompare.Core.Sources;

/// <summary>
/// Usa l'accesso a OneDrive già configurato in rclone per chiedere a Microsoft solo le modifiche.
/// Il token resta in memoria: non viene salvato, scritto nei registri né mandato ad altri.
/// </summary>
public sealed class RcloneTokenProvider(RcloneRunner rc, string remote, bool wholePersonalDrive = true) : IAccessTokenProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _expires > DateTimeOffset.UtcNow.AddMinutes(2)) return _token;
            (_token, _expires) = Parse(await rc.RunAsync(["config", "dump"], ct), remote, wholePersonalDrive);
            if (_expires <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                // un comando qualsiasi fa rinnovare l'accesso a rclone
                await rc.RunAsync(["about", remote + ":", "--json"], ct);
                (_token, _expires) = Parse(await rc.RunAsync(["config", "dump"], ct), remote, wholePersonalDrive);
            }
            return _token;
        }
        finally { _gate.Release(); }
    }

    public Task InvalidateAsync() { _token = null; return Task.CompletedTask; }

    internal static (string, DateTimeOffset) Parse(string dump, string remote, bool strict = true)
    {
        try
        {
            using var doc = JsonDocument.Parse(dump);
            var r = doc.RootElement.GetProperty(remote);
            if (strict && r.TryGetProperty("root_folder_id", out var rf) && !string.IsNullOrEmpty(rf.GetString())) throw new NotSupportedException();
            if (strict && r.TryGetProperty("drive_type", out var dt) && dt.GetString() != "personal") throw new NotSupportedException();
            using var t = JsonDocument.Parse(r.GetProperty("token").GetString()!);
            return (t.RootElement.GetProperty("access_token").GetString()!, t.RootElement.GetProperty("expiry").GetDateTimeOffset());
        }
        // mai riportare il contenuto: contiene l'accesso
        catch (Exception) { throw new InvalidOperationException("aggiornamento veloce non disponibile per questo collegamento"); }
    }
}
