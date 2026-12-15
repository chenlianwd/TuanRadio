namespace AIRadio.Desktop.Views;

/// <summary>
/// Android 端不走 Avalonia XAML 编译器，这里补齐桌面 StarfieldView.axaml 的 4 行初始化（仅 ClipToBounds=true）。
/// </summary>
public partial class StarfieldView
{
    private void InitializeComponent()
    {
        ClipToBounds = true;
    }
}
