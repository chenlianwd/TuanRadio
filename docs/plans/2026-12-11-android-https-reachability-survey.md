# Android v1 音源与内置目录 HTTPS 可达性普查报告

> 普查日期：2026-12-11
> 关联设计：[2026-12-10-android-port-design.md](2026-12-10-android-port-design.md) §5.3、§6（K1/K2 与 Phase 2 前置门禁）

## 1. 普查结论摘要

| 分类 | 结论 | Android v1 处置策略 |
|---|---|---|
| **酷狗 API（全部 12 端点）** | **100% 支持 HTTPS**。其中 `login_token` 不可直连 `https://login.user.kugou.com`（通配证书 `*.kugou.com` 仅覆盖单级子域，报 `ERR_TLS_CERT_ALTNAME_INVALID`），但经 `https://gateway.kugou.com/v5/login_by_token` + `x-router: login.user.kugou.com` 实测 **HTTPS 200 合法响应**；`song_auth` 与 `user_verify` 直连 `https://trackercdngz.kugou.com` 或走网关均 **HTTPS 200**。 | 全部酷狗 API 走 HTTPS，零明文例外。已在独立原型 `KugouRequestBuilder` 的 `PreferHttpsForLegacyHttpEndpoints` 中落地网关路由修正。 |
| **网易云 API（全部 7 端点）** | 全部使用 `https://interface.music.163.com` 与 `https://music.163.com`。 | 100% HTTPS。 |
| **网易云 / 酷狗流 CDN** | `m7`/`m8`/`m701`/`m801`/`m704`/`m804.music.126.net` 均持有效 `*.music.126.net` 证书（有效期至 2027-06）；`webfs.tx.kugou.com` 持有效 `*.tx.kugou.com` 证书（有效期至 2027-03）。 | 取流层对已知 HTTPS CDN 自动升级 `http://` → `https://`（仅默认 80 端口）。真机 K1/K2 阶段按实测返回的真实 CDN 主机补充清单；确不支持 HTTPS 的流域名再入静态 `network_security_config.xml` 白名单。 |
| **酷我 / 咪咕** | 实测酷我搜索 API（`https://www.kuwo.cn/api/www/search/searchMusicByhttp`）返回 `The request is illegal!`（上游风控持续拒绝，与桌面已知状态一致）；咪咕搜索 API（`https://m.music.migu.cn/migu/remoting/scr_search_tag`）301 跳转门户页 `https://m.music.migu.cn/v5/`。 | 两源 API 均为 HTTPS，无需明文例外；当前均受上游接口变更/风控影响，继续依赖 `SourceHealthRegistry` 自动降级与回退，不做 Android 特例绕过。 |
| **内置网络电台（`CuratedStationRegistry`）** | 发现 2 类问题：① **3 个标称 `https://` 的 Swiss Radio 电台**（`stream.srg-ssr.ch/m/{rsj\|rsc_de\|rsp}/mp3_128`）会 **302 降级到明文 `http://`**；实测直连 `https://stream.srg-ssr.ch/srgssr/{rsj\|rsc_de\|rsp}/mp3/128` 全程 HTTPS 302 → `https://livestreaming-node-*.srg-ssr.ch/...` → **200 `audio/mpeg`**。② **3 个明文 `http://` 电台不可用/仅明文**：`live.cri.cn` DNS 死亡（`ENOTFOUND`）、`streams.calmradio.com:2128` 超时（新接口仍 302 到明文端口 4428）、`stream.zeno.fm/3h7k5b721nhvv` 连接重置。其余 SomaFM、Lofi Girl、Nightride FM、BBC World Service、NPR 均实测纯 HTTPS 200/206。 | Phase 2 将 Swiss Radio 3 台 URL 升级为直达 HTTPS 路径；Android 端过滤或替换上述 3 个纯 HTTP/失效内置电台。 |
| **内置播客（`CuratedPodcastRegistry`）** | 4 个音频播客（声东击西、一天世界、Syntax、NPR News Now）从 RSS 跳转到最终 `<enclosure>` 音频节点全程 HTTPS 且实测 **206 `audio/mpeg`**；`www.gcores.com/rss` 为 HTTPS 200 综合图文流（前 120KB 无音频 enclosure）。 | 全部满足 Android HTTPS-only 策略，无需任何明文放行。 |

---

## 2. 实网探测明细（2026-12-11）

### 2.1 酷狗 3 个遗留 HTTP 上游端点

| 接口 | 测试地址 | 路由头 | 结果 | 证书 CN / SAN |
|---|---|---|---|---|
| `login_token` | `https://login.user.kugou.com/v5/login_by_token` | 无 | **失败** `ERR_TLS_CERT_ALTNAME_INVALID` | `*.kugou.com` 不匹配三级域名 |
| `login_token` | `https://gateway.kugou.com/v5/login_by_token` | `x-router: login.user.kugou.com` | **通过** HTTP 200（`{"data":null,"status":0,"error_code":20010}`） | `*.kugou.com`（至 2026-12-20） |
| `song_auth` | `https://trackercdngz.kugou.com/v1/authorization` | 无 | **通过** HTTP 200（`error_code: 20006` 参数校验响应） | `*.kugou.com`（至 2026-12-20） |
| `song_auth` | `https://gateway.kugou.com/v1/authorization` | `x-router: trackercdngz.kugou.com` | **通过** HTTP 200 | `*.kugou.com` |
| `user_verify` | `https://trackercdngz.kugou.com/v1/user_verify` | 无 | **通过** HTTP 200（`error_code: 20006` 参数校验响应） | `*.kugou.com` |
| `user_verify` | `https://gateway.kugou.com/v1/user_verify` | `x-router: trackercdngz.kugou.com` | **通过** HTTP 200 | `*.kugou.com` |

