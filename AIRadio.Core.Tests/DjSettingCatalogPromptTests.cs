using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class DjSettingCatalogPromptTests
{
    [Fact]
    public async Task WithoutCatalogProvider_PromptListsTheDesktopKeys()
    {
        var system = await CaptureSystemPromptAsync(catalog: null);

        Assert.Contains("- Instant low-risk keys: volume (", system);
        Assert.Contains("- Confirm-required keys (", system);
        // 清单末尾不留空行，紧接下一句
        Assert.Contains("data-saver).\n- Forbidden (NEVER emit set_pref;", system);
        Assert.Contains("- Forbidden (NEVER emit set_pref;", system);
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public async Task WithCatalogProvider_PromptListsOnlyThePlatformKeys(string language)
    {
        const string catalog = "- Only these keys are supported: sleep_timer (1-180 minutes|\"end_of_track\"|\"off\"), tts_enabled (bool).";
        var system = await CaptureSystemPromptAsync(catalog, language);

        // 能改的设置换成平台的清单，桌面端的键不再出现
        Assert.Contains(catalog + "\n- Forbidden (NEVER emit set_pref;", system);
        Assert.DoesNotContain("Instant low-risk keys", system);
        Assert.DoesNotContain("Confirm-required keys", system);
        // 其余规则原样保留
        Assert.Contains("Settings rules (\"set_pref\", up to 3 items per turn;", system);
        Assert.Contains("- Forbidden (NEVER emit set_pref; politely direct the listener to Settings): API keys,", system);
        Assert.Contains(
            "You may emit at most one \"set_pref\" block AND at most one playback block in the same reply if the listener asks for both.\n"
            + "The spoken text must not mention the control block.",
            system);
        Assert.Contains("Never claim you queued multiple songs unless you actually emit \"play_set\".\nSettings rules (", system);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task WithBlankCatalog_PromptSaysNoSettingCanBeChanged(string catalog)
    {
        var system = await CaptureSystemPromptAsync(catalog);

        Assert.Contains(
            "- No setting can be changed from chat on this platform: NEVER emit set_pref; politely direct the listener to Settings.\n"
            + "- Forbidden (NEVER emit set_pref;",
            system);
        Assert.DoesNotContain("Instant low-risk keys", system);
    }

    [Fact]
    public async Task CatalogIsReadWhenThePromptIsBuilt()
    {
        // 清单在组装提示词时才读：换主播或切语言重新组装后，按当时的清单列
        var llm = new Mock<ILLMService>();
        List<ChatMessage>? captured = null;
        llm.Setup(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .Callback<string, List<ChatMessage>>((_, history) => captured = history)
            .ReturnsAsync("好。[happy]");
        var dj = new DJService(llm.Object);
        var catalog = "- Keys: volume (0-100).";
        dj.SetSettingCatalogProvider(() => catalog);
        dj.Initialize(new DJProfile { Name = "Lumen", Language = "zh" });
        await dj.GenerateChatResponseAsync("你好");
        Assert.Contains(catalog, Normalize(captured![0].Content));

        catalog = "- Keys: is_shuffled (bool).";
        dj.SetSettingCatalogProvider(() => catalog);
        dj.Initialize(new DJProfile { Name = "Lumen", Language = "en" });
        await dj.GenerateChatResponseAsync("hi");
        var system = Normalize(captured![0].Content);
        Assert.Contains(catalog, system);
        Assert.DoesNotContain("volume (0-100)", system);
    }

    // 提示词里的换行跟随源文件的行尾（检出时可能是 CRLF），断言前统一成 LF
    private static string Normalize(string prompt)
        => prompt.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static async Task<string> CaptureSystemPromptAsync(string? catalog, string language = "zh")
    {
        var llm = new Mock<ILLMService>();
        List<ChatMessage>? captured = null;
        llm.Setup(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .Callback<string, List<ChatMessage>>((_, history) => captured = history)
            .ReturnsAsync("好。[happy]");

        var dj = new DJService(llm.Object);
        if (catalog is not null)
            dj.SetSettingCatalogProvider(() => catalog);
        dj.Initialize(new DJProfile { Name = "Lumen", Language = language });
        await dj.GenerateChatResponseAsync("你好");

        return Normalize(captured![0].Content);
    }
}
