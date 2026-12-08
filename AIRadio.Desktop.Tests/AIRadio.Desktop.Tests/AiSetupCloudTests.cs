using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Moq;
using System.Reactive.Linq;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 「免费开启 AI DJ」向导的云端路线：Key 形态识别、出厂默认、一键领取的验证与保存。
// 测试里的 Key 字面量是按智谱「id.secret」形态编的占位串，不是真实凭据。
public class AiSetupCloudTests : IDisposable
{
    // 32 位 + 点 + 16 位，符合形态规则；仅占位用
    private const string FakeKey = "0123456789abcdef0123456789abcdef.Fedcba9876543210";
    private const string FreeBaseUrl = "https://open.bigmodel.cn/api/paas/v4";

    private readonly Mock<ILLMService> _mockLlm = new();
    // 替身的「当前运行配置」：向导失败时按它回滚
    private LLMConfig _runningConfig = new();
    private Dictionary<string, string> _slots = new(StringComparer.Ordinal);
    // 在 ResetStorage() 内赋值，构造函数看不到
    private Mock<ISecureStorage> _mockStorage = null!;
    private readonly List<string> _openedUrls = new();
    private readonly string _dir;

    public AiSetupCloudTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        ResetStorage();
        _mockLlm.Setup(x => x.Configure(It.IsAny<LLMConfig>())).Callback<LLMConfig>(c => _runningConfig = c);
        _mockLlm.SetupGet(x => x.CurrentConfig).Returns(() => _runningConfig);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // 内存版凭据库。多场景共用的测试在每个场景前重建：保存时镜像进旧单槽「llm」的 Key
    // 会被后续场景按既有的迁移回退逻辑取用，串场景
    private void ResetStorage()
    {
        _slots = new Dictionary<string, string>(StringComparer.Ordinal);
        _mockStorage = new Mock<ISecureStorage>();
        _mockStorage.Setup(s => s.GetApiKeyAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => _slots.TryGetValue(key, out var val) ? val : null);
        _mockStorage.Setup(s => s.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string key, string val) =>
            {
                _slots[key] = val;
                return Task.CompletedTask;
            });
        _mockStorage.Setup(s => s.DeleteApiKey(It.IsAny<string>()))
            .Callback((string key) => _slots.Remove(key));
    }

    private string SettingsFile(string name = "settings.json")
    {
        Directory.CreateDirectory(_dir);
        return Path.Combine(_dir, name);
    }

    private SettingsViewModel CreateVm(string settingsFile)
        => new(_mockLlm.Object, _mockStorage.Object, settingsFile, openExternalUrl: _openedUrls.Add);

    private void SetupChatReply(string reply)
        => _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reply);

    private LLMConfig LastConfigure()
        => _mockLlm.Invocations
            .Where(i => i.Method.Name == nameof(ILLMService.Configure))
            .Select(i => (LLMConfig)i.Arguments[0]!)
            .Last();

    private bool WasConfiguredWith(string model)
        => _mockLlm.Invocations.Any(i => i.Method.Name == nameof(ILLMService.Configure)
            && ((LLMConfig)i.Arguments[0]!).Model == model);

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef.Fedcba9876543210", true)]
    [InlineData("  0123456789abcdef0123456789abcdef.Fedcba9876543210\r\n", true)]
    [InlineData("3.14159", false)]                                   // 普通小数
    [InlineData("v1.4", false)]                                      // 版本号
    [InlineData("sk-proj-abcdefghijklmnopqrstuvwx", false)]          // 别家 Key：没有分段点
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.abc", false)] // 两个点
    [InlineData("这是刚复制的 0123456789abcdef0123456789abcdef.Fedcba9876543210 一句话", false)] // 夹在句子里
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LooksLikeCloudApiKey_MatchesOnlyKeyShapedText(string? text, bool expected)
        => Assert.Equal(expected, SettingsViewModel.LooksLikeCloudApiKey(text));

    [Fact]
    public void Catalog_FreeModelIsFirstForZhipu_AndOnlyZhipuCarriesTheFreeMark()
    {
        var zhipu = LlmProviderCatalog.FindPreset(LlmProviderCatalog.FreeCloudPresetId)!;
        var openAi = LlmProviderCatalog.FindEndpoint(zhipu, LlmProviderCatalog.FreeCloudEndpointId)!;

        Assert.Equal("glm-4-flash", openAi.Models[0]);
        Assert.Equal("glm-4.7-flash", openAi.Models[1]);
        Assert.True(openAi.IsFreeModel("glm-4-flash"));
        Assert.True(openAi.IsFreeModel("glm-4.7-flash"));
        // 非免费/下线型号不在免费清单内；关思考白名单也与免费清单解耦（glm-4-flash 不注入 thinking）
        Assert.False(openAi.IsFreeModel("glm-4.7"));
        Assert.False(openAi.IsFreeModel("glm-4.5-flash"));
        Assert.False(LlmProviderCatalog.ShouldDisableThinking(FreeBaseUrl, "glm-4-flash"));
        Assert.True(LlmProviderCatalog.ShouldDisableThinking(FreeBaseUrl, "glm-4.7-flash"));
        // 免费 Key 不能走 Coding Plan 端点：向导钉的端点属于默认计费域
        Assert.Equal("", LlmProviderCatalog.ResolveCredentialDomain(LlmProviderCatalog.FreeCloudEndpointId));
        Assert.True(zhipu.HasFreeModel);
        Assert.Equal(new[] { "zhipu" }, LlmProviderCatalog.All.Where(p => p.HasFreeModel).Select(p => p.Id));
        // 可选参数留在末尾：其余端点一律不带免费清单
        Assert.All(LlmProviderCatalog.All.SelectMany(p => p.Endpoints).Where(e => e != openAi),
            e => Assert.True(e.FreeModels is null or { Count: 0 }, e.Id));
    }

    [Fact]
    public async Task IsAiConfigured_StartsTrue_NoGuidanceFlashBeforeLoad()
    {
        using var vm = CreateVm(SettingsFile());

        // 加载完成前按「已配置」处理：引导入口不会在加载窗口期闪现
        Assert.True(vm.IsAiConfigured);
        Assert.False(vm.ShowAiSetupCard);

        await vm.LoadAsync();

        Assert.False(vm.IsAiConfigured);
        Assert.True(vm.ShowAiSetupCard);
        Assert.True(vm.IsCloudSetupIdle);
    }

    [Fact]
    public async Task FreshInstall_LoadAsync_SelectsFreeCloudPresetSilently()
    {
        var file = SettingsFile();
        using var vm = CreateVm(file);

        await vm.LoadAsync();

        // 出厂即落在智谱免费模型上，用户只需粘贴 Key
        Assert.Equal("zhipu", vm.ActivePresetId);
        Assert.Equal("openai", vm.SelectedEndpointId);
        Assert.Equal("openai", vm.SelectedProvider);
        Assert.Equal(FreeBaseUrl, vm.BaseUrl);
        Assert.Equal("glm-4-flash", vm.Model);
        Assert.Equal(string.Empty, vm.ApiKey);
        // 静默：引导由向导卡片承担，不占页底状态条
        Assert.Equal(string.Empty, vm.StatusMessage);
        // 只改表单：不产生任何凭据写入
        Assert.Empty(_slots);
    }

    [Fact]
    public async Task ExistingSettingsWithEmptyLlmFields_LoadAsync_SelectsFreeCloudPreset()
    {
        // 用过播放器其它功能、从未配置大模型：设置文件里只有保存时带出的空 LLM 字段
        var file = SettingsFile();
        await File.WriteAllTextAsync(file,
            "{\"llm_provider\":\"openai\",\"llm_base_url\":\"\",\"llm_model\":\"\",\"llm_active_preset\":\"custom\",\"theme_mode\":\"dark\"}");
        using var vm = CreateVm(file);

        await vm.LoadAsync();

        Assert.Equal("zhipu", vm.ActivePresetId);
        Assert.Equal("glm-4-flash", vm.Model);
        Assert.Equal("dark", vm.SelectedThemeMode);
    }

    [Fact]
    public async Task ConfiguredUsers_LoadAsync_KeepTheirOwnSetup()
    {
        // (a) 自定义协议 + Key
        var fileA = SettingsFile("a.json");
        using (var vm = CreateVm(fileA))
        {
            vm.SelectedProvider = "anthropic";
            vm.ApiKey = "roundtrip-key";
            vm.BaseUrl = "https://proxy.example/v1";
            vm.Model = "claude-roundtrip";
            await vm.SaveCommand.Execute().FirstAsync();
        }
        using (var vm = CreateVm(fileA))
        {
            await vm.LoadAsync();
            Assert.Equal("custom", vm.ActivePresetId);
            Assert.Equal("claude-roundtrip", vm.Model);
            Assert.True(vm.IsAiConfigured);
            Assert.False(vm.ShowAiSetupCard);
        }

        // (b) 本地模型：不需要 Key 也算已配置
        ResetStorage();
        var fileB = SettingsFile("b.json");
        using (var vm = CreateVm(fileB))
        {
            vm.SelectedProvider = "local";
            vm.BaseUrl = "http://localhost:11434/v1";
            vm.Model = "llama3";
            await vm.SaveCommand.Execute().FirstAsync();
        }
        using (var vm = CreateVm(fileB))
        {
            await vm.LoadAsync();
            Assert.Equal("local", vm.SelectedProvider);
            Assert.Equal("llama3", vm.Model);
            Assert.True(vm.IsAiConfigured);
        }

        // (c) 选过别的预设但还没填 Key：保持原预设不动，只显示向导卡片
        ResetStorage();
        var fileC = SettingsFile("c.json");
        using (var vm = CreateVm(fileC))
        {
            vm.ApplyLlmPresetCommand.Execute("deepseek").Subscribe();
            await vm.SaveCommand.Execute().FirstAsync();
        }
        using (var vm = CreateVm(fileC))
        {
            await vm.LoadAsync();
            Assert.Equal("deepseek", vm.ActivePresetId);
            Assert.Equal("deepseek-chat", vm.Model);
            Assert.False(vm.IsAiConfigured);
            Assert.True(vm.ShowAiSetupCard);
        }
    }

    [Fact]
    public async Task CloudSetup_Start_OpensKeyPageAndWaitsForClipboard()
    {
        using var vm = CreateVm(SettingsFile());

        await vm.StartCloudSetupCommand.Execute().FirstAsync();

        Assert.Equal(new[] { SettingsViewModel.FreeCloudKeyPageUrl }, _openedUrls);
        Assert.Equal(AiCloudSetupPhase.Waiting, vm.CloudSetupPhase);
        Assert.True(vm.IsWaitingForCloudKey);
        Assert.False(vm.IsCloudSetupIdle);
        Assert.Contains("智谱", vm.CloudSetupStatusText);
    }

    [Fact]
    public async Task CloudSetup_Clipboard_IgnoresNonKeyText_AndIgnoresEverythingWhenNotWaiting()
    {
        using var vm = CreateVm(SettingsFile());
        SetupChatReply("你好");

        // 未开始领取：剪贴板里真有 Key 也不处理
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Never);

        await vm.StartCloudSetupCommand.Execute().FirstAsync();

        // 等待态下只认 Key 形态的文本
        await vm.TryCompleteCloudSetupFromClipboardAsync("刚复制的普通文字 3.14159");
        Assert.True(vm.IsWaitingForCloudKey);
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Never);

        await vm.TryCompleteCloudSetupFromClipboardAsync("  " + FakeKey + "\n");
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(vm.IsCloudSetupIdle);
    }

    [Fact]
    public async Task CloudSetup_Success_SavesStandardEndpointConfig_AndClearsDismissFlag()
    {
        var file = SettingsFile();
        SetupChatReply("你好呀，我是你的 DJ。");
        using var vm = CreateVm(file);
        vm.AiSetupPromptDismissed = true;

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

        // 表单：标准端点 + 官方地址 + 免费模型
        Assert.Equal("zhipu", vm.ActivePresetId);
        Assert.Equal("openai", vm.SelectedEndpointId);
        Assert.Equal("openai", vm.SelectedProvider);
        Assert.Equal(FreeBaseUrl, vm.BaseUrl);
        Assert.Equal("glm-4-flash", vm.Model);
        Assert.Equal(FakeKey, vm.ApiKey);

        // 凭据：落智谱通用端点的专槽，并镜像到旧单槽
        Assert.Equal(FakeKey, _slots["llm.preset.zhipu"]);
        Assert.Equal(FakeKey, _slots["llm"]);

        // 运行配置：与表单一致
        var running = LastConfigure();
        Assert.Equal("openai", running.Provider);
        Assert.Equal(FakeKey, running.ApiKey);
        Assert.Equal(FreeBaseUrl, running.BaseUrl);
        Assert.Equal("glm-4-flash", running.Model);

        // 状态：已配置、卡片隐藏、忽略标记清除、Key 不留在输入框
        Assert.True(vm.IsAiConfigured);
        Assert.False(vm.ShowAiSetupCard);
        Assert.False(vm.AiSetupPromptDismissed);
        Assert.True(vm.IsCloudSetupIdle);
        Assert.Equal(string.Empty, vm.CloudSetupKeyInput);
        Assert.Contains("连接成功并已保存", vm.StatusMessage);
        Assert.Equal(new[] { SettingsViewModel.FreeCloudKeyPageUrl }, _openedUrls);

        // 落盘：配置与清除后的忽略标记在同一次写入里
        var json = await File.ReadAllTextAsync(file);
        Assert.Contains("\"llm_active_preset\": \"zhipu\"", json);
        Assert.Contains("\"llm_model\": \"glm-4-flash\"", json);
        Assert.Contains("\"ai_setup_prompt_dismissed\": false", json);
    }

    [Fact]
    public async Task CloudSetup_OldProfileParkedOnCodingEndpoint_StillTargetsStandardEndpoint()
    {
        // 老用户曾把智谱停在 Coding Plan 端点并保存过
        var file = SettingsFile();
        using (var vm = CreateVm(file))
        {
            vm.ApplyLlmPresetCommand.Execute("zhipu").Subscribe();
            vm.SelectedEndpointId = "coding-openai";
            vm.ApiKey = "coding-key";
            vm.Model = "glm-4.7";
            await vm.SaveCommand.Execute().FirstAsync();
        }

        SetupChatReply("你好");
        using (var vm = CreateVm(file))
        {
            await vm.LoadAsync();
            // 前置：加载后确实停在编程套餐端点
            Assert.Equal("coding-openai", vm.SelectedEndpointId);
            Assert.Equal("coding-key", vm.ApiKey);

            await vm.StartCloudSetupCommand.Execute().FirstAsync();
            await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

            // 免费 Key 钉在通用端点与官方地址上，不会发往编程套餐计费域
            Assert.Equal("openai", vm.SelectedEndpointId);
            Assert.Equal(FreeBaseUrl, vm.BaseUrl);
            var running = LastConfigure();
            Assert.Equal(FreeBaseUrl, running.BaseUrl);
            Assert.Equal(FakeKey, running.ApiKey);
            Assert.Equal("glm-4-flash", running.Model);

            // 新 Key 只进通用端点的槽；旧的编程套餐 Key 原样保留
            Assert.Equal(FakeKey, _slots["llm.preset.zhipu"]);
            Assert.Equal("coding-key", _slots["llm.preset.zhipu.coding"]);
        }
    }

    [Fact]
    public async Task CloudSetup_OldProfileParkedOnZhipuAnthropic_PreservesAnthropicKeySlot()
    {
        var file = SettingsFile();
        using (var vm = CreateVm(file))
        {
            vm.ApplyLlmPresetCommand.Execute("zhipu").Subscribe();
            vm.SelectedEndpointId = "anthropic";
            vm.ApiKey = "zhipu-anthropic-coding-key";
            vm.Model = "glm-4.7";
            await vm.SaveCommand.Execute().FirstAsync();
        }

        SetupChatReply("你好");
        using (var vm = CreateVm(file))
        {
            await vm.LoadAsync();
            Assert.Equal("anthropic", vm.SelectedEndpointId);
            Assert.Equal("zhipu-anthropic-coding-key", vm.ApiKey);

            await vm.StartCloudSetupCommand.Execute().FirstAsync();
            await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

            // 云端免费向导写入通用槽，智谱 Anthropic 兼容端点的独立 Key 槽不被覆盖
            Assert.Equal("openai", vm.SelectedEndpointId);
            Assert.Equal(FakeKey, _slots["llm.preset.zhipu"]);
            Assert.Equal("zhipu-anthropic-coding-key", _slots["llm.preset.zhipu.anthropic"]);
        }
    }

    [Fact]
    public async Task ManualConnectionTest_RateLimitWithServerMessage_SurfacesExactReasonAndSurvivesLanguageSwitch()
    {
        var file = SettingsFile();
        var originalLang = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var quotaException = new LlmApiException(ApiFailureInfo.FromStatusCode(
                (System.Net.HttpStatusCode)429,
                "{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"code\":\"1308\",\"message\":\"[1308][已达到 5 小时使用上限，2026-12-07 18:36:04 后可继续使用。]\"}}"));
            _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(quotaException);

            using var vm = CreateVm(file);
            await vm.LoadAsync();
            vm.ApiKey = FakeKey;

            await vm.TestConnectionCommand.Execute().FirstAsync();

            Assert.Contains("已达到 5 小时使用上限", vm.StatusMessage);
            Assert.Contains("18:36:04", vm.StatusMessage);

            vm.SelectedLanguage = "en";
            Assert.Contains("Connection failed: AI request rate limited", vm.StatusMessage);
            Assert.Contains("已达到 5 小时使用上限", vm.StatusMessage);
        }
        finally
        {
            AppLanguage.Apply(originalLang);
        }
    }

    [Fact]
    public async Task CloudSetup_AuthFailure_DoesNotSave_RestoresRunningConfig_AndDoesNotRetrySameKey()
    {
        var file = SettingsFile();
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LlmApiException(new ApiFailureInfo(
                ApiFailureKind.Authentication, "API Key 无效或未授权", "拒绝", "重新填写")));
        using var vm = CreateVm(file);
        await vm.LoadAsync();
        Assert.False(vm.IsAiConfigured);

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

        // 失败可见且可读
        Assert.True(vm.IsCloudSetupFailed);
        Assert.Contains("未能开启", vm.CloudSetupStatusText);
        Assert.Contains("API Key 无效或未授权", vm.CloudSetupStatusText);
        // 没有写凭据。（不断言设置文件不存在：未注入天气服务时，真实天气服务的 IP 定位
        // 会在后台触发一次界面状态自动保存并建出文件——那条路径不写凭据，与本用例无关）
        Assert.Empty(_slots);
        // 仍视为未配置：向导卡片还在，状态栏引导也还在
        Assert.False(vm.IsAiConfigured);
        Assert.True(vm.ShowAiSetupCard);
        // 运行配置已恢复：不留一个「已配置却鉴权失败」的服务
        Assert.Equal(string.Empty, LastConfigure().ApiKey);

        // 同一个坏 Key 还留在剪贴板：再次读到也不会重打接口
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static LlmApiException PlatformOverload() => new(ApiFailureInfo.FromStatusCode(
        (System.Net.HttpStatusCode)429,
        "{\"error\":{\"code\":\"1305\",\"message\":\"该模型当前访问量过大，请您稍后再试\"}}"));

    // 实测：免费首选模型会逐次随机地平台过载。验证只求证明 Key 可用，所以过载时改用同样免费的
    // 备选型号再验一次；通过后保存的仍是首选型号（它不过载时又快又好）
    [Fact]
    public async Task CloudSetup_PrimaryOverloaded_VerifiesWithFallbackModel_ButSavesPrimary()
    {
        var file = SettingsFile();
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .Returns(() => _runningConfig.Model == LlmProviderCatalog.FreeCloudModelId
                ? Task.FromException<string>(PlatformOverload())
                : Task.FromResult("备选型号的回复"));
        using var vm = CreateVm(file);
        await vm.LoadAsync();

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

        Assert.True(vm.IsAiConfigured);
        Assert.Equal(LlmProviderCatalog.FreeCloudModelId, vm.Model);
        Assert.True(WasConfiguredWith(LlmProviderCatalog.FreeCloudFallbackModelId));
        Assert.Equal(LlmProviderCatalog.FreeCloudModelId, LastConfigure().Model);
        Assert.Equal(FakeKey, _slots["llm.preset.zhipu"]);
    }

    [Fact]
    public async Task CloudSetup_PrimaryAndFallbackBothOverloaded_ReportsBusyWithoutSaving()
    {
        var file = SettingsFile();
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(PlatformOverload());
        using var vm = CreateVm(file);
        await vm.LoadAsync();

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

        Assert.True(vm.IsCloudSetupFailed);
        Assert.Contains("AI 服务当前繁忙", vm.CloudSetupStatusText);
        // 实测形态：免费模型过载时智谱回 429 + 1305，不是用户请求太快——文案不得回落到「请求过于频繁」
        Assert.DoesNotContain("过于频繁", vm.CloudSetupStatusText);
        Assert.Empty(_slots);
        Assert.False(vm.IsAiConfigured);
        Assert.Equal(string.Empty, LastConfigure().ApiKey);
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // 临时故障（过载、超时、网络）之后，最自然的动作是用同一把 Key 再试一次：自动识别剪贴板的这一轮
    // 也要把 Key 留在粘贴框里（不回显），失败后点「验证并开启」即可重试。否则只能「重新领取」
    // （会再开一次 Key 页面）或自己再粘贴一次
    [Fact]
    public async Task CloudSetup_TransientFailure_CanRetryFromPasteBox_WithoutReopeningKeyPage()
    {
        var file = SettingsFile();
        var calls = 0;
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++calls <= 2
                ? Task.FromException<string>(PlatformOverload())
                : Task.FromResult("恢复了"));
        using var vm = CreateVm(file);
        await vm.LoadAsync();

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);
        Assert.True(vm.IsCloudSetupFailed);
        Assert.Equal(FakeKey, vm.CloudSetupKeyInput);

        await vm.CompleteCloudSetupCommand.Execute().FirstAsync();

        Assert.True(vm.IsAiConfigured);
        Assert.Equal(FakeKey, _slots["llm.preset.zhipu"]);
        // 没有再开一次 Key 页面；开启成功后粘贴框清空
        Assert.Equal(new[] { SettingsViewModel.FreeCloudKeyPageUrl }, _openedUrls);
        Assert.Equal(string.Empty, vm.CloudSetupKeyInput);
    }

    [Fact]
    public async Task ManualConnectionTest_Overload_DoesNotUseFallbackModel()
    {
        var file = SettingsFile();
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(PlatformOverload());
        using var vm = CreateVm(file);
        await vm.LoadAsync();
        vm.ApiKey = FakeKey;

        await vm.TestConnectionCommand.Execute().FirstAsync();

        // 手动「测试连接」测的是表单里选定的型号：过载就如实报繁忙，不替用户换型号
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Once());
        Assert.False(WasConfiguredWith(LlmProviderCatalog.FreeCloudFallbackModelId));
        Assert.Contains("AI 服务当前繁忙", vm.StatusMessage);
    }

    [Fact]
    public async Task CloudSetup_SecondFailure_RestoresPreWizardConfig_NotThePreviousFailedKey()
    {
        var file = SettingsFile();
        var secondKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bbbbbbbbbbbbbbbb";
        _mockLlm.SetupSequence(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LlmApiException(new ApiFailureInfo(
                ApiFailureKind.Authentication, "API Key 无效或未授权", "拒绝", "重新填写")))
            .ThrowsAsync(new LlmApiException(new ApiFailureInfo(
                ApiFailureKind.Network, "网络异常", "拒绝", "稍后重试")));
        using var vm = CreateVm(file);
        await vm.LoadAsync();

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);
        Assert.True(vm.IsCloudSetupFailed);

        // 第二轮换了 Key 仍失败：回滚目标必须是进入向导前的真实运行配置，
        // 而不是此刻还留在表单里的上一轮 Key
        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        await vm.TryCompleteCloudSetupFromClipboardAsync(secondKey);

        Assert.True(vm.IsCloudSetupFailed);
        Assert.Empty(_slots);
        Assert.Equal(string.Empty, LastConfigure().ApiKey);
    }

    [Fact]
    public async Task CloudSetup_CancelDuringVerification_IgnoresLateResult()
    {
        var file = SettingsFile();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        using var vm = CreateVm(file);
        await vm.LoadAsync();

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        var run = vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);
        Assert.True(vm.IsCloudSetupVerifying);

        await vm.CancelCloudSetupCommand.Execute().FirstAsync();
        Assert.True(vm.IsCloudSetupIdle);
        Assert.Equal(string.Empty, vm.CloudSetupStatusText);

        // 服务不认取消令牌时迟到的「成功」：不写凭据、不改写界面
        pending.SetResult("迟到的成功");
        await run;

        Assert.True(vm.IsCloudSetupIdle);
        Assert.Empty(_slots);
        Assert.False(vm.IsAiConfigured);
        // 中止同样恢复运行配置：回滚不因代次作废而跳过
        Assert.Equal(string.Empty, LastConfigure().ApiKey);
    }

    [Fact]
    public async Task CloudSetup_VerifyBudgetExpiry_ReportsTimeoutWithoutSaving()
    {
        var file = SettingsFile();
        var originalBudget = SettingsViewModel.CloudSetupVerifyBudget;
        SettingsViewModel.CloudSetupVerifyBudget = TimeSpan.FromMilliseconds(150);
        try
        {
            _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, List<ChatMessage> _, CancellationToken ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return "x";
                });
            using var vm = CreateVm(file);
            await vm.LoadAsync();

            await vm.StartCloudSetupCommand.Execute().FirstAsync();
            await vm.TryCompleteCloudSetupFromClipboardAsync(FakeKey);

            Assert.True(vm.IsCloudSetupFailed);
            Assert.Contains("验证超时", vm.CloudSetupStatusText);
            Assert.Empty(_slots);
            Assert.False(vm.IsAiConfigured);
            Assert.Equal(string.Empty, LastConfigure().ApiKey);
        }
        finally
        {
            SettingsViewModel.CloudSetupVerifyBudget = originalBudget;
        }
    }

    [Fact]
    public async Task CloudSetup_PasteBox_SkipsShapeCheckButRequiresInput()
    {
        var file = SettingsFile();
        SetupChatReply("你好");
        using var vm = CreateVm(file);

        // 空输入：只提示，不打接口
        await vm.CompleteCloudSetupCommand.Execute().FirstAsync();
        Assert.Contains("请先粘贴", vm.CloudSetupStatusText);
        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Never);

        // 兜底通道是用户显式提交：形态不符也以实测为准
        vm.CloudSetupKeyInput = "  short-key-without-dot-segments  ";
        await vm.CompleteCloudSetupCommand.Execute().FirstAsync();

        _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("short-key-without-dot-segments", vm.ApiKey);
        Assert.True(vm.IsAiConfigured);
    }

    [Fact]
    public async Task CloudSetup_VerifyCommand_DisabledWhileConnectionTestRuns()
    {
        using var vm = CreateVm(SettingsFile());

        // 与「测试连接」按钮共用 IsTesting 互斥
        vm.IsTesting = true;
        Assert.False(await vm.CompleteCloudSetupCommand.CanExecute.FirstAsync());

        vm.IsTesting = false;
        Assert.True(await vm.CompleteCloudSetupCommand.CanExecute.FirstAsync());
    }

    [Fact]
    public async Task LanguageChange_RefreshesCloudSetupTexts()
    {
        using var vm = CreateVm(SettingsFile());

        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        Assert.Contains("智谱", vm.CloudSetupStatusText);
        Assert.Equal("验证并开启", vm.CloudSetupVerifyButtonText);

        vm.SelectedLanguage = "en";
        try
        {
            Assert.Contains("Zhipu", vm.CloudSetupStatusText);
            Assert.Equal("Verify & enable", vm.CloudSetupVerifyButtonText);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }
}
