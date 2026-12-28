using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Threading;
using LibVLCSharp.Shared;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

// Progressive media only. VLC sees bytes, not a remote URL it could redirect or reopen independently.
internal sealed class PluginMediaInput : MediaInput
{
    private static readonly HttpClient PublicMedia = MediaUriPolicy.CreateClient(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _buffer = new byte[65536];
    private HttpResponseMessage? _response;
    private Stream? _stream;
    private long _position;
    private long? _length;

    private readonly Uri _source;
    private readonly Func<Uri, bool> _allowed;
    private readonly HttpClient _client;

    internal PluginMediaInput(Uri source, Func<Uri, bool> allowed, HttpClient? client = null)
    {
        _source = source;
        _allowed = allowed;
        _client = client ?? PublicMedia;
        CanSeek = true;
    }
    internal void Cancel() => _stop.Cancel();

    public override bool Open(out ulong size)
    {
        size = ulong.MaxValue;
        try
        {
            OpenRange(0);
            if (_length is long length) size = (ulong)length;
            return true;
        }
        catch (Exception) { Close(); return false; }
    }

    private void OpenRange(long offset)
    {
        Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var uri = _source;
        for (var hop = 0; hop <= 5; hop++)
        {
            if (!_allowed(uri)) throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            _response = _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .GetAwaiter().GetResult();
            if ((int)_response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                uri = new Uri(uri, _response.Headers.Location ?? throw new InvalidDataException());
                Close();
                continue;
            }
            var headers = _response.Content.Headers;
            if (_response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && headers.ContentRange?.Length == offset)
            {
                _length = offset;
                _position = offset;
                Close();
                return;
            }
            if (_response.StatusCode == HttpStatusCode.PartialContent && headers.ContentRange?.From == offset)
            {
                _length = headers.ContentRange.Length ?? _length;
                _position = offset;
                _stream = _response.Content.ReadAsStreamAsync(timeout.Token).GetAwaiter().GetResult();
                return;
            }
            if (_response.StatusCode == HttpStatusCode.OK && (offset == 0 || offset <= 8L * 1024 * 1024))
            {
                _length = headers.ContentLength ?? _length;
                _stream = _response.Content.ReadAsStreamAsync(timeout.Token).GetAwaiter().GetResult();
                if (offset > 0)
                    SkipBytes(offset, timeout.Token);
                _position = offset;
                return;
            }
            throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }

    private void SkipBytes(long remaining, CancellationToken token)
    {
        while (remaining > 0)
        {
            var read = _stream!.ReadAsync(_buffer.AsMemory(0, (int)Math.Min(remaining, _buffer.Length)), token)
                .AsTask().GetAwaiter().GetResult();
            if (read == 0)
                throw new EndOfStreamException();
            remaining -= read;
        }
    }

    public override int Read(IntPtr buf, uint len)
    {
        try
        {
            if (_position == _length) return 0;
            if (_stream == null) return -1;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var count = _stream.ReadAsync(_buffer.AsMemory(0, (int)Math.Min(len, _buffer.Length)), timeout.Token)
                .AsTask().GetAwaiter().GetResult();
            if (count > 0) Marshal.Copy(_buffer, 0, buf, count);
            _position += count;
            return count;
        }
        catch (Exception) { return -1; }
    }

    public override bool Seek(ulong offset)
    {
        if (offset > long.MaxValue || (long)offset > _length) return false;
        if ((long)offset == _position && _stream != null) return true;
        if ((long)offset == _length) { Close(); _position = (long)offset; return true; }
        try { OpenRange((long)offset); return true; }
        catch (Exception) { Close(); return false; }
    }

    public override void Close()
    {
        _response?.Dispose();
        _response = null;
        _stream = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
