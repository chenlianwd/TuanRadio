using System.Net;
using System.Text;

namespace AIRadio.Core.Tests.Android;

// 可编排的联网替身：按「主机 + 路径」前缀登记应答（后登记的优先），并记下每一个请求和它的取消令牌。
// 没登记的地址一律回 404。
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly List<(string Prefix, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond)> _routes = [];
    private readonly List<HttpRequestMessage> _requests = [];
    private readonly List<CancellationToken> _tokens = [];

    public IReadOnlyList<HttpRequestMessage> Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    public IReadOnlyList<CancellationToken> Tokens
    {
        get { lock (_requests) return _tokens.ToArray(); }
    }

    public void On(string urlPrefix, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        lock (_routes)
            _routes.Add((urlPrefix, respond));
    }

    public void On(string urlPrefix, Func<HttpRequestMessage, HttpResponseMessage> respond)
        => On(urlPrefix, (request, _) => Task.FromResult(respond(request)));

    // 等到至少 count 个请求到达；5 秒内没等到就报错，免得用例悄悄挂住
    public async Task WaitUntilRequestsAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Requests.Count < count)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Only {Requests.Count} of {count} requests arrived.");
            await Task.Delay(10);
        }
    }

    public static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Text(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };

    public static HttpResponseMessage Bytes(params byte[] bytes)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    public static HttpResponseMessage Status(HttpStatusCode status)
        => new(status) { Content = new StringContent("{}") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? respond = null;
        lock (_requests)
        {
            _requests.Add(request);
            _tokens.Add(cancellationToken);
        }
        var url = request.RequestUri!.AbsoluteUri;
        lock (_routes)
            respond = _routes.LastOrDefault(route => url.StartsWith(route.Prefix, StringComparison.OrdinalIgnoreCase)).Respond;
        return respond?.Invoke(request, cancellationToken)
               ?? Task.FromResult(Status(HttpStatusCode.NotFound));
    }
}
