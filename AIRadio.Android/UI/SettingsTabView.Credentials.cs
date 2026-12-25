using System.Text.Json;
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
/// 音源凭据配置底部抽屉：直接从音源管理对应行唤起（OpenSubsonic / Jamendo），
/// 不再在设置页底部另起一块割裂的「音源连接」表单。
/// </summary>
public sealed partial class SettingsTabView
{
    private static bool TryMapCredentialSource(string providerId, out CredentialSource source)
    {
        switch (providerId.Trim().ToLowerInvariant())
        {
            case "opensubsonic":
                source = CredentialSource.OpenSubsonic;
                return true;
            case "jamendo":
                source = CredentialSource.Jamendo;
                return true;
            default:
                source = default;
                return false;
        }
    }

    private async Task OpenCredentialSheetAsync(CredentialSource source)
    {
        if (_host is not { } host || _overlay is null)
            return;

        try
        {
            await host.SourceCredentials.Ready;
        }
        catch
        {
            _overlay.ShowToast(AppLanguage.T("凭据读取失败，请稍后重试", "Couldn't load saved credentials"));
            return;
        }
        if (!ReferenceEquals(_host, host))
            return;

        var isServer = source == CredentialSource.OpenSubsonic;
        var configured = host.SourceCredentials.IsConfigured(source);

        var serverBox = new TextBox
        {
            IsVisible = isServer,
            Text = isServer ? host.SourceCredentials.OpenSubsonic.ServerUrl : string.Empty,
            Watermark = AppLanguage.T("服务器地址（https://...）", "Server URL (https://...)"),
            CornerRadius = new CornerRadius(14)
        };
        var idBox = new TextBox
        {
            Text = isServer ? host.SourceCredentials.OpenSubsonic.Username : string.Empty,
            Watermark = isServer ? AppLanguage.T("用户名", "Username") : "Client ID",
            PasswordChar = isServer ? '\0' : '•',
            CornerRadius = new CornerRadius(14)
        };
        var secretBox = new TextBox
        {
            IsVisible = source != CredentialSource.Jamendo,
            PasswordChar = '•',
            Watermark = !isServer
                ? "Client Secret"
                : configured
                    ? AppLanguage.T("留空则沿用已保存的密码", "Leave blank to keep saved password")
                    : AppLanguage.T("密码", "Password"),
            CornerRadius = new CornerRadius(14)
        };
        var statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = _palette.BrushTextMuted,
            TextWrapping = TextWrapping.Wrap,
            Text = configured
                ? AppLanguage.T("当前已配置，凭据在本机安全加密保存。", "Configured. Credentials are stored encrypted on this device.")
                : AppLanguage.T("凭据仅保存在本机并加密存储。", "Credentials are stored encrypted on this device.")
        };

        var saveBtn = new Button
        {
            Content = isServer ? AppLanguage.T("测试并保存", "Test and save") : AppLanguage.T("保存配置", "Save"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 11),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Background = _palette.BrushAccentGlass,
            Foreground = _palette.BrushAccentFg,
            BorderThickness = new Thickness(0)
        };

        var clearBtn = new Button
        {
            Content = AppLanguage.T("清除配置", "Remove credentials"),
            IsVisible = configured,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 10),
            FontSize = 13,
            Background = _palette.BrushGlassChip,
            Foreground = _palette.BrushDanger,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1)
        };

        saveBtn.Click += async (_, _) =>
        {
            saveBtn.IsEnabled = clearBtn.IsEnabled = false;
            statusText.Text = isServer
                ? AppLanguage.T("正在连接验证…", "Testing connection…")
                : AppLanguage.T("正在保存…", "Saving…");
            try
            {
                await host.UpdateSourceCredentialsAsync(source, clear: false,
                    serverBox.Text ?? string.Empty,
                    idBox.Text ?? string.Empty,
                    secretBox.Text ?? string.Empty);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_host, host))
                        return;
                    _sourcesSignature = null;
                    RefreshMusicSources(host);
                    _overlay.CloseSheet();
                    _overlay.ShowToast(isServer
                        ? AppLanguage.T("连接成功，配置已保存", "Connected and saved")
                        : AppLanguage.T("凭据已保存", "Credentials saved"));
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    saveBtn.IsEnabled = clearBtn.IsEnabled = true;
                    statusText.Text = ex switch
                    {
                        ArgumentException => isServer
                            ? AppLanguage.T("请检查服务器地址、用户名和密码。", "Check the server URL, username, and password.")
                            : AppLanguage.T("请填写完整凭据，不能包含空格。", "Enter complete credentials without spaces."),
                        HttpRequestException or OperationCanceledException or MusicSourceBusinessException
                            or JsonException or KeyNotFoundException =>
                            AppLanguage.T("连接失败，请检查网络、服务器地址与账号。", "Connection failed. Check network, server, and login."),
                        _ => AppLanguage.T("保存失败，请稍后重试。", "Couldn't save credentials. Try again.")
                    };
                });
            }
        };

        clearBtn.Click += (_, _) =>
        {
            _overlay.ShowConfirm(
                AppLanguage.T($"清除 {source} 配置", $"Remove {source} credentials"),
                AppLanguage.T("清除后将不再使用本机保存的连接凭据。", "Saved credentials on this device will be removed."),
                AppLanguage.T("清除", "Remove"),
                () => _ = ClearCredentialSafeAsync(host, source));
        };

        var stack = new StackPanel
        {
            Spacing = 10,
            Children = { serverBox, idBox, secretBox, statusText, saveBtn, clearBtn }
        };
        _overlay.ShowSheet(AppLanguage.T($"{source} 连接配置", $"{source} connection"), stack);
    }

    private async Task ClearCredentialSafeAsync(AndroidRadioHost host, CredentialSource source)
    {
        try
        {
            await host.UpdateSourceCredentialsAsync(source, clear: true, string.Empty, string.Empty, string.Empty);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_host, host))
                    return;
                _sourcesSignature = null;
                RefreshMusicSources(host);
                _overlay?.ShowToast(AppLanguage.T("已清除凭据", "Credentials removed"));
            });
        }
        catch
        {
            _overlay?.ShowToast(AppLanguage.T("清除失败，请重试", "Couldn't remove credentials"));
        }
    }

    private void OpenAudiusInfoSheet(AndroidRadioHost host)
    {
        if (_overlay is null)
            return;

        var desc = new TextBlock
        {
            FontSize = 12.5,
            Foreground = _palette.BrushTextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Text = AppLanguage.T(
                "Audius 为公开只读音乐目录，本应用仅在当前会话内请求搜索与流播，不进行主动服务监测探测。使用 Audius 音源须遵守其使用条款与隐私政策。",
                "Audius is a public read-only music catalog used for session streaming only, without active monitoring probes. Using Audius is subject to its Terms of Use and Privacy Policy.")
        };

        Button MakeLinkButton(string text, string url)
        {
            var btn = new Button
            {
                Content = text,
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
            btn.Click += (_, _) => host.ExternalLauncher.TryOpenUrl(url);
            return btn;
        }

        var stack = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                desc,
                MakeLinkButton(AppLanguage.T("查看 Audius 使用条款 ↗", "Audius Terms of Use ↗"), "https://audius.co/legal/terms-of-use"),
                MakeLinkButton(AppLanguage.T("查看 Audius 隐私政策 ↗", "Audius Privacy Policy ↗"), "https://audius.co/legal/privacy-policy")
            }
        };
        _overlay.ShowSheet(AppLanguage.T("Audius 条款与说明", "Audius Terms & Info"), stack);
    }
}
