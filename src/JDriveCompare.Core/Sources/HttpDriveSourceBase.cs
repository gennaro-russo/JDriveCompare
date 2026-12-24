using System.Net;
using System.Net.Http.Headers;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;

namespace JDriveCompare.Core.Sources;

/// <summary>Base comune per i drive letti via API REST (OneDrive, Google Drive).</summary>
public abstract class HttpDriveSourceBase : IFileSource
{
    protected readonly HttpClient Http;
    protected readonly IAccessTokenProvider Tokens;

    protected HttpDriveSourceBase(HttpClient http, IAccessTokenProvider tokens)
    {
        Http = http;
        Tokens = tokens;
    }

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public bool IsRemote => true;
    public string DisplayPath(string root) => $"{DisplayName}:/{PathUtil.Normalize(root)}";

    public abstract Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct);
    public abstract Task<List<FileEntry>> ListFilesAsync(string root, IProgress<string>? progress, CancellationToken ct);
    protected abstract string DownloadUrl(FileEntry f);

    protected async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, CancellationToken ct,
        HttpCompletionOption opt = HttpCompletionOption.ResponseContentRead)
    {
        bool retried401 = false;
        for (int attempt = 0; ; attempt++)
        {
            using var req = make();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Tokens.GetAccessTokenAsync(ct));
            HttpResponseMessage resp;
            try { resp = await Http.SendAsync(req, opt, ct); }
            catch (HttpRequestException) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct);
                continue;
            }
            if (resp.IsSuccessStatusCode) return resp;

            var code = (int)resp.StatusCode;
            if ((code == 429 || code >= 500) && attempt < 5)
            {
                var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                resp.Dispose();
                await Task.Delay(wait, ct);
                continue;
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized && !retried401)
            {
                retried401 = true;
                resp.Dispose();
                await Tokens.InvalidateAsync();
                continue;
            }
            var body = await resp.Content.ReadAsStringAsync(ct);
            resp.Dispose();
            throw new DriveApiException(code, Explain(code, body));
        }
    }

    protected virtual string Explain(int code, string body) => code switch
    {
        401 => $"{DisplayName}: accesso scaduto o negato. Rifai l'accesso dalle Impostazioni.",
        403 => $"{DisplayName}: permesso negato (controlla gli ambiti concessi all'app). {Short(body)}",
        404 => $"{DisplayName}: cartella o file non trovato.",
        _ => $"{DisplayName}: errore {code}. {Short(body)}",
    };

    protected static string Short(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public async Task<Dictionary<FileEntry, string>> ComputeHashesAsync(string root, IReadOnlyList<FileEntry> files,
        string hashType, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var res = new Dictionary<FileEntry, string>(ReferenceEqualityComparer.Instance);
        long totalBytes = files.Sum(f => f.Size), done = 0;
        int nDone = 0;
        var gate = new SemaphoreSlim(3);
        var lockObj = new object();
        var tasks = files.Select(async f =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, DownloadUrl(f)), ct,
                    HttpCompletionOption.ResponseHeadersRead);
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                var h = await HashUtil.ComputeAsync(s, hashType, n =>
                {
                    long d = Interlocked.Add(ref done, n);
                    progress?.Report(new HashProgress(Volatile.Read(ref nDone), files.Count, d, totalBytes, f.Path));
                }, ct);
                lock (lockObj) res[f] = h;
                Interlocked.Increment(ref nDone);
            }
            catch (DriveApiException) { /* file non leggibile: resta senza hash */ }
            catch (HttpRequestException) { /* rete interrotta su questo file: resta senza hash */ }
            catch (IOException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { /* timeout del singolo file */ }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);
        return res;
    }

    public async Task<Stream?> OpenReadAsync(string root, FileEntry file, CancellationToken ct)
    {
        var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, DownloadUrl(file)), ct);
        return await resp.Content.ReadAsStreamAsync(ct);
    }
}

public sealed class DriveApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
