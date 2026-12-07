using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 固定清单的锚定：版本、校验值形态、空间预算口径、地址与路径换算。
public class OllamaRuntimePackageTests
{
    [Fact]
    public void Manifest_IsPinnedToTheVerifiedRelease()
    {
        Assert.Equal(
            "https://github.com/ollama/ollama/releases/download/v0.40.21/ollama-windows-amd64.zip",
            OllamaRuntimePackage.DownloadUri.AbsoluteUri);
        Assert.Equal(64, OllamaRuntimePackage.Sha256.Length);
        Assert.All(OllamaRuntimePackage.Sha256, c => Assert.True(char.IsAsciiHexDigitLower(c)));
        Assert.Equal("qwen3.5:4b", OllamaRuntimePackage.ModelTag);
        Assert.Equal("30m", OllamaRuntimePackage.KeepAlive);
    }

    [Fact]
    public void RequiredFreeBytes_BudgetsArchiveAndExtractedRuntime_OnlyWhenRuntimeIsMissing()
    {
        var withRuntime = OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: true);
        var modelOnly = OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: false);

        Assert.True(modelOnly > OllamaRuntimePackage.ModelSizeBytes, "模型预算要留出余量");
        Assert.Equal(
            OllamaRuntimePackage.SizeBytes + OllamaRuntimePackage.UncompressedBytes,
            withRuntime - modelOnly);
    }

    [Theory]
    // 大模型配置地址 → 原生接口根地址
    [InlineData("http://127.0.0.1:11440/v1", "http://127.0.0.1:11440/")]
    [InlineData("http://127.0.0.1:11440/v1/", "http://127.0.0.1:11440/")]
    [InlineData("http://127.0.0.1:11440", "http://127.0.0.1:11440/")]
    [InlineData("http://localhost:11434/v1?x=1", "http://localhost:11434/")]
    public void TryGetRootUri_StripsTheV1Suffix(string llmBaseUrl, string expectedRoot)
        => Assert.Equal(new Uri(expectedRoot), OllamaRuntimePackage.TryGetRootUri(new Uri(llmBaseUrl)));

    [Theory]
    // 云端地址不是回环：不归本地部署管
    [InlineData("https://api.openai.com/v1")]
    [InlineData("http://192.168.1.10:11434/v1")]
    public void TryGetRootUri_ReturnsNullForNonLoopbackAddresses(string llmBaseUrl)
        => Assert.Null(OllamaRuntimePackage.TryGetRootUri(new Uri(llmBaseUrl)));

    [Fact]
    public void PortUris_AreLoopbackOnly_AndDifferByTheV1Suffix()
    {
        Assert.Equal("http://127.0.0.1:11440/", OllamaRuntimePackage.RootUri(11440).AbsoluteUri);
        Assert.Equal("http://127.0.0.1:11440/v1", OllamaRuntimePackage.LlmUri(11440).AbsoluteUri);
        Assert.True(OllamaRuntimePackage.RootUri(11440).IsLoopback);
    }

    [Fact]
    public void Paths_AllLiveUnderTheRootDirectory()
    {
        const string root = @"C:\Users\me\AppData\Local\AIRadio\ollama";

        Assert.Equal(Path.Combine(root, "runtime", "ollama.exe"), OllamaRuntimePackage.RuntimeExePath(root));
        Assert.Equal(Path.Combine(root, "models"), OllamaRuntimePackage.ModelsDir(root));
        Assert.Equal(
            Path.Combine(root, "downloads", "ollama-windows-amd64.zip.part"),
            OllamaRuntimePackage.ZipPartPath(root));
        Assert.Equal(
            Path.Combine(root, "downloads", "ollama-windows-amd64.zip"),
            OllamaRuntimePackage.ZipPath(root));
    }

    [Theory]
    [InlineData("http://127.0.0.1:11440/v1", true)]
    [InlineData("http://localhost:11459/v1/", true)]
    [InlineData("http://127.0.0.1:11434/v1", false)]
    [InlineData("http://127.0.0.1:11439/v1", false)]
    [InlineData("http://127.0.0.1:11460/v1", false)]
    [InlineData("https://open.bigmodel.cn/api/paas/v4", false)]
    [InlineData("", false)]
    public void IsManagedLlmUrl_MatchesOnlyLoopbackAddressesInManagedPortRange(string baseUrl, bool expected)
        => Assert.Equal(expected, OllamaRuntimePackage.IsManagedLlmUrl(baseUrl));
}
