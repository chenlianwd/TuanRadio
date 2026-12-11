# AIRadio.NativeProviders.Spike (Track B — K1/K2 独立验证原型)

本目录为 Android 独立版 Track B（网易云与酷狗 C# 原生化）的独立验证工程，不修改主工程与桌面代理，与 `scratch/AIRadio.Android.Spike/` 完全隔离。

## 对齐基线

- 网易云：`NeteaseCloudMusicApi` `4.32.0`（仓库内 `AIRadio.Desktop/server`）
- 酷狗：`KuGouMusicApi` `1.6.2` / `bcf4b8af1c4c514b8c15fc1233b03d5b4377aab5`（仓库内 `AIRadio.Desktop/server-kugou`）

## 已实现范围

### 1. 传输无关接口契约（供后续接入 `AIRadio.Desktop.Music`）
- `INeteaseApiClient`：覆盖桌面端全部 6 个调用点（`/search`、`/song/url/v1`、`/login/qr/key`、`/login/qr/create` 本地构链、`/login/qr/check`、`/login/status`）外加匿名游客注册（`/api/register/anonimous`）。
- `IKugouApiClient`：覆盖桌面端全部 11 个调用点（`/search`、`/song/url`、`/song/url/auth/merge` 含 `song_auth` + `song_url_auth`、`/playlist/track/all/new`、`/user/playlist`、`/login/qr/key`、`/login/qr/check`、`/login/token`、`/register/dev`、`/user/detail`、`/user/vip/detail`、`/user/verify`）并透传 `ssa-code` 风控挑战头。

### 2. 零第三方依赖纯 C# 加密与请求构造（兼容 Android Trimmer）
- 工程声明 `<IsTrimmable>true</IsTrimmable>`、`<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`、`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`，全程使用 `Utf8JsonWriter` 手写 JSON，无反射序列化。
- 网易云：`weapi`（双重 AES-128-CBC + 左补零 Raw RSA）、`eapi`（MD5 + AES-128-ECB）、`eapi` 响应解密（明文 + GZip）、匿名设备 ID 编码、Cookie/Header/表单完整构造。
- 酷狗：`calculateMid`（MD5 大端无符号十进制）、`signatureAndroidParams` / `signatureWebParams` / `signatureRegisterParams` / `signKey` / `signParamsKey`（Standard 与 Lite 双模式）、AES-256-CBC（固定键与 MD5 派生键）、右补零 Raw RSA（`cryptoRSAEncrypt`）、RSAES-PKCS1-v1_5（`rsaEncrypt2`）、`playlistAesEncrypt` / `playlistAesDecrypt`。

## 差分验证与复现

1. **重新从仓库 Node 源码生成金向量夹具（纯合成输入，零真实凭据）**：
   ```powershell
   node scratch/AIRadio.NativeProviders.Spike/tools/generate-golden-vectors.js
   ```
2. **还原并运行全量差分测试**：
   ```powershell
   cd scratch/AIRadio.NativeProviders.Spike
   dotnet restore AIRadio.NativeProviders.Spike.slnx
   dotnet test AIRadio.NativeProviders.Spike.slnx -c Release --no-restore
   ```

## 待实机/在线阶段确认的事项

- **酷狗 3 个遗留 HTTP 上游端点**：Node 源码中 `login_token`（`http://login.user.kugou.com/v5/login_by_token`）、`song_auth`（`http://trackercdngz.kugou.com/v1/authorization`）、`user_verify`（`http://trackercdngz.kugou.com/v1/user_verify`）使用明文 HTTP。`KugouApiOptions.PreferHttpsForLegacyHttpEndpoints` 默认 `false` 以与 Node 100% 对拍，HTTPS 普查阶段需实测这 3 个域名是否支持 HTTPS 升级（或可改经 `https://gateway.kugou.com` + `x-router`）。
- **在线冒烟（K1/K2 真机）与风控验证桥（K3）**：需使用真实测试账号手动验证扫码登录、搜索、取流与重启恢复登录态，以及酷狗 20028 滑块验证页在 Android 浏览器/WebView 的回写路径。