### 2.2 音频流 CDN 域名 TLS 核验

- **网易云**：`m7.music.126.net`、`m8.music.126.net`、`m701.music.126.net`、`m801.music.126.net`、`m704.music.126.net`、`m804.music.126.net` 均持有有效 `*.music.126.net` 证书（至 2027-06-12），TLS 握手正常。
- **酷狗**：`webfs.tx.kugou.com` 持有有效 `*.tx.kugou.com` 证书（至 2027-03-21）。其余分省/运营商 CDN 域名（如 `webfs.ali`/`hw` 或动态节点）需在 K2 真实账号取流验收时补测并归档。

### 2.3 内置电台（`CuratedStationRegistry.cs`）逐项核对

| StationUuid | 原 URL | 实测结果 | 处置建议 |
|---|---|---|---|
| `curated-lofi-1` | `https://play.streamafrica.net/lofigirl` | HTTPS 200 | 保留 |
| `curated-lofi-2` / `jazz-2` / `synth-2` / `pop-2` / `top-1` | `https://ice2.somafm.com/*` | HTTPS 206 | 保留 |
| `curated-synth-1` | `https://stream.nightride.fm/nightride.mp3` | HTTPS 200 | 保留 |
| `curated-news-1` | `https://stream.live.vc.bbcmedia.co.uk/bbc_world_service` | HTTPS 200 | 保留 |
| `curated-news-2` | `https://npr-ice.streamguys1.com/live.mp3` | HTTPS 206 | 保留 |
| `curated-jazz-1` / `classical-1` / `pop-1` / `top-2` | `https://stream.srg-ssr.ch/m/{rsj\|rsc_de\|rsp}/mp3_128` | **302 降级 `http://`** | 替换为实测纯 HTTPS 地址 `https://stream.srg-ssr.ch/srgssr/{rsj\|rsc_de\|rsp}/mp3/128` |
| `curated-classical-2` | `http://streams.calmradio.com:2128/stream` | 超时；新入口仍 302 至明文端口 4428 | Android 端隐藏或替换为纯 HTTPS 古典电台 |
| `curated-cn-1` | `http://live.cri.cn/fm915.mp3` | DNS `ENOTFOUND`（域名失效） | 桌面与 Android 端同步替换或移除 |
| `curated-cn-2` | `http://stream.zeno.fm/3h7k5b721nhvv` | `ECONNRESET` | Android 端隐藏或替换为已验证 HTTPS 中文电台 |

---

## 3. 安全策略落地与契约测试

1. **流传输策略与契约测试（已落地）**：
   - 在 [StreamTransportPolicy.cs](../../scratch/AIRadio.NativeProviders.Spike/src/AIRadio.NativeProviders/Common/StreamTransportPolicy.cs) 实现：
     - 已知 HTTPS CDN 自动升级 `http://` → `https://`（保留播放头，拒绝非默认端口盲升）；
     - 非白名单 `http://` 地址一律拒绝（`RejectedCleartext`）；
     - 命中限定明文流白名单时，**强制剥离全部敏感头**（`Authorization`、`Cookie`、`Referer`、`User-Agent`、`X-Api-Key`、`X-Auth-Token`），仅允许 `Range` 等非敏感传输头通过。
   - 已补齐 [StreamTransportPolicyTests.cs](../../scratch/AIRadio.NativeProviders.Spike/tests/AIRadio.NativeProviders.Tests/StreamTransportPolicyTests.cs) 契约测试（全套 36 条测试 Release 全绿）。
2. **Android `network_security_config.xml` 模板（Phase 2 放入 `AIRadio.Android/Resources/xml/`）**：
   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <network-security-config>
     <!-- 全局禁用明文流量：API、用户自填 OpenSubsonic/LLM、非白名单流一律仅允许 HTTPS -->
     <base-config cleartextTrafficPermitted="false" />
     <!-- 仅当 K1/K2 真实账号取流实测确认某音频流 CDN 域名不支持 HTTPS 时，在此追加限定域名；
          鉴权与防盗链请求头由应用层 StreamTransportPolicy 禁止发往白名单明文域名。 -->
   </network-security-config>
   ```
3. **桌面与 Android 播放头对照（`PlaybackHeaderProfiles.cs`）**：
   - 网易云与酷狗通过签名 URL 鉴权，无固定播放头档案；
   - 酷我（`Referer: https://www.kuwo.cn/`）与咪咕（`UA + Referer: https://m.music.migu.cn/`）的播放头仅允许发往 HTTPS 目标；若未来命中明文白名单 CDN，必须经 `StreamTransportPolicy` 剥离敏感头后再尝试无头直连，失败则由 `SourceHealthRegistry` 回退其他源。
