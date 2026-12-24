using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JDriveCompare.Core.Auth;

public interface IAccessTokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken ct);
    Task InvalidateAsync();
}

/// <summary>Archivio sicuro chiave/valore (SecureStorage su Android).</summary>
public interface ISecretStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    void Remove(string key);
}

/// <summary>Apre il browser di sistema e ritorna l'URL di ritorno (con code e state).</summary>
public interface IBrowserAuthenticator
{
    Task<Uri> AuthenticateAsync(Uri authorizeUrl, Uri redirectUri, CancellationToken ct);
}

public sealed record OAuthProvider(
    string Name,
    string AuthorizeEndpoint,
    string TokenEndpoint,
    string Scopes,
    string? ExtraAuthorizeParams = null)
{
    public static OAuthProvider Microsoft(string tenant = "consumers") => new(
        "OneDrive",
        $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize",
        $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token",
        "Files.Read User.Read offline_access",
        "prompt=select_account");

    public static OAuthProvider Google() => new(
        "Google Drive",
        "https://accounts.google.com/o/oauth2/v2/auth",
        "https://oauth2.googleapis.com/token",
        "https://www.googleapis.com/auth/drive.readonly openid email",
        "access_type=offline&prompt=consent");

    public const string MicrosoftRedirect = "jdrivecompare://auth";

    /// <summary>Redirect per un client OAuth Google di tipo iOS: schema = client ID rovesciato.</summary>
    public static string GoogleRedirect(string clientId)
    {
        var id = clientId.Trim();
        const string suffix = ".apps.googleusercontent.com";
        if (id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) id = id[..^suffix.Length];
        return $"com.googleusercontent.apps.{id}:/oauth2redirect";
    }
}

public sealed class TokenSet
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    [JsonPropertyName("id_token")] public string? IdToken { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? Account { get; set; }
}

/// <summary>Accesso OAuth 2.0 con PKCE per client pubblici (senza client secret).</summary>
public sealed class OAuthAccount : IAccessTokenProvider
{
    private readonly HttpClient _http;
    private readonly ISecretStore _store;
    private readonly IBrowserAuthenticator? _browser;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TokenSet? _tokens;

    public OAuthAccount(string key, OAuthProvider provider, Func<string?> clientId, Func<string> redirect,
        HttpClient http, ISecretStore store, IBrowserAuthenticator? browser)
    {
        Key = key;
        Provider = provider;
        _clientId = clientId;
        _redirect = redirect;
        _http = http;
        _store = store;
        _browser = browser;
    }

