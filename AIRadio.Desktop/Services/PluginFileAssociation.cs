using Microsoft.Win32;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 把 .trplugin 交给本程序打开（只写当前用户的类登记，不需要管理员）。只在安装版上登记：
/// 便携版解压到哪里由用户决定，删掉目录后不该留下指向空处的关联。卸载钩子里撤销登记。
/// </summary>
internal static class PluginFileAssociation
{
    private const string Classes = @"Software\Classes";
    internal const string Extension = ".trplugin";
    internal const string ProgId = "TuanRadio.PluginPackage";

    internal static string Command(string exePath) => $"\"{exePath}\" \"%1\"";

    internal static bool CanRegisterDefault(object? owner) =>
        owner is null or "" || string.Equals(owner as string, ProgId, System.StringComparison.OrdinalIgnoreCase);

    internal static void Register(string exePath)
    {
        using var classes = Registry.CurrentUser.CreateSubKey(Classes, writable: true);
        if (classes == null) return;
        using var progId = classes.CreateSubKey(ProgId, writable: true);
        progId.SetValue("", "TuanRadio Music Plugin");
        using (var icon = progId.CreateSubKey("DefaultIcon", writable: true))
            icon.SetValue("", $"\"{exePath}\",0");
        using (var command = progId.CreateSubKey(@"shell\open\command", writable: true))
            command.SetValue("", Command(exePath));
        using var extension = classes.CreateSubKey(Extension, writable: true);
        // 当前用户没有登记时也尊重机器级关联。
        using var effective = Registry.ClassesRoot.OpenSubKey(Extension);
        if (CanRegisterDefault(extension.GetValue("")) && CanRegisterDefault(effective?.GetValue("")))
            extension.SetValue("", ProgId);
    }

    /// <summary>只清本程序登记的那个标识；别的程序登记过的 .trplugin 处理方式不动。</summary>
    internal static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"{Classes}\{ProgId}", throwOnMissingSubKey: false);
        using var extension = Registry.CurrentUser.OpenSubKey($@"{Classes}\{Extension}", writable: true);
        if (extension?.GetValue("") is string owner && owner.Equals(ProgId, System.StringComparison.OrdinalIgnoreCase))
            extension.DeleteValue("", throwOnMissingValue: false);
    }
}
