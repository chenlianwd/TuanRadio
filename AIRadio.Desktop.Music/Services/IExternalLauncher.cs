namespace AIRadio.Desktop.Services;

/// <summary>
/// 跨平台外部链接打开契约（Windows 走 ShellExecute，Android 走 Intent/Custom Tabs）。
/// </summary>
public interface IExternalLauncher
{
    /// <summary>尝试在系统浏览器或外部应用中打开指定地址。</summary>
    bool TryOpenUrl(string url);
}
