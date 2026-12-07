using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 真实下载端到端：下官方的 1.7GB 运行时包 → 校验 → 解压 → 在测试端口启动 → 探版本 → 拉一个模型 →
/// 预热 → 走正式的大模型链路发一句话。默认跳过，设 TUANRADIO_REAL_OLLAMA_DOWNLOAD=1 才跑（要联网，约十分钟）。
/// 跑之前先掂量流量：运行时包在 GitHub 上，1.74GB 走系统代理（代理流量可能是付费的），能不重复跑就不重复；
/// 模型走直连，不占代理流量。
/// 拉模型默认用一个小型号只为走通拉取链路；把正式型号写进 TUANRADIO_REAL_OLLAMA_MODEL 才拉它（约 3.3GB）。
/// 换固定清单里的版本后必须跑一次（见 OllamaRuntimePackage 的说明）。全程在临时目录里，跑完清理。
/// </summary>
public class OllamaRuntimeRealDownloadTests
{
    private const string EnableVariable = "TUANRADIO_REAL_OLLAMA_DOWNLOAD";
    private const string ModelVariable = "TUANRADIO_REAL_OLLAMA_MODEL";
    private const string SmallModel = "qwen3:0.6b";

    [SkippableFact]
    public async Task OfficialPackage_DownloadsVerifiesExtracts_Serves_AndChats()
    {
        Skip.IfNot(
            Environment.GetEnvironmentVariable(EnableVariable) == "1",
            $"默认跳过：设置 {EnableVariable}=1 才会真下载 1.7GB");
        var model = Environment.GetEnvironmentVariable(ModelVariable);
        if (string.IsNullOrWhiteSpace(model))
            model = SmallModel;

        var root = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", "real-ollama-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var log = new List<string>();
        var clock = Stopwatch.StartNew();
        void Mark(string step, object? detail = null)
        {
            var line = $"{clock.Elapsed:hh\\:mm\\:ss} {step}{(detail == null ? string.Empty : $" — {detail}")}";
            log.Add(line);
            Console.WriteLine(line);
        }

        // 走系统代理（与生产同一个客户端）；不设总超时，由下载器的停滞看门狗约束
        using var downloadClient = OllamaLocalSetup.CreateDownloadClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var ct = deadline.Token;
        var api = new OllamaApiClient(OllamaApiClient.CreateLoopbackClient());
        using var server = new OllamaManagedServer(api);
        try
        {
            // 下载：下到三成左右取消一次，再续传。续传要对着真实的跳转走一遍——带 Range 的请求先到
            // github.com、再被 302 带到资产地址，假处理器走不到这一层。流量不多花：续传只下剩下的部分
            var partPath = OllamaRuntimePackage.ZipPartPath(root);
            DownloadProgress? latest = null;
            using var firstAttempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ResumableDownloader(downloadClient).DownloadAsync(
                OllamaRuntimePackage.DownloadUri, partPath, OllamaRuntimePackage.SizeBytes,
                progress =>
                {
                    latest = progress;
                    if (progress.Percent >= 0.3)
                        firstAttempt.Cancel();
                },
                firstAttempt.Token));
            var resumeFrom = new FileInfo(partPath).Length;
            Assert.InRange(resumeFrom, OllamaRuntimePackage.SizeBytes * 3 / 10, OllamaRuntimePackage.SizeBytes - 1);
            DownloadProgress? firstAfterResume = null;
            await new ResumableDownloader(downloadClient).DownloadAsync(
                OllamaRuntimePackage.DownloadUri, partPath, OllamaRuntimePackage.SizeBytes,
                progress => firstAfterResume ??= progress, ct);
            Assert.Equal(OllamaRuntimePackage.SizeBytes, new FileInfo(partPath).Length);
            // 续传后的第一份进度从断点附近起步。服务端若没认 Range、回了整包，这里会从 0 附近开始（等于重下）
            Assert.True(
                firstAfterResume!.BytesReceived >= resumeFrom,
                $"续传没有接上：从 {firstAfterResume.BytesReceived:N0} 字节重新开始，断点在 {resumeFrom:N0}");
            Mark("断点续传", $"在 {LocalRuntimeExpectation.Gb(resumeFrom)} GB 处取消后续传");
            Mark("下载完成", OllamaLocalSetup.DescribeDownload(latest!));

            // 校验：大小与 SHA256 必须和固定清单一致
            await ResumableDownloader.VerifyAsync(
                partPath, OllamaRuntimePackage.SizeBytes, OllamaRuntimePackage.Sha256, ct);
            Mark("校验通过", OllamaRuntimePackage.Sha256[..12]);

            // 解压：可执行文件在根目录，其余在 lib/ollama
            var zipPath = OllamaRuntimePackage.ZipPath(root);
            File.Move(partPath, zipPath);
            var runtimeDir = OllamaRuntimePackage.RuntimeDir(root);
            await SafeZipExtractor.ExtractAsync(zipPath, runtimeDir, null, ct);
            Assert.True(File.Exists(OllamaRuntimePackage.RuntimeExePath(root)), "包里没有 ollama.exe");
            Assert.True(Directory.Exists(Path.Combine(runtimeDir, "lib", "ollama")), "包里没有 lib/ollama");
            var extractedBytes = new DirectoryInfo(runtimeDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            Mark("解压完成", $"{LocalRuntimeExpectation.Gb(extractedBytes)} GB，{extractedBytes:N0} 字节（清单 {OllamaRuntimePackage.UncompressedBytes:N0}）");

            // 启动：独立端口与模型目录，就绪后版本号应与清单一致
            var port = PortFinder.FindFirstFree(OllamaRuntimePackage.ManagedPortStart, OllamaRuntimePackage.ManagedPortCount);
            Assert.NotEqual(0, port);
            var rootUri = await server.EnsureStartedAsync(
                OllamaRuntimePackage.RuntimeExePath(root), OllamaRuntimePackage.ModelsDir(root), port,
                useProxy: false, ct);
            var info = await api.ProbeAsync(rootUri, ct);
            Assert.NotNull(info);
            Assert.Equal(OllamaRuntimePackage.Version, info!.Version);
            Mark("服务就绪", $"端口 {port}，版本 {info.Version}，系统代理 {(OllamaManagedServer.ResolveSystemProxy()?.GetLeftPart(UriPartial.Authority) ?? "无")}");

            // 拉模型：真实流式进度只增不减。不经代理、直连——部署流程默认也直连，走不走代理由用户在向导里勾选
            // （代理流量可能是付费的）
            var reports = new List<OllamaPullProgress>();
            await api.PullAsync(rootUri, model, reports.Add, ct);
            for (var i = 1; i < reports.Count; i++)
                Assert.True(reports[i].Percent >= reports[i - 1].Percent, $"进度在第 {i} 份回落：{reports[i - 1]} → {reports[i]}");
            Assert.Equal(1, reports[^1].Percent);
            Assert.True(await api.HasModelAsync(rootUri, model, ct));
            Mark("模型就位", $"{model}，{reports.Count} 份进度");

            // 预热（与部署流程同一步骤）：把模型加载进显存，首次请求不必再等加载
            var warmClock = Stopwatch.StartNew();
            await api.WarmUpAsync(rootUri, model, ct);
            Mark("预热完成", $"{warmClock.Elapsed.TotalSeconds:0.0} 秒");

            // 大模型链路：OpenAI 兼容端点（含本地模型的关思考参数）。
            // 给 DJ 一句像样的系统提示，回复才有参考价值（裸提示下小模型会跑偏、写满 max_tokens）
            var llm = new LLMService(OllamaApiClient.CreateLoopbackClient());
            llm.Configure(new LLMConfig
            {
                Provider = "local",
                BaseUrl = OllamaRuntimePackage.LlmUri(port).AbsoluteUri,
                Model = model,
            });
            const string systemPrompt = "You are a radio DJ. Reply in one short English sentence.";
            // 带一条系统消息：内置兜底人设只服务空历史调用，这里走的是 DJ 人设那条路
            List<ChatMessage> History() => [new() { Role = MessageRole.System, Content = systemPrompt }];
            var replyClock = Stopwatch.StartNew();
            var reply = await llm.ChatAsync("Say hello to the listeners.", History(), ct);
            Assert.False(string.IsNullOrWhiteSpace(reply), "模型没有返回正文");
            Mark("首次对话", $"{replyClock.Elapsed.TotalSeconds:0.0} 秒（预热之后）；回复：{reply.Trim()}");

            replyClock.Restart();
            reply = await llm.ChatAsync("Introduce the next song in one sentence.", History(), ct);
            Assert.False(string.IsNullOrWhiteSpace(reply));
            Mark("再次对话", $"{replyClock.Elapsed.TotalSeconds:0.0} 秒；回复：{reply.Trim()}");
        }
        finally
        {
            // 先停服务再删目录：进程还开着的时候文件被占用
            server.Dispose();
            clock.Restart();
            while (clock.Elapsed < TimeSpan.FromSeconds(15) && Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (Directory.Exists(root))
                    await Task.Delay(500);
            }
            Console.WriteLine(root + (Directory.Exists(root) ? " 未能清理" : " 已清理"));
        }
    }
}
