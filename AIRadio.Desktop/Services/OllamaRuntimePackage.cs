using System;
using System.IO;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 播放器托管的 Ollama 运行时与推荐模型的固定清单。换版本时只改这里，并重跑一次默认跳过的
/// 真实下载用例（OllamaRuntimeRealDownloadTests）。
/// 校验值来源：官方 release 附带的 sha256sum.txt，与 GitHub 接口给出的 digest 一致（2026-12-04 核实）。
/// </summary>
internal static class OllamaRuntimePackage
{
    public const string Version = "0.40.21";
    public const string FileName = "ollama-windows-amd64.zip";

    /// <summary>压缩包字节数。下载前先比对：清单换了版本而服务端还是旧文件时，不必白下 1.7GB 才发现。</summary>
    public const long SizeBytes = 1_742_541_101L;
    public const string Sha256 = "fa72024c5efea1161a595d09838e045f2a100feb8ab0c01f4d5b3c9d92c64130";

    /// <summary>解压后的字节数（包尾目录索引核实），用于磁盘空间预算。</summary>
    public const long UncompressedBytes = 2_398_723_599L;

    public const string ModelTag = "qwen3.5:4b";
    public const long ModelSizeBytes = 3_324_173_950L;

    /// <summary>用户自己的 Ollama 默认监听端口；探测「本机已有 Ollama 在运行」只看它。</summary>
    public const int DefaultExternalPort = 11434;

    /// <summary>托管服务固定用独立端口段，不占用 11434：避免与用户自己的 Ollama 抢端口。</summary>
    public const int ManagedPortStart = 11440;
    public const int ManagedPortCount = 20;

    /// <summary>模型空闲多久后从显存卸载（用户裁决 30 分钟）。</summary>
    public const string KeepAlive = "30m";

    private const long SafetyMarginBytes = 600L * 1024 * 1024;

    public static readonly Uri DownloadUri = new(
        $"https://github.com/ollama/ollama/releases/download/v{Version}/{FileName}");

    /// <summary>
    /// 托管运行时的根目录。不放 Roaming：企业域环境下 Roaming 配置会被同步，几个 GB 的运行时与模型
    /// 同步起来是灾难。真实路径只在组合根使用；测试一律显式传临时目录。
    /// </summary>
    public static string DefaultRootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIRadio", "ollama");

    /// <summary>安装所需的可用空间：压缩包与解压结果短暂并存，之后压缩包删除。</summary>
    public static long RequiredFreeBytes(bool needsRuntime)
        => (needsRuntime ? SizeBytes + UncompressedBytes : 0) + ModelSizeBytes + SafetyMarginBytes;

    public static string RuntimeDir(string rootDir) => Path.Combine(rootDir, "runtime");
    public static string RuntimeExePath(string rootDir) => Path.Combine(RuntimeDir(rootDir), "ollama.exe");
    public static string ModelsDir(string rootDir) => Path.Combine(rootDir, "models");
    public static string DownloadsDir(string rootDir) => Path.Combine(rootDir, "downloads");
    public static string ZipPartPath(string rootDir) => Path.Combine(DownloadsDir(rootDir), FileName + ".part");
    public static string ZipPath(string rootDir) => Path.Combine(DownloadsDir(rootDir), FileName);

    /// <summary>Ollama 原生接口的根地址；大模型配置用的是它下面的 /v1。</summary>
    public static Uri RootUri(int port) => new($"http://127.0.0.1:{port}");
    public static Uri LlmUri(int port) => new($"http://127.0.0.1:{port}/v1");

    public static bool IsManagedPort(int port)
        => port >= ManagedPortStart && port < ManagedPortStart + ManagedPortCount;

    /// <summary>判断配置的大模型地址是否落在播放器托管的本地回环端口段内。</summary>
    public static bool IsManagedLlmUrl(string? baseUrl)
        => Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) &&
           TryGetRootUri(uri) is { } root &&
           IsManagedPort(root.Port);

    /// <summary>从大模型配置地址还原原生接口根地址（去掉 /v1 与末尾斜杠）；不是回环地址时返回 null。</summary>
    public static Uri? TryGetRootUri(Uri llmBaseUrl)
    {
        if (!llmBaseUrl.IsLoopback)
            return null;
        var path = llmBaseUrl.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^3];
        return new UriBuilder(llmBaseUrl) { Path = path, Query = string.Empty, Fragment = string.Empty }.Uri;
    }
}
