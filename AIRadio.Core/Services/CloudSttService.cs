using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

public sealed class CloudSttService(HttpClient httpClient)
{
    public const string ZhipuBaseUrl = "https://open.bigmodel.cn/api/paas/v4";
    public const string ZhipuModel = "glm-asr-2512";
    public const int MaximumRecordingSeconds = 30;

    public static HttpClient CreateHttpClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(45),
        MaxResponseContentBufferSize = 512 * 1024
    };

    public static bool TryGetEndpoint(string baseUrl, out Uri? endpoint)
    {
        endpoint = null;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(address.UserInfo) ||
            !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            return false;

        var path = address.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/audio/transcriptions", StringComparison.Ordinal))
            path += "/audio/transcriptions";
        endpoint = new UriBuilder(address) { Path = path }.Uri;
        return true;
    }

    public async Task<string> TranscribeAsync(
        Uri endpoint, string model, string apiKey, string wavFilePath, CancellationToken cancellationToken)
    {
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent(model), "model");
        if (endpoint.Host == "open.bigmodel.cn" && model == ZhipuModel)
            body.Add(new StringContent("false"), "stream");

        var file = new StreamContent(File.OpenRead(wavFilePath));
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        body.Add(file, "file", "recording.wav");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(null, null, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("The transcription response did not contain text.");
        return text.GetString()!.Trim();
    }

    public static string FormatFailure(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
            => AppLanguage.T("转写服务拒绝了凭据，请检查 API Key 和模型权限。",
                "The transcription service rejected the credentials. Check the API key and model permissions."),
        HttpRequestException { StatusCode: HttpStatusCode.PaymentRequired }
            => AppLanguage.T("转写服务余额或额度不足，请检查服务商账户。",
                "The transcription service is out of balance or quota. Check the provider account."),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
            => AppLanguage.T("转写服务达到限额或暂时繁忙，请稍后重试。",
                "The transcription service hit its limit or is busy. Try again later."),
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.BadRequest }
            => AppLanguage.T("转写接口或模型不可用，请检查语音转写设置。",
                "The transcription endpoint or model is unavailable. Check the voice transcription settings."),
        OperationCanceledException => AppLanguage.T("转写超时，请重试或使用文字输入。", "Transcription timed out. Try again or type instead."),
        InvalidDataException or JsonException => AppLanguage.T("转写服务返回了无法读取的结果。",
            "The transcription service returned an unreadable result."),
        _ => AppLanguage.T("转写失败，请检查网络与语音转写设置。", "Transcription failed. Check the network and voice transcription settings.")
    };
}
