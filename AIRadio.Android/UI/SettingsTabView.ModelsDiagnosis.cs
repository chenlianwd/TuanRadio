using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页按需动作：拉取大模型清单，以及底部抽屉式的音源连通性诊断。
/// </summary>
public sealed partial class SettingsTabView
{
    private const int MaxFetchedModelChips = 30;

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
        var apiKey = _apiKeyBox.Text?.Trim();
        if (string.IsNullOrEmpty(apiKey))
            apiKey = await host.LoadSavedLlmApiKeyAsync(_selectedPresetId, endpoint?.CredentialDomain ?? string.Empty);

        DropFetchedModels();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _llmStatusText.Text = AppLanguage.T("请先填写 API Key，再拉取模型列表。", "Enter your API key before fetching the model list.");
            return;
        }

        _fetchModelsBtn.IsEnabled = false;
        _llmStatusText.Text = AppLanguage.T("正在获取模型列表…", "Fetching model list…");
        try
        {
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
                    _llmStatusText.Text = AppLanguage.T("该服务未返回模型列表，可直接点选推荐模型或手填。",
                        "No model list returned. Pick a recommended model or type one.");
                    return;
                }
                _fetchedModels = sorted;
                _llmStatusText.Text = AppLanguage.T($"已获取到 {sorted.Count} 个模型，点击即可选用。",
                    $"Fetched {sorted.Count} models. Tap one to select.");
                RebuildPresetAndAccentChips();
            });
        }
        finally
        {
            _fetchModelsBtn.IsEnabled = true;
        }
    }

    private void CancelDiagnosisSafe(CancellationTokenSource? expected = null)
    {
        var active = expected is null
            ? Interlocked.Exchange(ref _diagnosisCts, null)
            : Interlocked.CompareExchange(ref _diagnosisCts, null, expected);
        if (active is null || (expected is not null && !ReferenceEquals(active, expected)))
            return;
        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OpenDiagnoseSheet()
    {
        if (_host is not { } host || _overlay is null)
            return;

        CancelDiagnosisSafe();
        var cts = new CancellationTokenSource();
        _diagnosisCts = cts;

        var statusText = new TextBlock
        {
            Text = AppLanguage.T("正在依次检测各音源连通性，请稍候…", "Checking each music source…"),
            FontSize = 12.5,
            Foreground = _palette.BrushTextSecondary,
            TextWrapping = TextWrapping.Wrap
        };
        var resultsPanel = new StackPanel { Spacing = 6 };
        var actionBtn = new Button
        {
            Content = AppLanguage.T("停止检测", "Stop"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 10),
            FontSize = 13,
            Background = _palette.BrushGlassChip,
            Foreground = _palette.BrushTextPrimary,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1)
        };
        actionBtn.Click += (_, _) =>
        {
            if (ReferenceEquals(Volatile.Read(ref _diagnosisCts), cts))
                CancelDiagnosisSafe(cts);
            else
                _overlay.CloseSheet();
        };

        var body = new StackPanel
        {
            Spacing = 10,
            Children = { statusText, resultsPanel, actionBtn }
        };

        _overlay.ShowSheet(
            AppLanguage.T("音源连通性检测", "Source connectivity check"),
            body,
            onClosed: () => CancelDiagnosisSafe(cts));

        _ = RunDiagnoseIntoSheetAsync(host, cts, statusText, resultsPanel, actionBtn);
    }

    private async Task RunDiagnoseIntoSheetAsync(
        AndroidRadioHost host,
        CancellationTokenSource cts,
        TextBlock statusText,
        StackPanel resultsPanel,
        Button actionBtn)
    {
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
            Interlocked.CompareExchange(ref _diagnosisCts, null, cts);
            cts.Dispose();
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            actionBtn.Content = AppLanguage.T("完成", "Done");
            if (stopped)
            {
                statusText.Text = AppLanguage.T("已停止检测。", "Check stopped.");
                return;
            }
            if (statuses.Count == 0)
            {
                statusText.Text = AppLanguage.T($"检测未返回结果：{failure ?? "未知原因"}", $"No results: {failure ?? "unknown reason"}");
                return;
            }

            statusText.Text = AppLanguage.T("检测完成：", "Results:");
            resultsPanel.Children.Clear();
            foreach (var status in statuses)
            {
                resultsPanel.Children.Add(new Border
                {
                    Background = _palette.BrushGlassCard,
                    BorderBrush = _palette.BrushGlassBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(12, 9),
                    Child = new TextBlock
                    {
                        Text = SourceStatusText.Format(status, hasCaptchaEntry: false),
                        FontSize = 12,
                        Foreground = _palette.BrushTextPrimary,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }
        });
    }
}
