using System.Net;
using System.Net.Http.Headers;
using JDriveCompare.Core.Auth;
using JDriveCompare.Core.Hashing;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Net;

namespace JDriveCompare.Core.Sources;

/// <summary>Base comune per i drive letti via API REST (OneDrive, Google Drive).</summary>
public abstract class HttpDriveSourceBase : IFileSource, ISeekableSource
{
    public async Task<Stream> OpenSeekableAsync(string root, FileEntry file, CancellationToken ct) =>
        await RangeStream.OpenAsync(file.Size, (from, to, c) => SendAsync(() =>
        {
            var q = new HttpRequestMessage(HttpMethod.Get, DownloadUrl(file));
            q.Headers.Range = new RangeHeaderValue(from, to);
            return q;
        }, c, HttpCompletionOption.ResponseHeadersRead), ct);

    protected readonly HttpClient Http;
    protected readonly IAccessTokenProvider Tokens;

    protected HttpDriveSourceBase(HttpClient http, IAccessTokenProvider tokens)
    {
        Http = http;
        Tokens = tokens;
    }

    /// <summary>Gestione connessioni condivisa (attesa del ritorno della rete).</summary>
    public ConnectionManager? Net { get; set; }

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public bool IsRemote => true;
    public string DisplayPath(string root) => $"{DisplayName}:/{PathUtil.Normalize(root)}";

    public abstract Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(string path, CancellationToken ct);
    public abstract Task<List<FileEntry>> ListFilesAsync(string root, ListContext ctx, IProgress<string>? progress, CancellationToken ct);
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
            catch (HttpRequestException ex) { throw new NetworkException($"{DisplayName}: rete non disponibile ({ex.Message}).", ex); }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new NetworkException($"{DisplayName}: la richiesta è scaduta.", ex); }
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
                async Task<string> One(CancellationToken c)
                {
                    long mine = 0;
                    try
                    {
                        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, DownloadUrl(f)), c,
                            HttpCompletionOption.ResponseHeadersRead);
                        await using var s = await resp.Content.ReadAsStreamAsync(c);
                        return await HashUtil.ComputeAsync(s, hashType, n =>
                        {
                            mine += n;
                            long d = Interlocked.Add(ref done, n);
                            progress?.Report(new HashProgress(Volatile.Read(ref nDone), files.Count, d, totalBytes, f.Path));
                        }, c);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    {
                        Interlocked.Add(ref done, -mine); // il file verrà riletto da capo
                        throw new NetworkException(ex.Message, ex);
                    }
                }
                // se cade la rete aspetto che torni e rileggo il file; gli altri hash già calcolati restano
                var h = Net != null ? await Net.RunAsync(One, "la verifica hash", null, ct) : await One(ct);
                lock (lockObj) res[f] = h;
                Interlocked.Increment(ref nDone);
            }
            catch (DriveApiException) { /* file non leggibile: resta senza hash */ }
            catch (NetworkException) { /* rete assente troppo a lungo: questo file resta senza hash */ }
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
