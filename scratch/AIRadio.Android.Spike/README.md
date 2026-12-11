# TuanRadio Android 播放原型

S0 提供冷启动和内置测试音。S1 由 `MediaSessionService` 持有 ExoPlayer 和队列，页面退到后台时只断开控制器。系统媒体通知、锁屏、耳机按键和应用内按钮操作同一队列。

HTTPS 输入框每行接受一个直链，提交后循环连播。可在当前曲目之后插入内置测试音，并切换 1× 和 1.5×。支持在队列中使用 HTTPS HLS 地址，包含明文地址的媒体子请求会被拒绝。网络音频优先使用流提供的曲名，应用内在曲名缺失时显示队列序号。音源专属播放头在后续音源接入时用受控样本验证。

在本目录运行，使用 `global.json` 的 .NET 10 SDK，并安装对应的 Android workload、Android API 36 SDK 和 JDK。

```powershell
dotnet workload restore
dotnet restore --locked-mode
dotnet build -c Release --no-restore
```

可通过 `-p:AndroidSdkDirectory=…` 和 `-p:JavaSdkDirectory=…` 指定已安装的工具链。构建的 `*-Signed.apk` 位于 `bin/Release/net10.0-android36.0/android-arm64/`，使用开发签名。

构建使用 .NET SDK 10.0.404、Android workload 36.1.2、Android API 36 和 JDK 21.0.8。S1 APK 位于仓库的 `release/android-spike/TuanRadio-Android-S1-arm64.apk`。

Release 构建通过。APK 使用与 S0 相同的开发签名，保留内置测试音，包含媒体前台服务和 HLS 组件。ZIP 与所有 arm64 原生库的 ELF 均通过 16 KB 对齐检查。实际安装、运行和后台行为在真机阶段验证。

## 集中真机验收

S0 和 S1 真机验收统一安排在开发完成后，记录魅族 20 与中低端测试机的 Android 及系统版本。

1. 安装并冷启动 APK，播放两秒内置测试音。检查实际出声和「播放完成」状态。
2. 输入两条以上可播放、时长短于验收窗口的 HTTPS 音频直链。测试循环连播、无效地址提示、插播、1×/1.5× 和 HLS/AAC。另用会更新 ICY 曲名的电台，确认新曲名能随节目更新，无曲名时应用显示队列序号。
3. 在系统默认省电设置下熄屏连播至少 60 分钟。锁屏、通知栏和蓝牙耳机分别控制播放及切歌，恢复页面后核对曲目和进度。另测 Activity 重建、耳机断开和用户主动停止。
4. 在 Wi-Fi 和蜂窝之间切换，再做一次短时断网及强制 Doze。网络连接或超时错误会按 2 秒、5 秒和 10 秒延迟从当前位置重试。等待期间分别从应用暂停、从系统停止或切歌，确认旧重试不会自动起播。耗尽后应回到手动播放，主动重新播放或连续稳定播出至少 30 秒后再断网，应获得新一轮重试机会。

使用 `adb logcat -v time -s TuanRadioS1` 对照曲目切换、Media3 请求及开始传输、`.NET` HTTPS HEAD 探针和播放重试。探针返回 405 等状态也说明服务器已响应，音频是否成功取流以 Media3 的记录为准。日志省略直链和查询参数。
