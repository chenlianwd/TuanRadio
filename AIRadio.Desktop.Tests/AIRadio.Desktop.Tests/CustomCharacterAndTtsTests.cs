using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Converters;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 自定义 AI 主播（资料/头像/像素化开关/多帧口型）、多引擎 TTS 路由（Edge / OpenAI 兼容 / GPT-SoVITS / Fish Audio）、
/// 音频格式魔数识别以及 .trdj 角色卡导入导出的综合回归测试。
/// </summary>
public class CustomCharacterAndTtsTests
{
    // 1x1 有效 PNG 字节流（最小合规 PNG，用于图片魔数与位图解码测试）
    private static readonly byte[] MinimalValidPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TuanRadio_CustomCharTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void CustomCharacterStore_SaveLoadAndAssetLifecycle_WorksAndBlocksTraversal()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new CustomCharacterStore(dir);
            var id = CustomCharacterStore.CreateNewCustomId();

            var idleFile = store.ImportAvatarImageBytes(id, "idle", MinimalValidPng);
            var speakingFile = store.ImportAvatarImageBytes(id, "speaking", MinimalValidPng);
            Assert.Equal("idle.png", idleFile);
            Assert.Equal("speaking.png", speakingFile);

            // 路径穿越必须被拦截
            Assert.Null(store.ResolveAssetPath(id, "../characters.json"));
            Assert.Null(store.ResolveAssetPath(id, @"..\evil.png"));
            Assert.Null(store.ResolveAssetPath(id, "sub/idle.png"));
            Assert.NotNull(store.ResolveAssetPath(id, idleFile));

            // 非图片魔数或超限文件必须拒绝
            Assert.Throws<InvalidOperationException>(() =>
                store.ImportAvatarImageBytes(id, "idle", Encoding.UTF8.GetBytes("not an image")));
            Assert.Throws<InvalidOperationException>(() =>
                store.ImportAvatarImageBytes(id, "idle", new byte[CustomCharacterStore.MaxAvatarFileBytes + 1]));

            var profile = new CharacterProfile
            {
                Id = id,
                DisplayName = "小侦探",
                Description = "真相只有一个的推理 DJ",
                VoiceId = "male-qn-qingse",
                PersonalityPrompt = "你是热爱推理的电台主播。",
                IsCustom = true,
                AccentKey = "mark",
                Avatar = new CharacterAvatarConfig
                {
                    Pixelate = true,
                    IdleImageFile = idleFile,
                    SpeakingImageFile = speakingFile
                },
                TtsConfig = new CharacterTtsConfig
                {
                    Engine = TtsEngineKinds.GptSovits,
                    BaseUrl = "http://127.0.0.1:9880",
                    RefAudioPath = @"D:\voices\ref.wav",
                    PromptText = "真相只有一个",
                    PromptLang = "zh",
                    TextLang = "auto",
                    Speed = 1.15,
                    ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(id)
                }
            };

            // 内置 ID 混入时不应被写入自定义文件
            var fakeBuiltIn = CharacterProfile.Presets[0].Clone();
            fakeBuiltIn.IsCustom = true;
            store.SaveAll(new[] { profile, fakeBuiltIn });

            var loaded = store.LoadAll();
            var item = Assert.Single(loaded);
            Assert.Equal(id, item.Id);
            Assert.Equal("小侦探", item.DisplayName);
            Assert.Equal("mark", item.AccentKey);
            Assert.True(item.IsCustom);
            Assert.NotNull(item.Avatar);
            Assert.True(item.Avatar!.Pixelate);
            Assert.Equal("idle.png", item.Avatar.IdleImageFile);
            Assert.Equal("speaking.png", item.Avatar.SpeakingImageFile);
            Assert.NotNull(item.TtsConfig);
            Assert.Equal(TtsEngineKinds.GptSovits, item.TtsConfig!.Engine);
            Assert.Equal(1.15, item.TtsConfig.Speed, 2);

            store.SyncVisualRegistry(loaded);
            Assert.True(CustomCharacterVisualRegistry.TryGet(id, out var visual));
            Assert.True(visual.Pixelate);
            Assert.Equal("mark", visual.AccentKey);
            Assert.Equal(CharacterAccentConverter.GetAccentById("mark", isLight: false),
                CharacterAccentConverter.GetAccentById(id, isLight: false));
            Assert.Equal(CharacterAccentConverter.GetAccentById("mark", isLight: true),
                CharacterAccentConverter.GetAccentById(id, isLight: true));

