using System.Text.Json;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia.Controls;
using Avalonia.Media;
using Button = Avalonia.Controls.Button;

namespace AIRadio.Android.UI;

public sealed partial class SettingsTabView
{
    private readonly WrapPanel _credentialChoices = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly StackPanel _credentialFields = new() { Spacing = 6, IsVisible = false };
    private readonly TextBox _credentialServer = new();
    private readonly TextBox _credentialId = new();
    private readonly TextBox _credentialSecret = new() { PasswordChar = '•' };
    private readonly TextBlock _credentialStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private Button _credentialSave = null!;
    private Button _credentialClear = null!;
    private CredentialSource _credentialSource = CredentialSource.OpenSubsonic;
    private bool _confirmClear;
    private int _credentialGeneration;

    private Control BuildCredentialEditor()
    {
        _credentialSave = MakeButton(() => AppLanguage.T("保存", "Save"), () => _ = UpdateCredentialAsync(false));
        _credentialClear = MakeButton(() => AppLanguage.T("清除", "Clear"), () => _ = UpdateCredentialAsync(true));
        _credentialFields.Children.Add(_credentialServer);
        _credentialFields.Children.Add(_credentialId);
        _credentialFields.Children.Add(_credentialSecret);
        _credentialFields.Children.Add(new WrapPanel
        {
            ItemSpacing = 6, LineSpacing = 6, Children = { _credentialSave, _credentialClear }
        });
        _credentialFields.Children.Add(_credentialStatus);
        return new StackPanel
        {
            Spacing = 6,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("音源连接", "Source connections")),
                MakeNote(() => AppLanguage.T(
                    "选择音源配置连接。凭据在本机加密保存，保存后仍沿用上方的启停设置。",
                    "Select a source to configure it. Credentials are encrypted on this device. Saving keeps the on/off setting above.")),
                _credentialChoices, _credentialFields
            }
        };
    }

    private void ResetCredentialEditor()
    {
        _credentialGeneration++;
        _credentialFields.IsVisible = false;
        _credentialFields.IsEnabled = _credentialChoices.IsEnabled = true;
        _credentialId.Text = _credentialSecret.Text = _credentialServer.Text = string.Empty;
        _credentialStatus.Text = string.Empty;
        _confirmClear = false;
        RefreshCredentialEditor();
    }

    private async Task SelectCredentialAsync(CredentialSource source)
    {
        if (_host is not { } host) return;
        var collapse = _credentialFields.IsVisible && _credentialSource == source;
        ResetCredentialEditor();
        if (collapse) return;
        var generation = _credentialGeneration;
        await host.SourceCredentials.Ready;
        if (generation != _credentialGeneration) return;
        _credentialSource = source;
        _credentialFields.IsVisible = true;
        if (source == CredentialSource.OpenSubsonic)
        {
            _credentialServer.Text = host.SourceCredentials.OpenSubsonic.ServerUrl;
            _credentialId.Text = host.SourceCredentials.OpenSubsonic.Username;
        }
        RefreshCredentialEditor();
    }

    private void RefreshCredentialEditor()
    {
        _credentialChoices.Children.Clear();
        foreach (var source in Enum.GetValues<CredentialSource>())
        {
            var selected = _credentialFields.IsVisible && _credentialSource == source;
            _credentialChoices.Children.Add(MakeChip(source.ToString(), selected, () => _ = SelectCredentialAsync(source)));
        }

        if (!_credentialFields.IsVisible || _host is not { } host) return;
        var server = _credentialSource == CredentialSource.OpenSubsonic;
        var configured = host.SourceCredentials.IsConfigured(_credentialSource);
        _credentialServer.IsVisible = server;
        _credentialServer.Watermark = AppLanguage.T("HTTPS 服务器地址", "HTTPS server URL");
        _credentialId.Watermark = server ? AppLanguage.T("用户名", "Username") : "Client ID";
        _credentialId.PasswordChar = server ? '\0' : '•';
        _credentialSecret.IsVisible = _credentialSource != CredentialSource.Jamendo;
        _credentialSecret.Watermark = !server ? "Client Secret" : configured
            ? AppLanguage.T("同一地址和用户可留空沿用密码", "Leave blank to keep the same login")
            : AppLanguage.T("密码", "Password");
        _credentialSave.Content = server ? AppLanguage.T("测试并保存", "Test and save") : AppLanguage.T("保存", "Save");
        _credentialClear.IsVisible = configured;
        _credentialClear.Content = _confirmClear ? AppLanguage.T("确认清除", "Confirm removal") : AppLanguage.T("清除", "Clear");
        if (string.IsNullOrEmpty(_credentialStatus.Text))
            _credentialStatus.Text = configured ? AppLanguage.T("已配置", "Configured") : AppLanguage.T("未配置", "Not configured");
    }

    private async Task UpdateCredentialAsync(bool clear)
    {
        if (_host is not { } host || !_credentialFields.IsEnabled) return;
        if (clear && !_confirmClear)
        {
            _confirmClear = true;
            _credentialStatus.Text = AppLanguage.T("再点一次将删除本机凭据。", "Tap again to remove the saved credentials.");
            RefreshCredentialEditor();
            return;
        }

        var generation = _credentialGeneration;
        var source = _credentialSource;
        _confirmClear = false;
        _credentialFields.IsEnabled = _credentialChoices.IsEnabled = false;
        _credentialStatus.Text = AppLanguage.T("处理中…", "Working…");
        try
        {
            await host.UpdateSourceCredentialsAsync(source, clear, _credentialServer.Text ?? "",
                _credentialId.Text ?? "", _credentialSecret.Text ?? "");
            if (generation != _credentialGeneration) return;
            _credentialSecret.Text = string.Empty;
            if (clear || source != CredentialSource.OpenSubsonic)
                _credentialId.Text = _credentialServer.Text = string.Empty;
            _credentialStatus.Text = clear ? AppLanguage.T("已清除本机凭据", "Credentials removed")
                : source == CredentialSource.OpenSubsonic ? AppLanguage.T("连接成功，已保存", "Connected and saved")
                : AppLanguage.T("已保存，首次搜索时验证凭据。", "Saved. Credentials will be used on the next search.");
        }
        catch (Exception ex)
        {
            if (generation != _credentialGeneration) return;
            // 不把包含请求参数、服务器地址或凭据的异常消息带入界面和日志。
            _credentialStatus.Text = ex switch
            {
                ArgumentException => source == CredentialSource.OpenSubsonic
                    ? AppLanguage.T("请检查 HTTPS 地址、用户名和密码。", "Check the HTTPS URL, username and password.")
                    : AppLanguage.T("请填写完整的凭据，不能包含空格。", "Enter complete credentials without spaces."),
                // 地址指向的不是 OpenSubsonic 服务（回的是网页或别的 JSON）也算连接失败：重试没有用，要改的是地址
                HttpRequestException or OperationCanceledException or MusicSourceBusinessException
                    or JsonException or KeyNotFoundException =>
                    AppLanguage.T("连接失败，请检查网络、服务器和账号。", "Connection failed. Check the network, server and login."),
                _ => AppLanguage.T("更新凭据失败，请重试。", "Couldn't update credentials. Try again.")
            };
        }
        finally
        {
            if (generation == _credentialGeneration)
            {
                _credentialFields.IsEnabled = _credentialChoices.IsEnabled = true;
                RefreshCredentialEditor();
            }
        }
    }
}
