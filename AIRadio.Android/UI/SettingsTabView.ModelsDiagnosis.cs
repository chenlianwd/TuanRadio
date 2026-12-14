using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页里两件按需才跑的事：从所配的大模型服务拉取模型清单，以及逐个音源诊断连通性。
/// </summary>
public sealed partial class SettingsTabView
{
    private const int MaxFetchedModelChips = 30;

    // 拉取到的模型清单。换预设、端点或改了服务地址就作废，回到预设的推荐型号
    private List<string>? _fetchedModels;
    private CancellationTokenSource? _diagnosisCts;

    private void DropFetchedModels()
    {
        if (_fetchedModels is null)
            return;
        _fetchedModels = null;
        RebuildPresetAndAccentChips();
    }

    private async Task FetchLlmModelsAsync()
    {
        if (_host is not { } host)
            return;
        var preset = LlmProviderCatalog.FindPreset(_selectedPresetId);
        var endpoint = preset is null ? null : LlmProviderCatalog.FindEndpoint(preset, _selectedEndpointId);
        var isLocal = string.Equals(_selectedProtocol, "local", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(_selectedProtocol, "ollama", StringComparison.OrdinalIgnoreCase);
        // Key 先看输入框，留空再用这家服务已经保存的那把
        var apiKey = _apiKeyBox.Text?.Trim();
        if (string.IsNullOrEmpty(apiKey))
            apiKey = await host.LoadSavedLlmApiKeyAsync(_selectedPresetId, endpoint?.CredentialDomain ?? string.Empty);

        DropFetchedModels();
        if (!isLocal && string.IsNullOrWhiteSpace(apiKey))
        {
            _llmStatusText.Text = AppLanguage.T("请先填写 API Key，再拉取模型列表。", "Enter your API key before fetching the model list.");
            return;
        }

        _fetchModelsBtn.IsEnabled = false;
        _llmStatusText.Text = AppLanguage.T("正在拉取模型列表…", "Fetching the model list…");
        try
        {
            // 服务对拉取失败一律回空清单，所以这里只分「拿到了」和「没拿到」
            var models = await host.Llm.ListModelsAsync(_selectedProtocol, _baseUrlBox.Text, apiKey, CancellationToken.None);
            var sorted = models
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .Select(model => model.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_host, host))
                    return;
                if (sorted.Count == 0)
                {
                    _llmStatusText.Text = isLocal
                        ? AppLanguage.T("本地服务没有返回模型。确认它已经启动，或者直接手填模型名。",
                            "The local service returned no models. Make sure it is running, or type a model name.")
                        : AppLanguage.T("这个服务没有返回模型列表。可以点推荐的型号，或手填模型名。",
                            "This service returned no model list. Pick a recommended model or type one.");
                    return;
                }
                _fetchedModels = sorted;
                _llmStatusText.Text = AppLanguage.T($"已拉取到 {sorted.Count} 个模型，点一个即可填入。",
                    $"Fetched {sorted.Count} models. Tap one to fill it in.");
                RebuildPresetAndAccentChips();
            });
        }
        finally
        {
            _fetchModelsBtn.IsEnabled = true;
        }
    }

    private string DiagnoseButtonText()
        => _diagnosisCts is null
            ? AppLanguage.T("诊断音源", "Diagnose sources")
            : AppLanguage.T("停止诊断", "Stop diagnosing");

    // 诊断要逐个音源各搜一次，可能等上几十秒；跑着的时候按钮变成「停止诊断」
    private async Task ToggleDiagnoseAsync()
    {
        if (_diagnosisCts is { } running)
        {
            running.Cancel();
            return;
        }
        if (_host is not { } host)
            return;

        var cts = _diagnosisCts = new CancellationTokenSource();
        _diagnoseBtn.Content = DiagnoseButtonText();
        _diagnoseText.Text = AppLanguage.T("正在逐个音源诊断，每个音源最多等几秒…", "Checking each source; each one may take a few seconds…");
        IReadOnlyList<SourceSearchStatus> statuses = [];
        string? failure = null;
        var stopped = false;
        try
        {
            statuses = await host.MusicBroker.DiagnoseAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            stopped = true;
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            _diagnosisCts = null;
            cts.Dispose();
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            _diagnoseBtn.Content = DiagnoseButtonText();
            _diagnoseText.Text = stopped
                ? AppLanguage.T("诊断已停止。", "Diagnosis stopped.")
                : statuses.Count == 0
                    ? AppLanguage.T($"没有拿到诊断结果：{failure ?? "未知原因"}", $"No diagnosis result: {failure ?? "unknown reason"}")
                    // 安卓设置页没有「滑块验证」入口，风控那条不给这个指路
                    : string.Join(Environment.NewLine,
                        statuses.Select(status => SourceStatusText.Format(status, hasCaptchaEntry: false)));
        });
    }
}
