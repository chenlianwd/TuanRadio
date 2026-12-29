using Avalonia;
using System;
using System.Threading;
using AIRadio.Desktop.Services;
using Velopack;

namespace AIRadio.Desktop;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 中文系统控制台默认 GBK；日志/转发输出统一 UTF-8，否则调试输出整片乱码。
        // 无附加控制台（双击启动的 WinExe）时该 setter 可能抛 IOException，静默跳过
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* no console attached */ }

        // Velopack 安装/更新/卸载生命周期钩子必须先于单实例 Mutex 执行：
        // Update.exe 在装包、切版或卸载时会带 --veloapp-* 参数短暂拉起本程序并在处理后立即退出；
        // 若置于 Mutex 之后，旧实例尚未完全退出时钩子进程会误判双开直接返回，导致快捷方式或更新钩子失效。
        // 便携版（.zip）或开发调试态下此调用为无副作用空操作。
        // 卸载时顺带撤销 .trplugin 的打开方式登记（只清本程序登记的那一份）
        VelopackApp.Build().OnBeforeUninstallFastCallback(_ => PluginFileAssociation.Unregister()).Run();

        // 双击 .trplugin 启动的：记下要审查的包。已在运行时交给那个实例，否则随后由 App 从启动参数里取
        string? package = PluginOpenRequest.FindPackage(args);

        // 单实例守卫：双开的原子写保证文件不损坏，但 last-writer-wins 会静默回滚
        // 另一实例的设置/歌单变更，且双实例共享代理端口产生难排查的生死序列。
        // Local\ 作用域 = 每登录会话一份（%APPDATA% 按用户隔离，跨会话互不干扰）
        using var mutex = new Mutex(initiallyOwned: true, @"Local\AIRadio.TuanRadio.SingleInstance",
            out var isFirstInstance);
        if (!isFirstInstance)
        {
            if (package != null)
                using (var request = new PluginOpenRequest(DesktopAppPaths.Instance.AppDataDirectory))
                    request.Send(package);
            return;
        }

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
