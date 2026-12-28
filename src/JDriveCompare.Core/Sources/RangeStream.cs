using System.Net;
using JDriveCompare.Core.Net;

namespace JDriveCompare.Core.Sources;

/// <summary>Sorgente che apre un file potendo saltare in un punto qualsiasi, senza scaricarlo tutto.</summary>
public interface ISeekableSource
{
    Task<Stream> OpenSeekableAsync(string root, Models.FileEntry file, CancellationToken ct);
}

/// <summary>
/// File remoto letto a pezzi. La fine, dove uno zip tiene l'indice, resta in memoria; il resto scorre in un'unica richiesta
/// finché si legge di seguito, e riprende da dove era se cade la linea.
/// </summary>
internal sealed class RangeStream : Stream
{
    internal const int TailSize = 4 << 20;
    private const int SkipAhead = 1 << 20;
    private readonly Func<long, long?, CancellationToken, Task<HttpResponseMessage>> _get;
    private readonly byte[] _tail;
    private readonly long _tailAt;
    private HttpResponseMessage? _resp;
    private Stream? _body;
    private long _bodyAt, _pos;
    internal TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(2);

    private RangeStream(Func<long, long?, CancellationToken, Task<HttpResponseMessage>> get, long length, byte[] tail)
    { _get = get; Length = length; _tail = tail; _tailAt = length - tail.Length; }

    /// <param name="get">Chiede i byte da «inizio» a «fine» compresi (null = fino in fondo).</param>
    public static async Task<RangeStream> OpenAsync(long size, Func<long, long?, CancellationToken, Task<HttpResponseMessage>> get, CancellationToken ct)
    {
        if (size <= 0) throw new InvalidOperationException("il file è vuoto");
        var from = Math.Max(0, size - TailSize);
        using var r = await get(from, size - 1, ct);
        Check(r, from);
        try { return new RangeStream(get, size, await r.Content.ReadAsByteArrayAsync(ct)); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { throw new NetworkException(ex.Message, ex); }
    }

    private static void Check(HttpResponseMessage r, long from)
    {
        if (r.StatusCode != HttpStatusCode.PartialContent && from > 0) throw new InvalidOperationException("il drive non permette di leggere il file a pezzi");
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }
    public override long Position { get => _pos; set => _pos = value; }
    public override long Seek(long o, SeekOrigin w) => _pos = w switch { SeekOrigin.Begin => o, SeekOrigin.Current => _pos + o, _ => Length + o };

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_pos >= Length || buffer.Length == 0) return 0;
        if (_pos >= _tailAt)
        {
            int n = (int)Math.Min(buffer.Length, Length - _pos);
            _tail.AsSpan((int)(_pos - _tailAt), n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        for (int tries = 0; ; tries++)
            try
            {
                if (_pos < _bufAt || _pos >= _bufAt + _bufLen) Fill();
                int n = (int)Math.Min(Math.Min(buffer.Length, _bufAt + _bufLen - _pos), _tailAt - _pos);
                _buf.AsSpan((int)(_pos - _bufAt), n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                Drop();
                if (tries >= 4) throw new NetworkException(ex.Message, ex);
                Thread.Sleep(Pause * (tries + 1));
            }
    }

    // chi legge uno zip torna spesso indietro di pochi byte: si tiene l'ultimo pezzo, per non rifare la richiesta
    private const int Keep = 64 << 10;
    private readonly byte[] _buf = new byte[256 << 10];
    private long _bufAt;
    private int _bufLen;

    private void Fill()
    {
        Go();
        int keep = _bufAt + _bufLen == _pos ? Math.Min(Keep, _bufLen) : 0;
        if (keep > 0) Buffer.BlockCopy(_buf, _bufLen - keep, _buf, 0, keep);
        (_bufAt, _bufLen) = (_pos - keep, keep);
        int n = _body!.Read(_buf, keep, _buf.Length - keep);
        if (n == 0) throw new IOException("collegamento chiuso prima della fine");
        _bufLen += n;
        _bodyAt += n;
    }

    private void Go()
    {
        if (_body != null && _pos >= _bodyAt && _pos - _bodyAt <= SkipAhead)
        {
            var junk = new byte[81920];
            while (_bodyAt < _pos)
            {
                int n = _body.Read(junk, 0, (int)Math.Min(junk.Length, _pos - _bodyAt));
                if (n == 0) throw new IOException("collegamento chiuso prima della fine");
                _bodyAt += n;
            }
            return;
        }
        Drop();
        _resp = _get(_pos, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(_resp, _pos);
        _body = _resp.Content.ReadAsStream();
        _bodyAt = _pos;
    }

    private void Drop() { _body?.Dispose(); _resp?.Dispose(); (_body, _resp) = (null, null); }
    protected override void Dispose(bool d) { if (d) Drop(); base.Dispose(d); }
    public override void Flush() { }
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