    private readonly Func<string?> _clientId;
    private readonly Func<string> _redirect;
    public string Key { get; }
    public OAuthProvider Provider { get; set; }
    public string? ClientId => _clientId();
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId);
    public string? AccountName => _tokens?.Account;
    public string? LastError { get; private set; }
    /// <summary>Controllo prima dell'accesso (es. client ID diverso da quello compilato nell'APK). Ritorna un messaggio o null.</summary>
    public Func<string?>? PreSignInCheck { get; set; }

    public async Task<bool> IsSignedInAsync()
    {
        await LoadAsync();
        return _tokens?.RefreshToken != null || (_tokens != null && _tokens.ExpiresAt > DateTimeOffset.UtcNow);
    }

    private async Task LoadAsync()
    {
        if (_tokens != null) return;
        var json = await _store.GetAsync("tok_" + Key);
        if (json != null)
            try { _tokens = JsonSerializer.Deserialize<TokenSet>(json); } catch (JsonException) { }
    }

    private Task SaveAsync() => _store.SetAsync("tok_" + Key, JsonSerializer.Serialize(_tokens));

    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public string BuildAuthorizeUrl(string state, string challenge) =>
        $"{Provider.AuthorizeEndpoint}?client_id={Uri.EscapeDataString(ClientId!)}" +
        $"&response_type=code&redirect_uri={Uri.EscapeDataString(_redirect())}" +
        $"&scope={Uri.EscapeDataString(Provider.Scopes)}&state={state}" +
        $"&code_challenge={challenge}&code_challenge_method=S256" +
        (Provider.ExtraAuthorizeParams != null ? "&" + Provider.ExtraAuthorizeParams : "");

    public async Task SignInAsync(CancellationToken ct)
    {
        if (!IsConfigured) throw new InvalidOperationException($"{Provider.Name}: inserisci prima il client ID nelle Impostazioni.");
        if (_browser == null) throw new InvalidOperationException("Accesso non disponibile su questa piattaforma.");
        if (PreSignInCheck?.Invoke() is { } problem) throw new InvalidOperationException(problem);
        LastError = null;
        var (verifier, challenge) = CreatePkce();
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var back = await _browser.AuthenticateAsync(new Uri(BuildAuthorizeUrl(state, challenge)), new Uri(_redirect()), ct);
        var q = ParseQuery(back);
        if (q.TryGetValue("error", out var err))
            throw new InvalidOperationException($"{Provider.Name}: accesso negato ({err} {q.GetValueOrDefault("error_description")}).");
        if (q.GetValueOrDefault("state") != state) throw new InvalidOperationException("Risposta di accesso non valida (state).");
        var code = q.GetValueOrDefault("code") ?? throw new InvalidOperationException("Codice di accesso mancante.");
        await TokenRequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = _redirect(),
            ["code_verifier"] = verifier,
        }, ct);
    }

    internal static Dictionary<string, string> ParseQuery(Uri u)
    {
        var res = new Dictionary<string, string>();
        var q = u.Query.TrimStart('?');
        if (q.Length == 0 && u.Fragment.Length > 1) q = u.Fragment[1..];
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            res[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return res;
    }

    private async Task TokenRequestAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = ClientId!;
        using var resp = await _http.PostAsync(Provider.TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (body.Contains("invalid_grant", StringComparison.Ordinal) && form.GetValueOrDefault("grant_type") == "refresh_token")
            {
                _tokens = null;
                _store.Remove("tok_" + Key);
                LastError = $"{Provider.Name}: l'accesso è scaduto o è stato revocato. Rifai l'accesso dalle Impostazioni.";
                throw new InvalidOperationException(LastError);
            }
            LastError = $"{Provider.Name}: errore token {(int)resp.StatusCode}: {body}";
            throw new InvalidOperationException(LastError);
        }
        var t = JsonSerializer.Deserialize<TokenSet>(body)!;
        t.RefreshToken ??= _tokens?.RefreshToken;
        t.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, t.ExpiresIn - 120));
        t.Account = AccountFromIdToken(t.IdToken) ?? _tokens?.Account;
        _tokens = t;
        await SaveAsync();
    }

    internal static string? AccountFromIdToken(string? idToken)
    {
        if (string.IsNullOrEmpty(idToken)) return null;
        var parts = idToken.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var p = parts[1].Replace('-', '+').Replace('_', '/');
            p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(p));
            foreach (var k in new[] { "email", "preferred_username", "name" })
                if (doc.RootElement.TryGetProperty(k, out var v)) return v.GetString();
        }
        catch (Exception) { }
        return null;
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadAsync();
            if (_tokens == null) throw new InvalidOperationException($"{Provider.Name}: accedi prima dalle Impostazioni.");
            if (_tokens.ExpiresAt > DateTimeOffset.UtcNow) return _tokens.AccessToken;
            if (_tokens.RefreshToken == null) throw new InvalidOperationException($"{Provider.Name}: accesso scaduto, accedi di nuovo.");
            await TokenRequestAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = _tokens.RefreshToken,
                ["scope"] = Provider.Scopes,
            }, ct);
            return _tokens.AccessToken;
        }
        finally { _lock.Release(); }
    }

    public Task InvalidateAsync()
    {
        if (_tokens != null) _tokens.ExpiresAt = DateTimeOffset.MinValue;
        return Task.CompletedTask;
    }

    public void SetAccountName(string? name)
    {
        if (_tokens != null && !string.IsNullOrEmpty(name)) { _tokens.Account = name; _ = SaveAsync(); }
    }

    public Task SignOutAsync()
    {
        _tokens = null;
        _store.Remove("tok_" + Key);
        return Task.CompletedTask;
    }
}
