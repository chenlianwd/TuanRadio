using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using AIRadio.Desktop.Services.Music;
using AndroidX.Media3.DataSource;
using AndroidUri = global::Android.Net.Uri;

namespace AIRadio.Android.Platform;

/// <summary>电台、播客和私有曲库的实际媒体请求按源校验，包括重定向和 HLS 子请求。</summary>
internal sealed class AndroidCheckedMediaDataSource(HttpClient client, Func<System.Uri, bool>? allowedOrigin)
    : Java.Lang.Object, IDataSource
{
    private const int MaxRedirects = 5;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(15);
    private static readonly IDictionary<string, IList<string>> EmptyHeaders = new Dictionary<string, IList<string>>();
    private readonly List<ITransferListener> _listeners = [];
    private HttpResponseMessage? _response;
    private IDictionary<string, IList<string>> _responseHeaders = EmptyHeaders;
    private Stream? _stream;
    private AndroidUri? _uri;
    private long _remaining;
    private DataSpec? _startedRequest;

    public AndroidUri? Uri => _uri;

    public IDictionary<string, IList<string>> ResponseHeaders => Volatile.Read(ref _responseHeaders);

    // Media3 IcyHeaders.parse 等上游代码要求 Map<String, List<String>> 且按小写键查询：
    // .NET 的 string[] 跨 JNI 会被编组为 java.lang.String[] 导致 ClassCastException，
    // 在 Open() 时一次性快照为 JavaList<string> 映射到真正的 java.util.List，既避免重复 JNI 分配，也杜绝 Close() 后访问已释放响应。
    private static Dictionary<string, IList<string>> SnapshotResponseHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            var key = name.ToLowerInvariant();
            if (headers.TryGetValue(key, out var existing))
            {
                foreach (var value in values)
                    existing.Add(value);
            }
            else
            {
                headers[key] = new global::Android.Runtime.JavaList<string>(values);
            }
        }
        return headers;
    }

    public void AddTransferListener(ITransferListener? listener)
    {
        if (listener != null && !_listeners.Contains(listener))
            _listeners.Add(listener);
    }

    public long Open(DataSpec? dataSpec)
    {
        if (dataSpec is null)
            throw new Java.IO.IOException("Missing media request.");
        foreach (var listener in _listeners)
            listener.OnTransferInitializing(this, dataSpec, true);
        try
        {
            using var deadline = new CancellationTokenSource(IoTimeout);
            var position = dataSpec.Position;
            var length = dataSpec.Length;
            var current = new System.Uri(dataSpec.Uri?.ToString() ?? string.Empty, UriKind.Absolute);
            for (var redirects = 0; ; redirects++)
            {
                if (current.Scheme != System.Uri.UriSchemeHttps || !string.IsNullOrEmpty(current.UserInfo))
                    throw new IOException("Media request requires an HTTPS destination without credentials.");
                if (allowedOrigin != null && !allowedOrigin(current))
                    throw new IOException("Private media request outside the configured origin.");

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (dataSpec.HttpRequestHeaders?.Contains("Icy-MetaData") == true)
                    request.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
                if (position > 0 || length > 0)
                    request.Headers.Range = new RangeHeaderValue(position, length > 0 ? checked(position + length - 1) : null);

                _response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .GetAwaiter().GetResult();
                if ((int)_response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                    break;

                if (redirects == MaxRedirects || _response.Headers.Location is not { } location)
                    throw new IOException("Media redirect could not be followed.");
                current = new System.Uri(current, location);
                _response.Dispose();
                _response = null;
            }

            _uri = AndroidUri.Parse(current.AbsoluteUri);
            Volatile.Write(ref _responseHeaders, SnapshotResponseHeaders(_response));
            var contentRange = _response.Content.Headers.ContentRange;
            if (_response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && contentRange?.Length == position)
            {
                _remaining = 0;
                TransferStarted(dataSpec);
                return 0;
            }

            _response.EnsureSuccessStatusCode();
            _stream = _response.Content.ReadAsStreamAsync(deadline.Token).GetAwaiter().GetResult();
            var skip = _response.StatusCode == HttpStatusCode.OK ? position : 0;
            var contentLength = _response.Content.Headers.ContentLength;
            _remaining = length >= 0 ? length : contentLength is { } size ? Math.Max(0, size - skip) : -1;
            TransferStarted(dataSpec);
            SkipBytes(skip, deadline.Token);
            return _remaining;
        }
        catch (Exception)
        {
            Close();
            throw new Java.IO.IOException("Unable to open the media stream.");
        }
    }

    private void SkipBytes(long skip, CancellationToken cancellationToken)
    {
        if (skip <= 0)
            return;

        var buffer = new byte[16 * 1024];
        while (skip > 0)
        {
            var read = _stream!.ReadAsync(buffer.AsMemory(0, (int)Math.Min(skip, buffer.Length)), cancellationToken)
                .AsTask().GetAwaiter().GetResult();
            if (read == 0)
                throw new EndOfStreamException();
            BytesTransferred(read);
            skip -= read;
        }
    }

    public int Read(byte[]? buffer, int offset, int length)
    {
        if (buffer is null)
            throw new Java.IO.IOException("Missing media buffer.");
        if (length == 0)
            return 0;
        if (_remaining == 0 || _stream is null)
            return -1;

        try
        {
            using var deadline = new CancellationTokenSource(IoTimeout);
            var count = _remaining < 0 ? length : (int)Math.Min(length, _remaining);
            var read = _stream.ReadAsync(buffer.AsMemory(offset, count), deadline.Token).AsTask().GetAwaiter().GetResult();
            if (read == 0)
                return -1;
            if (_remaining > 0)
                _remaining -= read;
            BytesTransferred(read);
            return read;
        }
        catch (Exception)
        {
            throw new Java.IO.IOException("Unable to read the media stream.");
        }
    }

    public void Close()
    {
        Volatile.Write(ref _responseHeaders, EmptyHeaders);
        _response?.Dispose();
        _response = null;
        _stream = null;
        _uri?.Dispose();
        _uri = null;
        if (_startedRequest is { } request)
        {
            _startedRequest = null;
            foreach (var listener in _listeners)
                listener.OnTransferEnd(this, request, true);
        }
    }

    private void TransferStarted(DataSpec request)
    {
        _startedRequest = request;
        foreach (var listener in _listeners)
            listener.OnTransferStart(this, request, true);
    }

    private void BytesTransferred(int count)
    {
        foreach (var listener in _listeners)
            listener.OnBytesTransferred(this, _startedRequest, true, count);
    }

    internal sealed class Factory(HttpClient client, Func<System.Uri, bool>? allowedOrigin = null)
        : Java.Lang.Object, IDataSourceFactory
    {
        public IDataSource CreateDataSource() => new AndroidCheckedMediaDataSource(client, allowedOrigin);
    }

    internal static HttpClient CreateClient(bool allowPrivateNetwork) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = async (context, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
            if (addresses.Length == 0 || addresses.Any(address => allowPrivateNetwork
                    ? MediaUriPolicy.IsHighRiskSystemAddress(address) : MediaUriPolicy.IsForbiddenAddress(address)))
                throw new HttpRequestException("Media destination rejected by the network policy.");

            // 用同一批已校验地址建立连接，避免 HTTP 栈再次解析主机名。
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    });
}