            store.DeleteCharacterAssets(id);
            Assert.Null(store.ResolveAssetPath(id, idleFile));
        }
        finally
        {
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void DjPixelAvatarView_FrameSelectionAndCenterSquareCrop_BehaveDeterministically()
    {
        Assert.Equal("speak.png", DjPixelAvatarView.SelectCustomFramePath("idle.png", "speak.png", "blink.png", 1, true));
        Assert.Equal("blink.png", DjPixelAvatarView.SelectCustomFramePath("idle.png", "speak.png", "blink.png", 0, true));
        Assert.Equal("idle.png", DjPixelAvatarView.SelectCustomFramePath("idle.png", "speak.png", "blink.png", 0, false));
        Assert.Equal("idle.png", DjPixelAvatarView.SelectCustomFramePath("idle.png", null, null, 2, true));
        Assert.Null(DjPixelAvatarView.SelectCustomFramePath(null, null, null, 0, false));

        var landscape = DjPixelAvatarView.ComputeCenterSquareSourceRect(200, 100);
        Assert.Equal(new Rect(50, 0, 100, 100), landscape);

        var portrait = DjPixelAvatarView.ComputeCenterSquareSourceRect(100, 240);
        Assert.Equal(new Rect(0, 70, 100, 100), portrait);

        // 像素化降采样必须保持宽高比（短边缩至 24px，长边等比并封顶），防止非 1:1 头像压扁
        Assert.Equal(new PixelSize(24, 24), DjPixelAvatarView.ComputePixelatedSize(100, 100));
        Assert.Equal(new PixelSize(43, 24), DjPixelAvatarView.ComputePixelatedSize(1280, 720));
        Assert.Equal(new PixelSize(24, 48), DjPixelAvatarView.ComputePixelatedSize(400, 800));
        Assert.Equal(new PixelSize(256, 24), DjPixelAvatarView.ComputePixelatedSize(10000, 24));
    }

    [AvaloniaFact]
    public void DjPixelAvatarView_RendersCustomOriginalAndPixelatedModesWithoutError()
    {
        var dir = CreateTempDir();
        try
        {
            var imgPath = Path.Combine(dir, "avatar.png");
            File.WriteAllBytes(imgPath, MinimalValidPng);

            var view = new DjPixelAvatarView
            {
                Width = 48,
                Height = 48,
                CharacterId = "custom_render_test",
                CustomImagePath = imgPath,
                PixelateCustomImage = false,
                IsSpeaking = true,
                MouthOpenLevel = 2
            };

            view.Measure(new Size(48, 48));
            view.Arrange(new Rect(0, 0, 48, 48));

            using (var rtb = new RenderTargetBitmap(new PixelSize(48, 48), new Vector(96, 96)))
                rtb.Render(view);

            view.PixelateCustomImage = true;
            using (var rtb2 = new RenderTargetBitmap(new PixelSize(48, 48), new Vector(96, 96)))
                rtb2.Render(view);
        }
        finally
        {
            DjPixelAvatarView.ClearCustomBitmapCache();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void AudioService_DetectTtsAudioExtension_SniffsWavOggFlacAndDefaultsMp3()
    {
        var wav = new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E', 0 };
        var ogg = new byte[] { (byte)'O', (byte)'g', (byte)'g', (byte)'S', 0, 0, 0, 0, 0, 0, 0, 0 };
        var flac = new byte[] { (byte)'f', (byte)'L', (byte)'a', (byte)'C', 0, 0, 0, 0, 0, 0, 0, 0 };
        var mp3 = new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 0, 0, 0, 0 };

        Assert.Equal(".wav", AudioService.DetectTtsAudioExtension(wav));
        Assert.Equal(".ogg", AudioService.DetectTtsAudioExtension(ogg));
        Assert.Equal(".flac", AudioService.DetectTtsAudioExtension(flac));
        Assert.Equal(".mp3", AudioService.DetectTtsAudioExtension(mp3));
        Assert.Equal(".mp3", AudioService.DetectTtsAudioExtension(Array.Empty<byte>()));
    }

    [Fact]
    public void TtsLevelTap_ComputeFloatPeak_HandlesValidAndNonFiniteSamples()
    {
        var samples = new[] { 0.25f, -0.75f, float.NaN, float.PositiveInfinity, 1.5f };
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        Assert.Equal(1f, TtsLevelTap.ComputeFloatPeak(bytes, 0, bytes.Length), 3);

        var quiet = new[] { 0.1f, -0.42f };
        var quietBytes = new byte[quiet.Length * 4];
        Buffer.BlockCopy(quiet, 0, quietBytes, 0, quietBytes.Length);
        Assert.Equal(0.42f, TtsLevelTap.ComputeFloatPeak(quietBytes, 0, quietBytes.Length), 3);

        // 24-bit 有符号 PCM 峰值（-4194304 = -0.5 满幅）
        var pcm24 = new byte[] { 0x00, 0x00, 0xC0 };
        Assert.Equal(0.5f, TtsLevelTap.Compute24BitPeak(pcm24, 0, pcm24.Length), 3);
    }

    [Fact]
    public async Task TtsRouterService_RoutesOpenAiGptSovitsFishAudioAndFallsBackToEdge()
    {
        var capturedRequests = new List<(Uri Uri, string? Auth, string Body)>();
        var nextStatus = HttpStatusCode.OK;
        var nextContentType = "audio/mpeg";
        var nextBody = new byte[] { 0x49, 0x44, 0x33, 0x03 };

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            var body = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "";
            capturedRequests.Add((req.RequestUri!, req.Headers.Authorization?.ToString(), body));
            var resp = new HttpResponseMessage(nextStatus)
            {
                Content = new ByteArrayContent(nextBody)
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(nextContentType);
            return resp;
        });

        var storage = new InMemorySecureStorage();
        await storage.SaveApiKeyAsync("slot_oai", "sk-secret-oai");
        await storage.SaveApiKeyAsync("slot_fish", "fish-secret-key");

        var edgeStub = new StubTtsService(new byte[] { 1, 2, 3, 4 });
        using var http = new HttpClient(handler);
        using var router = new TtsRouterService(http, storage, edgeStub);

        // 1. OpenAI 兼容 TTS
        var oaiAudio = await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "你好电台",
            VoiceId = "female-shaonv",
            IsSleepMode = true,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.OpenAiCompatible,
                BaseUrl = "https://api.siliconflow.cn/v1",
                Model = "FunAudioLLM/CosyVoice2-0.5B",
                Voice = "anna",
                Speed = 1.0,
                ApiKeySlot = "slot_oai"
            }
        });
        Assert.Equal(nextBody, oaiAudio);
        Assert.Equal("https://api.siliconflow.cn/v1/audio/speech", capturedRequests[0].Uri.ToString());
        Assert.Equal("Bearer sk-secret-oai", capturedRequests[0].Auth);
        Assert.Contains("\"model\":\"FunAudioLLM/CosyVoice2-0.5B\"", capturedRequests[0].Body);
        Assert.Contains("\"voice\":\"anna\"", capturedRequests[0].Body);
        Assert.Contains("\"speed\":0.9", capturedRequests[0].Body);

        // 2. GPT-SoVITS v2
        nextContentType = "audio/wav";
        var gsvAudio = await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "真相只有一个",
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.GptSovits,
                BaseUrl = "http://127.0.0.1:9880",
                RefAudioPath = @"D:\ref\detective.wav",
                PromptText = "你好呀",
                PromptLang = "zh",
                TextLang = "zh",
                Speed = 1.1
            }
        });
        Assert.Equal(nextBody, gsvAudio);
        Assert.Equal("http://127.0.0.1:9880/tts", capturedRequests[1].Uri.ToString());
        Assert.Contains("\"ref_audio_path\":\"D:\\\\ref\\\\detective.wav\"", capturedRequests[1].Body);
        Assert.Contains("\"media_type\":\"wav\"", capturedRequests[1].Body);

        // 3. Fish Audio（留空 BaseUrl 默认走官方地址）
        nextContentType = "audio/mpeg";
        var fishAudio = await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "动感超人",
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.FishAudio,
                BaseUrl = "",
                Voice = "ref-model-123",
                ApiKeySlot = "slot_fish"
            }
        });
        Assert.Equal(nextBody, fishAudio);
        Assert.Equal("https://api.fish.audio/v1/tts", capturedRequests[2].Uri.ToString());
        Assert.Equal("Bearer fish-secret-key", capturedRequests[2].Auth);
        Assert.Contains("\"reference_id\":\"ref-model-123\"", capturedRequests[2].Body);

        // 4. 外部失败 + 允许回退 → 平滑回退 Edge TTS 并记录提示
        nextStatus = HttpStatusCode.ServiceUnavailable;
        var fallbackAudio = await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "测试回退",
            VoiceId = "male-qn-qingse",
            AllowFallbackToEdge = true,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.GptSovits,
                BaseUrl = "http://127.0.0.1:9880",
                RefAudioPath = @"D:\ref\test.wav"
            }
        });
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, fallbackAudio);
        Assert.Equal(1, edgeStub.CallCount);
        Assert.False(string.IsNullOrWhiteSpace(router.LastFallbackNotice));

        // 5. 试听模式（AllowFallbackToEdge = false）直接抛错不静默掩盖
        await Assert.ThrowsAsync<HttpRequestException>(() => router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "测试不回退",
            AllowFallbackToEdge = false,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.GptSovits,
                BaseUrl = "http://127.0.0.1:9880",
                RefAudioPath = @"D:\ref\test.wav"
            }
        }));

        // 6. 非法协议、含查询串路径拼接与日志脱敏校验
        Assert.Throws<InvalidOperationException>(() =>
            TtsRouterService.BuildValidatedEndpoint(TtsEngineKinds.OpenAiCompatible, "file:///C:/secret.txt"));
        Assert.Equal("https://tts.example.com/v1/audio/speech?api-version=2",
            TtsRouterService.BuildValidatedEndpoint(TtsEngineKinds.OpenAiCompatible, "https://tts.example.com/v1?api-version=2#frag").ToString());
        Assert.Equal("https://tts.example.com:8443/v1",
            TtsRouterService.SanitizeUrlForLog("https://user:pass@tts.example.com:8443/v1?token=secret#frag"));

        // 7. 草稿显式清空 Key（UseApiKeyOverride=true & ApiKeyOverride=null）不得回查安全存储旧 Key
        nextStatus = HttpStatusCode.OK;
        nextContentType = "audio/mpeg";
        var clearedKeyAudio = await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "无密钥测试",
            UseApiKeyOverride = true,
            ApiKeyOverride = null,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.OpenAiCompatible,
                BaseUrl = "https://api.siliconflow.cn/v1",
                Model = "tts-1",
                Voice = "alloy",
                ApiKeySlot = "slot_oai"
            }
        });
        Assert.Equal(nextBody, clearedKeyAudio);
        Assert.Null(capturedRequests[^1].Auth);
    }

    [Fact]
    public void CharacterCardArchive_ExportStripsSecretsAndPaths_ImportRejectsZipSlip()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new CustomCharacterStore(dir);
            var archiveService = new CharacterCardArchiveService(store);

            var origId = CustomCharacterStore.CreateNewCustomId();
            var idleFile = store.ImportAvatarImageBytes(origId, "idle", MinimalValidPng);
            var speakFile = store.ImportAvatarImageBytes(origId, "speaking", MinimalValidPng);

            var original = new CharacterProfile
            {
                Id = origId,
                DisplayName = "海拉鲁吟游者",
                Description = "伴随风声演奏的电台主播",
                VoiceId = "female-yujie",
                PersonalityPrompt = "你是温柔神秘的奇幻电台主播。",
                IsCustom = true,
                AccentKey = "hiyori",
                Avatar = new CharacterAvatarConfig
                {
                    Pixelate = true,
                    IdleImageFile = idleFile,
                    SpeakingImageFile = speakFile
                },
                TtsConfig = new CharacterTtsConfig
                {
                    Engine = TtsEngineKinds.GptSovits,
                    BaseUrl = "http://user:pass@127.0.0.1:9880/api?key=leak",
                    RefAudioPath = @"C:\Users\secret\Desktop\voice.wav",
                    PromptText = "愿风指引你的方向",
                    PromptLang = "zh",
                    TextLang = "auto",
                    Speed = 1.05,
                    ApiKeySlot = "secret_slot_should_not_export"
                }
            };

            var cardPath = Path.Combine(dir, "bard.trdj");
            archiveService.ExportCard(original, cardPath);
            Assert.True(File.Exists(cardPath));

            // 核查导出的 manifest.json 不含本机路径、URL 凭据或 API Key 槽位
            using (var zip = ZipFile.OpenRead(cardPath))
            {
                var manifestEntry = zip.GetEntry("manifest.json");
                Assert.NotNull(manifestEntry);
                using var reader = new StreamReader(manifestEntry!.Open());
                var rawManifest = reader.ReadToEnd();
                Assert.DoesNotContain(@"C:\Users\secret", rawManifest);
                Assert.DoesNotContain("user:pass", rawManifest);
                Assert.DoesNotContain("key=leak", rawManifest);
                Assert.DoesNotContain("secret_slot_should_not_export", rawManifest);
            }

            // 导入后应分配新 ID、还原头像与像素开关、本机路径强制置空并提示补充参考音
            var imported = archiveService.ImportCard(cardPath);
            Assert.NotEqual(origId, imported.Profile.Id);
            Assert.True(imported.Profile.IsCustom);
            Assert.Equal("海拉鲁吟游者", imported.Profile.DisplayName);
            Assert.Equal("hiyori", imported.Profile.AccentKey);
            Assert.True(imported.Profile.Avatar!.Pixelate);
            Assert.NotNull(store.ResolveAssetPath(imported.Profile.Id, imported.Profile.Avatar.IdleImageFile));
            Assert.NotNull(store.ResolveAssetPath(imported.Profile.Id, imported.Profile.Avatar.SpeakingImageFile));
            Assert.Equal(string.Empty, imported.Profile.TtsConfig!.RefAudioPath);
            Assert.Equal("http://127.0.0.1:9880/api", imported.Profile.TtsConfig.BaseUrl);
            Assert.True(imported.NeedsLocalRefAudio);
            Assert.False(imported.NeedsApiKey);

            // 构造含 Zip Slip 路径穿越的恶意包，导入必须拒绝
            var evilZipPath = Path.Combine(dir, "evil.trdj");
            using (var fs = File.Create(evilZipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var badEntry = zip.CreateEntry("../escape.txt");
                using var w = new StreamWriter(badEntry.Open());
                w.Write("evil");
            }
            Assert.Throws<InvalidOperationException>(() => archiveService.ImportCard(evilZipPath));

            // Windows 风格反斜杠条目与大写 Manifest.json 必须兼容导入
            var winZipPath = Path.Combine(dir, "win-style.trdj");
            using (var fs = File.Create(winZipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var mEntry = zip.CreateEntry("Manifest.json");
                using (var w = new StreamWriter(mEntry.Open()))
                    w.Write("""{"format_version":1,"display_name":"反斜杠测试","avatar":{"pixelate":false,"idle_asset":"assets/idle.png"}}""");
                var imgEntry = zip.CreateEntry(@"assets\idle.png");
                using (var s = imgEntry.Open())
                    s.Write(MinimalValidPng, 0, MinimalValidPng.Length);
            }
            var winImported = archiveService.ImportCard(winZipPath);
            Assert.Equal("反斜杠测试", winImported.Profile.DisplayName);
            Assert.NotNull(store.ResolveAssetPath(winImported.Profile.Id, winImported.Profile.Avatar!.IdleImageFile));

            // format_version <= 0 必须拒绝
            var badVerZipPath = Path.Combine(dir, "bad-ver.trdj");
            using (var fs = File.Create(badVerZipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var mEntry = zip.CreateEntry("manifest.json");
                using (var w = new StreamWriter(mEntry.Open()))
                    w.Write("""{"format_version":0,"display_name":"坏版本"}""");
            }
            Assert.Throws<InvalidOperationException>(() => archiveService.ImportCard(badVerZipPath));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SettingsViewModel_CustomCharacterAndSecureTtsKey_PersistAndReloadCleanly()
    {
        var dir = CreateTempDir();
        try
        {
            var settingsFile = Path.Combine(dir, "settings.json");
            var storage = new InMemorySecureStorage();
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            var llm = new LLMService(http);
            using var router = new TtsRouterService(http, storage, new StubTtsService(Array.Empty<byte>()));

            using var vm1 = new SettingsViewModel(llm, storage, settingsFile, httpClient: http, ttsService: router);
            await vm1.LoadAsync();

            vm1.CreateCustomCharacter();
            var created = Assert.IsType<CharacterProfile>(vm1.SelectedCharacter);
            Assert.True(created.IsCustom);
            Assert.True(vm1.IsEditingCustomCharacter);

            var imgPath = Path.Combine(dir, "hero.png");
            File.WriteAllBytes(imgPath, MinimalValidPng);
            Assert.True(vm1.ApplyCustomAvatarImage("idle", imgPath));

            vm1.CustomCharacterName = "水管工 DJ";
            vm1.CustomCharacterDescription = "活力满满的像素冒险家";
            vm1.CustomCharacterAccentKey = "ren";
            vm1.CustomAvatarPixelate = true;
            vm1.CharacterPersonality = "你充满活力，喜欢用欢快语气报歌。";
            vm1.CharacterTtsEngine = TtsEngineKinds.OpenAiCompatible;
            vm1.CharacterTtsBaseUrl = "https://tts.example.com/v1";
            vm1.CharacterTtsModel = "tts-1";
            vm1.CharacterTtsVoice = "nova";
            vm1.CharacterTtsApiKey = "sk-never-in-json";
            vm1.ExternalTtsFallbackToEdge = false;

            await vm1.SaveCommand.Execute().FirstAsync();
            // 连续二次保存后，自定义主播 ID 仍不得泄漏进 settings.json 的 character_overrides
            await vm1.SaveCommand.Execute().FirstAsync();

            // 确认 API Key 进了安全存储，且绝对没出现在 settings.json 或 characters.json
            var slot = created.TtsConfig!.ApiKeySlot;
            Assert.Equal("sk-never-in-json", await storage.GetApiKeyAsync(slot));
            var savedSettingsJson = File.ReadAllText(settingsFile);
            Assert.DoesNotContain("sk-never-in-json", savedSettingsJson);
            Assert.DoesNotContain("sk-never-in-json", File.ReadAllText(Path.Combine(dir, "characters.json")));
            using (var doc = JsonDocument.Parse(savedSettingsJson))
            {
                var overridesEl = doc.RootElement.GetProperty("character_overrides");
                Assert.False(overridesEl.TryGetProperty(created.Id, out _));
            }
            Assert.False(router.FallbackToEdgeEnabled);

            // 全新实例重新加载：自定义主播、选中态、像素开关与 TTS 配置完整恢复
            using var vm2 = new SettingsViewModel(llm, storage, settingsFile, httpClient: http, ttsService: router);
            await vm2.LoadAsync();

            Assert.Equal(created.Id, vm2.SelectedCharacterId);
            Assert.NotNull(vm2.SelectedCharacter);
            Assert.Equal("水管工 DJ", vm2.SelectedCharacter!.DisplayName);
            Assert.Equal("ren", vm2.CustomCharacterAccentKey);
            Assert.True(vm2.CustomAvatarPixelate);
            Assert.Equal(TtsEngineKinds.OpenAiCompatible, vm2.CharacterTtsEngine);
            Assert.Equal("nova", vm2.CharacterTtsVoice);
            Assert.False(vm2.ExternalTtsFallbackToEdge);

            // 删除当前生效自定义主播：清理目录与安全存储密钥，并自动切回内置默认主播
            await vm2.DeleteCustomCharacterCommand.Execute().FirstAsync();
            Assert.DoesNotContain(vm2.Characters, c => c.Id == created.Id);
            Assert.Equal(CharacterProfile.Presets[0].Id, vm2.SelectedCharacterId);
            Assert.Null(await storage.GetApiKeyAsync(slot));
        }
        finally
        {
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task DJService_GenerateSpeechAsync_ForwardsCustomTtsConfigThroughRouter()
    {
        Uri? requestedUri = null;
        string? requestedBody = null;
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            requestedUri = req.RequestUri;
            requestedBody = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "";
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E' })
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            return resp;
        });

        using var http = new HttpClient(handler);
        var llm = new LLMService(http);
        using var router = new TtsRouterService(http, new InMemorySecureStorage(), new StubTtsService(Array.Empty<byte>()));
        var dj = new DJService(llm, router);
        dj.Initialize(new DJProfile
        {
            Id = "custom_dj_test",
            Name = "小新",
            VoiceId = "male-qn-qingse",
            TtsEnabled = true,
            TtsConfig = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.GptSovits,
                BaseUrl = "http://127.0.0.1:9880",
                RefAudioPath = @"D:\voices\shinchan.wav",
                PromptText = "动感光波",
                PromptLang = "zh",
                TextLang = "zh"
            }
        });

        var audio = await dj.GenerateSpeechAsync("大姐姐，这首歌很好听哦 [happy]");
        Assert.NotNull(audio);
        Assert.Equal(".wav", AudioService.DetectTtsAudioExtension(audio!));
        Assert.Equal("http://127.0.0.1:9880/tts", requestedUri?.ToString());
        using var doc = JsonDocument.Parse(requestedBody!);
        Assert.Equal("大姐姐，这首歌很好听哦", doc.RootElement.GetProperty("text").GetString());
        Assert.DoesNotContain("[happy]", requestedBody);
    }

    [Fact]
    public async Task SettingsViewModel_ExternalTtsPreview_SurfacesExactValidationMessage()
    {
        var dir = CreateTempDir();
        try
        {
            var settingsFile = Path.Combine(dir, "settings.json");
            var storage = new InMemorySecureStorage();
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            var llm = new LLMService(http);
            using var router = new TtsRouterService(http, storage, new StubTtsService(Array.Empty<byte>()));
            var audioMock = new Moq.Mock<IAudioService>();
            audioMock.SetupGet(x => x.TtsError).Returns(Observable.Never<string>());

            using var vm = new SettingsViewModel(llm, storage, settingsFile, httpClient: http, ttsService: router, audioService: audioMock.Object);
            await vm.LoadAsync();

            vm.CreateCustomCharacter();
            vm.CharacterTtsEngine = TtsEngineKinds.GptSovits;
            vm.CharacterTtsBaseUrl = "http://127.0.0.1:9880";
            vm.CharacterTtsRefAudioPath = ""; // 故意留空触发配置校验错误

            await vm.PreviewVoiceCommand.Execute().FirstAsync();

            Assert.Contains("ref_audio_path", vm.VoicePreviewStatus);
        }
        finally
        {
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [AvaloniaFact]
    public void SettingsView_PageHost_ShowsCustomEditorAndCharacterPickerUsesScrollViewer()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, Width = 943, Height = 893, IsExplicitExit = true };
            window.Show();

            // CharacterPicker 必须由 ScrollViewer 包裹以容纳多自定义主播
            vm.IsCharacterPickerOpen = true;
            Dispatcher.UIThread.RunJobs();
            var picker = window.FindDescendantOfType<CharacterPicker>();
            Assert.NotNull(picker);
            var scroll = picker!.FindDescendantOfType<ScrollViewer>();
            Assert.NotNull(scroll);
            Assert.True(scroll!.MaxHeight > 0);
            vm.IsCharacterPickerOpen = false;

            // Settings PageHost：新建自定义主播后展示自定义编辑卡、音调语速滑块与默认折叠的外部语音面板
            vm.IsSettingsOpen = true;
            vm.SettingsVM.TabIndex = 2;
            Dispatcher.UIThread.RunJobs();

            var settingsView = window.FindDescendantOfType<SettingsView>()!;
            var customCard = settingsView.FindControl<Border>("CustomCharacterEditorCard")!;
            Assert.False(customCard.IsVisible);
            var prosodyCard = settingsView.FindControl<Border>("EdgeProsodyCard")!;
            Assert.True(prosodyCard.IsVisible);
            var pitchSlider = settingsView.FindControl<Slider>("EdgePitchSlider")!;
            var rateSlider = settingsView.FindControl<Slider>("EdgeRateSlider")!;
            pitchSlider.Value = 4;
            rateSlider.Value = -15;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, vm.SettingsVM.CharacterEdgePitchHz);
            Assert.Equal(-15, vm.SettingsVM.CharacterEdgeRatePct);
            vm.SettingsVM.ResetEdgeProsody();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, pitchSlider.Value);
            Assert.Equal(0, rateSlider.Value);

            vm.SettingsVM.CreateCustomCharacter();
            Dispatcher.UIThread.RunJobs();

            Assert.True(customCard.IsVisible);
            var externalExpander = settingsView.FindControl<Expander>("ExternalTtsExpander")!;
            Assert.True(externalExpander.IsVisible);
            Assert.False(vm.SettingsVM.IsExternalTtsExpanded);
            Assert.NotNull(settingsView.FindControl<ToggleSwitch>("CustomAvatarPixelateToggle"));
            Assert.NotNull(settingsView.FindControl<ComboBox>("CustomTtsEngineCombo"));
            Assert.NotNull(settingsView.FindControl<Button>("TtsPresetSiliconFlowButton"));
            Assert.NotNull(settingsView.FindControl<Button>("TtsPresetFishFreeButton"));
            Assert.NotNull(settingsView.FindControl<Button>("AvatarPreviewToggleButton"));
            Assert.NotNull(settingsView.FindControl<TextBlock>("AvatarPreviewStateText"));
            Assert.NotNull(settingsView.FindControl<Button>("CopySpeakingPromptButton"));
            Assert.NotNull(settingsView.FindControl<Button>("CopyBlinkPromptButton"));
            Assert.NotNull(settingsView.FindControl<TextBlock>("AvatarPromptCopyStatusText"));

            // 点一下 Fish Audio 免费档预设自动展开外部语音并隐藏 Edge 音调卡
            vm.SettingsVM.ApplyTtsPreset("fish_free");
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.SettingsVM.IsExternalTtsExpanded);
            Assert.False(prosodyCard.IsVisible);
            vm.SettingsVM.ApplyTtsPreset("edge");
            Dispatcher.UIThread.RunJobs();
            Assert.True(prosodyCard.IsVisible);

            var avatarPreview = settingsView.FindControl<DjPixelAvatarView>("CustomAvatarPreview")!;
            vm.SettingsVM.ToggleAvatarPreview();
            vm.SettingsVM.NotifyAvatarPromptCopied("speaking");
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.SettingsVM.IsPreviewingAvatarAnimation);
            Assert.True(vm.SettingsVM.HasAvatarPromptCopyStatus);
            Assert.True(avatarPreview.MouthOpenLevel >= 1);
            Assert.True(avatarPreview.IsSpeaking);

            // 多帧 Expander 展开、头像预览开启后关闭/重开设置弹层应自动收起、停止试看并清空内联复制提示
            vm.SettingsVM.IsMultiFrameAvatarExpanded = true;
            vm.IsSettingsOpen = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.SettingsVM.IsPreviewingAvatarAnimation);
            Assert.False(vm.SettingsVM.HasAvatarPromptCopyStatus);
            Assert.Equal(0, avatarPreview.MouthOpenLevel);
            Assert.False(avatarPreview.IsBlinking);

            vm.IsSettingsOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.SettingsVM.IsMultiFrameAvatarExpanded);
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            CustomCharacterVisualRegistry.Clear();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void AvatarFramePrompts_BilingualAndCopyNotificationUpdatesOnLanguageSwitch()
    {
        var dir = CreateTempDir();
        try
        {
            AppLanguage.Apply("zh");
            var zhSpeaking = SettingsViewModel.GetAvatarFrameGenerationPrompt("speaking");
            var zhBlink = SettingsViewModel.GetAvatarFrameGenerationPrompt("blink");
            Assert.Contains("张嘴", zhSpeaking);
            Assert.Contains("眨眼", zhBlink);
            Assert.NotEqual(zhSpeaking, zhBlink);

            AppLanguage.Apply("en");
            var enSpeaking = SettingsViewModel.GetAvatarFrameGenerationPrompt("speaking");
            var enBlink = SettingsViewModel.GetAvatarFrameGenerationPrompt("blink");
            Assert.Contains("mouth", enSpeaking, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("blink", enBlink, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(enSpeaking, enBlink);

            var settingsFile = Path.Combine(dir, "settings.json");
            var storage = new InMemorySecureStorage();
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            using var vm = new SettingsViewModel(new LLMService(http), storage, settingsFile, httpClient: http);

            var cardStatusBefore = vm.CharacterCardStatus;
            vm.NotifyAvatarPromptCopied("blink");
            Assert.True(vm.HasAvatarPromptCopyStatus);
            Assert.Contains("blink", vm.AvatarPromptCopyStatus, StringComparison.OrdinalIgnoreCase);
            // 内联复制提示不覆盖顶部角色卡状态
            Assert.Equal(cardStatusBefore, vm.CharacterCardStatus);

            AppLanguage.Apply("zh");
            Assert.Contains("眨眼帧", vm.AvatarPromptCopyStatus);

            vm.ClearAvatarPromptCopyStatus();
            Assert.False(vm.HasAvatarPromptCopyStatus);
            Assert.Equal(string.Empty, vm.AvatarPromptCopyStatus);
        }
        finally
        {
            AppLanguage.Apply("zh");
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SettingsViewModel_AvatarPreview_RespectsConfiguredFramesAndAutoStops()
    {
        var dir = CreateTempDir();
        try
        {
            AppLanguage.Apply("zh");
            var settingsFile = Path.Combine(dir, "settings.json");
            var storage = new InMemorySecureStorage();
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            using var vm = new SettingsViewModel(new LLMService(http), storage, settingsFile, httpClient: http);
            await vm.LoadAsync();
            vm.TabIndex = 2;
            vm.CreateCustomCharacter();

            // 1. 未传图片（默认复古麦克风）：支持试看且仅报 张嘴/待机
            Assert.True(vm.CanPreviewAvatarAnimation);
            Assert.False(vm.IsPreviewingAvatarAnimation);
            Assert.Equal("试看", vm.AvatarPreviewButtonText);

            vm.ToggleAvatarPreview();
            Assert.True(vm.IsPreviewingAvatarAnimation);
            Assert.Equal("停止", vm.AvatarPreviewButtonText);
            Assert.Equal("张嘴", vm.AvatarPreviewStateLabel);

            // 2. 仅上传待机图（无张嘴/眨眼帧）：不可试看并自动停止正在运行的试看
            var idleImg = Path.Combine(dir, "idle.png");
            var blinkImg = Path.Combine(dir, "blink.png");
            var speakImg = Path.Combine(dir, "speak.png");
            File.WriteAllBytes(idleImg, MinimalValidPng);
            File.WriteAllBytes(blinkImg, MinimalValidPng);
            File.WriteAllBytes(speakImg, MinimalValidPng);

            Assert.True(vm.ApplyCustomAvatarImage("idle", idleImg));
            Assert.False(vm.CanPreviewAvatarAnimation);
            Assert.False(vm.IsPreviewingAvatarAnimation);
            Assert.Contains("上传张嘴帧或眨眼帧", vm.AvatarPreviewTooltip);
            vm.StartAvatarPreview();
            Assert.False(vm.IsPreviewingAvatarAnimation);

            // 3. 仅配眨眼帧（无张嘴帧）：点击试看即刻起播眨眼帧，且全程不误标 张嘴
            Assert.True(vm.ApplyCustomAvatarImage("blink", blinkImg));
            Assert.True(vm.CanPreviewAvatarAnimation);
            vm.ToggleAvatarPreview();
            Assert.True(vm.IsPreviewingAvatarAnimation);
            Assert.True(vm.PreviewAvatarIsBlinking);
            Assert.Equal("眨眼", vm.AvatarPreviewStateLabel);
            for (var i = 0; i < 10; i++)
            {
                vm.AdvanceAvatarPreviewStep();
                Assert.NotEqual("张嘴", vm.AvatarPreviewStateLabel);
            }

            // 清除眨眼帧后仅剩单张待机图，自动停止试看
            vm.ClearCustomAvatarSlot("blink");
            Assert.False(vm.CanPreviewAvatarAnimation);
            Assert.False(vm.IsPreviewingAvatarAnimation);

            // 4. 配齐张嘴+眨眼帧：轮播覆盖 张嘴 / 眨眼 / 待机 三态
            Assert.True(vm.ApplyCustomAvatarImage("speaking", speakImg));
            Assert.True(vm.ApplyCustomAvatarImage("blink", blinkImg));
            vm.ToggleAvatarPreview();
            var sawTalk = vm.AvatarPreviewStateLabel == "张嘴";
            var sawBlink = vm.AvatarPreviewStateLabel == "眨眼";
            var sawIdle = vm.AvatarPreviewStateLabel == "待机";
            for (var i = 0; i < 12; i++)
            {
                vm.AdvanceAvatarPreviewStep();
                sawTalk |= vm.AvatarPreviewStateLabel == "张嘴";
                sawBlink |= vm.AvatarPreviewStateLabel == "眨眼";
                sawIdle |= vm.AvatarPreviewStateLabel == "待机";
            }
            Assert.True(sawTalk && sawBlink && sawIdle);

            // 切出主播页签应自动停止并复位
            vm.TabIndex = 0;
            Assert.False(vm.IsPreviewingAvatarAnimation);
            Assert.Equal(0, vm.PreviewAvatarMouthLevel);
            Assert.False(vm.PreviewAvatarIsBlinking);
            Assert.False(vm.PreviewAvatarIsSpeaking);
            Assert.Equal("试看", vm.AvatarPreviewButtonText);

            // 切回主播页签重新开始后，切换编辑角色也应自动停止
            vm.TabIndex = 2;
            vm.ToggleAvatarPreview();
            Assert.True(vm.IsPreviewingAvatarAnimation);
            vm.SelectedCharacter = vm.Characters[0];
            Assert.False(vm.IsPreviewingAvatarAnimation);
            Assert.Equal(0, vm.PreviewAvatarMouthLevel);
            Assert.False(vm.PreviewAvatarIsBlinking);
        }
        finally
        {
            AppLanguage.Apply("zh");
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SettingsViewModel_ExportCharacterCard_AndDefaultAvatarSummary_AreConciseAndBilingual()
    {
        var dir = CreateTempDir();
        try
        {
            AppLanguage.Apply("zh");
            var settingsFile = Path.Combine(dir, "settings.json");
            var storage = new InMemorySecureStorage();
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            using var vm = new SettingsViewModel(new LLMService(http), storage, settingsFile, httpClient: http);

            vm.CreateCustomCharacter();
            vm.CustomCharacterName = "马里奥";

            Assert.Equal("使用默认头像", vm.CustomAvatarSummary);

            var cardPath = Path.Combine(dir, "mario.trdj");
            Assert.True(vm.ExportCharacterCard(cardPath));
            Assert.True(File.Exists(cardPath));
            Assert.Equal("已导出角色卡「马里奥」。", vm.CharacterCardStatus);

            AppLanguage.Apply("en");
            Assert.Equal("Default avatar", vm.CustomAvatarSummary);
            Assert.Equal("Exported character card \"马里奥\".", vm.CharacterCardStatus);
        }
        finally
        {
            AppLanguage.Apply("zh");
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TtsRouterService_EmptyExternalAudio_ThrowsTypedEmptyAudioException()
    {
        var handler = new StubHttpHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
            return Task.FromResult(resp);
        });

        using var http = new HttpClient(handler);
        using var router = new TtsRouterService(http, new InMemorySecureStorage(), new StubTtsService(Array.Empty<byte>()));

        // 不回退 Edge 时异常原样抛出：必须是专用类型，失败提示才能显示"语音服务没有返回音频"
        // 而不是落入"AI 服务异常"兜底
        var ex = await Assert.ThrowsAsync<TtsEmptyAudioException>(() => router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "你好",
            AllowFallbackToEdge = false,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.OpenAiCompatible,
                BaseUrl = "https://example.com/v1"
            }
        }));
        Assert.Equal(ApiFailureKind.InvalidResponse, ApiFailureInfo.FromException(ex).Kind);
    }

    [Fact]
    public async Task TtsRouterService_FishAudioModelHeader_SendsWhenConfiguredAndRejectsInvalidChars()
    {
        string? capturedModelHeader = null;
        bool capturedHasModelHeader = false;
        var handler = new StubHttpHandler((req, _) =>
        {
            capturedHasModelHeader = req.Headers.TryGetValues("model", out var vals);
            capturedModelHeader = vals?.FirstOrDefault();
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x49, 0x44, 0x33, 0x03 })
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
            return Task.FromResult(resp);
        });

        using var http = new HttpClient(handler);
        using var router = new TtsRouterService(http, new InMemorySecureStorage(), new StubTtsService(Array.Empty<byte>()));

        // 1. 指定免费档 s3-pro-free 时必须通过 HTTP Header "model" 透传
        await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "你好",
            AllowFallbackToEdge = false,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.FishAudio,
                Model = "s3-pro-free",
                Voice = "ref-123"
            }
        });
        Assert.True(capturedHasModelHeader);
        Assert.Equal("s3-pro-free", capturedModelHeader);

        // 2. Model 留空时不发送 model 头（兼容自建 Fish Speech）
        await router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "你好",
            AllowFallbackToEdge = false,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.FishAudio,
                BaseUrl = "http://127.0.0.1:8080",
                Model = ""
            }
        });
        Assert.False(capturedHasModelHeader);

        // 3. 包含非 ASCII 字符时直接抛明确校验错误
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = "你好",
            AllowFallbackToEdge = false,
            CustomTts = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.FishAudio,
                Model = "非法模型"
            }
        }));
    }

    [Fact]
    public async Task SettingsViewModel_TtsPresetsAndSiliconFlowKeyReuse_AutoFillAndPersistProsody()
    {
        var dir = CreateTempDir();
        try
        {
            var settingsFile = Path.Combine(dir, "settings.json");
            var storage = new InMemorySecureStorage();
            // 模拟真实槽位：先通过 AI 服务页保存硅基流动密钥，再在新实例的自定义主播中一键复用
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            using var router = new TtsRouterService(http, storage, new StubTtsService(Array.Empty<byte>()));
            using (var setupVm = new SettingsViewModel(new LLMService(http), storage, settingsFile, httpClient: http, ttsService: router))
            {
                await setupVm.LoadAsync();
                setupVm.ApplyLlmPresetCommand.Execute("siliconflow").Subscribe();
                setupVm.ApiKey = "sk-sf-from-llm";
                await setupVm.SaveCommand.Execute().FirstAsync();
            }

            using var vm = new SettingsViewModel(new LLMService(http), storage, settingsFile, httpClient: http, ttsService: router);
            await vm.LoadAsync();

            vm.CreateCustomCharacter();
            Assert.False(vm.IsExternalTtsExpanded);

            // 1. 硅基流动预设：自动填 URL/模型/默认音色，支持一键复用 AI 服务里的硅基流动 Key
            vm.ApplyTtsPreset("siliconflow");
            Assert.Equal(TtsEngineKinds.OpenAiCompatible, vm.CharacterTtsEngine);
            Assert.Equal("https://api.siliconflow.cn/v1", vm.CharacterTtsBaseUrl);
            Assert.Equal("FunAudioLLM/CosyVoice2-0.5B", vm.CharacterTtsModel);
            Assert.Equal("FunAudioLLM/CosyVoice2-0.5B:anna", vm.CharacterTtsVoice);
            Assert.True(vm.IsSiliconFlowCosyVoiceContext);
            Assert.True(vm.ShowExternalTtsModelField);
            Assert.True(vm.HasExternalTtsPresetHint);

            await vm.ReuseSiliconFlowApiKeyAsync();
            Assert.Equal("sk-sf-from-llm", vm.CharacterTtsApiKey);

            // 2. Fish Audio 免费档预设：自动填 s3-pro-free 并开放模型框
            vm.ApplyTtsPreset("fish_free");
            Assert.Equal(TtsEngineKinds.FishAudio, vm.CharacterTtsEngine);
            Assert.Equal(TtsRouterService.DefaultFishAudioBaseUrl, vm.CharacterTtsBaseUrl);
            Assert.Equal("s3-pro-free", vm.CharacterTtsModel);
            Assert.True(vm.ShowExternalTtsModelField);

            // 3. 本地 Kokoro / GPT-SoVITS 预设与切回 Edge
            vm.ApplyTtsPreset("kokoro_local");
            Assert.Equal("http://127.0.0.1:8880/v1", vm.CharacterTtsBaseUrl);
            Assert.Equal("kokoro", vm.CharacterTtsModel);

            vm.ApplyTtsPreset("gpt_sovits_local");
            Assert.Equal(TtsEngineKinds.GptSovits, vm.CharacterTtsEngine);
            Assert.Equal("http://127.0.0.1:9880", vm.CharacterTtsBaseUrl);
            Assert.False(vm.ShowExternalTtsModelField);

            vm.ApplyTtsPreset("edge");
            vm.CharacterEdgePitchHz = -4;
            vm.CharacterEdgeRatePct = 15;
            await vm.SaveCommand.Execute().FirstAsync();

            // 4. 导出/导入角色卡保留 EdgePitchHz / EdgeRatePct（自定义与内置主播均生效）
            var cardPath = Path.Combine(dir, "prosody.trdj");
            Assert.True(vm.ExportCharacterCard(cardPath));
            var store = new CustomCharacterStore(dir);
            var imported = new CharacterCardArchiveService(store).ImportCard(cardPath);
            Assert.Equal(-4, imported.Profile.TtsConfig!.EdgePitchHz);
            Assert.Equal(15, imported.Profile.TtsConfig!.EdgeRatePct);

            // 内置主播调音调/语速后导出角色卡同样保留
            vm.SelectedCharacter = vm.Characters.First(c => !c.IsCustom);
            vm.CharacterEdgePitchHz = 6;
            vm.CharacterEdgeRatePct = -20;
            var builtInCardPath = Path.Combine(dir, "builtin-prosody.trdj");
            Assert.True(vm.ExportCharacterCard(builtInCardPath));
            var importedBuiltIn = new CharacterCardArchiveService(store).ImportCard(builtInCardPath);
            Assert.Equal(6, importedBuiltIn.Profile.TtsConfig!.EdgePitchHz);
            Assert.Equal(-20, importedBuiltIn.Profile.TtsConfig!.EdgeRatePct);
        }
        finally
        {
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SettingsViewModel_SiliconFlowReuse_RefreshesOnTabReturnAndGuardsCharacterSwitch()
    {
        var dir = CreateTempDir();
        try
        {
            var settingsFile = Path.Combine(dir, "settings.json");
            var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var storage = new DelayedSlotSecureStorage("llm.preset.siliconflow", gate.Task);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            using var router = new TtsRouterService(http, storage, new StubTtsService(Array.Empty<byte>()));
            using var vm = new SettingsViewModel(new LLMService(http), storage, settingsFile, httpClient: http, ttsService: router);
            await vm.LoadAsync();

            // 1. 异步复用期间切换主播：返回后绝不可把硅基流动 Key 误填到新主播
            vm.CreateCustomCharacter();
            var charA = vm.SelectedCharacter!;
            vm.ApplyTtsPreset("siliconflow");

            var reuseTask = vm.ReuseSiliconFlowApiKeyAsync();
            vm.CreateCustomCharacter();
            var charB = vm.SelectedCharacter!;
            Assert.NotEqual(charA.Id, charB.Id);
            vm.ApplyTtsPreset("fish_free");

            gate.SetResult("sk-sf-delayed");
            await reuseTask;
            Assert.Equal(string.Empty, vm.CharacterTtsApiKey);

            // 2. 在 Tab 0 填完硅基流动 AI Key 后切回 Tab 2，CanReuseSiliconFlowLlmKey 必须自动刷新为 true
            vm.SelectedCharacter = charA;
            vm.ApplyTtsPreset("siliconflow");
            vm.TabIndex = 0;
            vm.ApplyLlmPresetCommand.Execute("siliconflow").Subscribe();
            vm.ApiKey = "sk-sf-fresh-from-tab0";
            vm.TabIndex = 2;
            Assert.True(vm.CanReuseSiliconFlowLlmKey);
        }
        finally
        {
            CustomCharacterVisualRegistry.Clear();
            TryDeleteDir(dir);
        }
    }

    private sealed class DelayedSlotSecureStorage : ISecureStorage
    {
        private readonly string _delayedSlot;
        private readonly Task<string?> _delayedTask;
        private readonly Dictionary<string, string> _data = new(StringComparer.OrdinalIgnoreCase);

        public DelayedSlotSecureStorage(string delayedSlot, Task<string?> delayedTask)
        {
            _delayedSlot = delayedSlot;
            _delayedTask = delayedTask;
        }

        public Task SaveApiKeyAsync(string service, string apiKey)
        {
            _data[service] = apiKey;
            return Task.CompletedTask;
        }

        public Task<string?> GetApiKeyAsync(string service)
        {
            if (string.Equals(service, _delayedSlot, StringComparison.OrdinalIgnoreCase))
                return _delayedTask;
            return Task.FromResult(_data.TryGetValue(service, out var val) ? val : null);
        }

        public void DeleteApiKey(string service) => _data.Remove(service);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class StubTtsService : ITtsService
    {
        private readonly byte[] _result;
        public int CallCount { get; private set; }
        public StubTtsService(byte[] result) => _result = result;

        public Task<byte[]> SynthesizeAsync(string text, string voiceId, string emotion = "neutral")
            => SynthesizeAsync(text, voiceId, emotion, CancellationToken.None);

        public Task<byte[]> SynthesizeAsync(string text, string voiceId, string emotion, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_result);
        }

        public Task<IReadOnlyList<VoiceOption>> GetVoicesAsync()
            => Task.FromResult<IReadOnlyList<VoiceOption>>(Array.Empty<VoiceOption>());
    }

    private sealed class InMemorySecureStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.OrdinalIgnoreCase);

        public Task SaveApiKeyAsync(string service, string apiKey)
        {
            _data[service] = apiKey;
            return Task.CompletedTask;
        }

        public Task<string?> GetApiKeyAsync(string service)
            => Task.FromResult(_data.TryGetValue(service, out var val) ? val : null);

        public void DeleteApiKey(string service)
        {
            _data.Remove(service);
        }
    }
}
