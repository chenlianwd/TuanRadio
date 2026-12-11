using System.Net;
using System.Text;
using System.Text.Json;
using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Tests;

internal sealed class FixedNativeRuntime : INativeRuntime
{
    private readonly int[] _intSequence;
    private int _intIndex;

    public FixedNativeRuntime(long fixedUnixMs, params int[] intSequence)
    {
        UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(fixedUnixMs);
        _intSequence = intSequence.Length > 0 ? intSequence : [0];
    }

    public DateTimeOffset UtcNow { get; }

    public void FillRandomBytes(Span<byte> destination)
        => destination.Fill(0xAA);

    public int NextInt(int maxExclusive)
    {
        var value = _intSequence[_intIndex % _intSequence.Length];
        _intIndex += 1;
        return Math.Abs(value) % maxExclusive;
    }
}

internal sealed class RecordingHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
    public List<RecordedHttpRequest> Recorded { get; } = new();

    public RecordingHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content != null
            ? await request.Content.ReadAsStringAsync(cancellationToken)
            : null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
            headers[header.Key] = string.Join(", ", header.Value);
        if (request.Content != null)
        {
            foreach (var header in request.Content.Headers)
                headers[header.Key] = string.Join(", ", header.Value);
        }

        var index = Recorded.Count;
        Recorded.Add(new RecordedHttpRequest(
            request.Method.Method,
            request.RequestUri?.ToString() ?? string.Empty,
            headers,
            body));

        return _responder(request, index);
    }

    public static HttpResponseMessage JsonResponse(
        string json,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        params (string Key, string Value)[] headers)
    {
        var msg = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        foreach (var (key, value) in headers)
            msg.Headers.TryAddWithoutValidation(key, value);
        return msg;
    }
}

internal sealed record RecordedHttpRequest(
    string Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string? Body);

internal static class FixtureLoader
{
    public static JsonDocument Load(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "NativeProviders", "Fixtures", fileName);
        var json = File.ReadAllText(path, Encoding.UTF8);
        return JsonDocument.Parse(json);
    }
}
