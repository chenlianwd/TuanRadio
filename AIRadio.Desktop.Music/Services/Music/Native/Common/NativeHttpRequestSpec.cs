using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;

namespace AIRadio.NativeProviders.Common;

/// <summary>
/// Outbound HTTP request specification built by native provider clients.
/// Separating spec construction from <see cref="HttpClient"/> dispatch enables exact
/// request-level differential parity testing against Node proxies.
/// </summary>
public sealed class NativeHttpRequestSpec
{
    public HttpMethod Method { get; init; } = HttpMethod.Get;
    public string Url { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public string? Body { get; init; }
    public string? ContentType { get; init; }

    public HttpRequestMessage ToHttpRequestMessage()
    {
        var message = new HttpRequestMessage(Method, Url);
        foreach (var (name, value) in Headers)
        {
            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;
            message.Headers.TryAddWithoutValidation(name, value);
        }

        if (Body != null)
        {
            var mediaType = ContentType ?? "application/x-www-form-urlencoded";
            message.Content = new StringContent(Body, Encoding.UTF8, mediaType);
        }

        return message;
    }

    /// <summary>
    /// Encodes a component matching JavaScript <c>encodeURIComponent</c> (UTF-8, uppercase hex).
    /// </summary>
    public static string EncodeUriComponent(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (IsJsUriUnescaped(b))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(HexUpper[b >> 4]);
                sb.Append(HexUpper[b & 0x0F]);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Encodes a form field matching WHATWG <c>URLSearchParams</c> (application/x-www-form-urlencoded).
    /// </summary>
    public static string EncodeFormComponent(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b == (byte)' ')
            {
                sb.Append('+');
            }
            else if (IsFormUnescaped(b))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(HexUpper[b >> 4]);
                sb.Append(HexUpper[b & 0x0F]);
            }
        }
        return sb.ToString();
    }

    private const string HexUpper = "0123456789ABCDEF";

    private static bool IsJsUriUnescaped(byte b)
        => (b is >= (byte)'A' and <= (byte)'Z')
           || (b is >= (byte)'a' and <= (byte)'z')
           || (b is >= (byte)'0' and <= (byte)'9')
           || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'!' or (byte)'~' or (byte)'*' or (byte)'\'' or (byte)'(' or (byte)')';

    private static bool IsFormUnescaped(byte b)
        => (b is >= (byte)'A' and <= (byte)'Z')
           || (b is >= (byte)'a' and <= (byte)'z')
           || (b is >= (byte)'0' and <= (byte)'9')
           || b is (byte)'*' or (byte)'-' or (byte)'.' or (byte)'_';
}
