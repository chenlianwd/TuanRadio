# TuanRadio Android S0

独立验证 Avalonia 11.3.9、.NET 10 Android 和 Media3 1.11.1 能否打进同一个 arm64 Release APK，并在 Android 手机上启动和播放。切出应用会释放播放器，后台播放与系统媒体控制留到 S1。

在本目录运行，使用 `global.json` 的 .NET 10 SDK，并安装对应的 Android workload、Android API 36 SDK 和 JDK。

```powershell
dotnet workload restore
dotnet restore --locked-mode
dotnet build -c Release --no-restore
```

可通过 `-p:AndroidSdkDirectory=…` 和 `-p:JavaSdkDirectory=…` 指定已安装的工具链。构建的 `*-Signed.apk` 位于 `bin/Release/net10.0-android36.0/android-arm64/`，使用开发签名。

S0 构建使用 .NET SDK 10.0.404、Android workload 36.1.2、Android API 36 和 JDK 21.0.8。APK 位于仓库的 `release/android-spike/TuanRadio-Android-S0-arm64.apk`。已校验 APK 签名、arm64 ABI 与内置 WAV。

原型使用 SkiaSharp 3.119.4，签名 APK 的 ZIP 与所有 arm64 原生库的 ELF 均已通过 16 KB 对齐检查。Avalonia 与该 SkiaSharp 组合通过 Windows 无界面绘制冒烟。Android 上的绘制和 16 KB 页设备运行需另行实测。

魅族 20 上的验收步骤

1. 安装 APK 并冷启动，确认显示 TuanRadio 及两个播放入口。
2. 点「播放内置测试音」，确认能听到两秒音频并显示「播放完成」。这条路径不需要网络。
3. 输入已知可用的 HTTPS 音频直链并播放。播放中输入无效地址并提交，确认提示出现且当前音频继续。接着切出应用或点「停止」，确认音频停止。
4. 用耳机播放时断开耳机，确认不会切到扬声器继续播放。记录 Android/Flyme 版本和实际结果。

当前 ADB 未发现手机，冷启动与实际出声仍待真机验收。
