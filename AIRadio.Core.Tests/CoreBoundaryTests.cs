using System;
using System.IO;
using System.Linq;

namespace AIRadio.Core.Tests;

public class CoreBoundaryTests
{
    [Fact]
    public void CoreProject_TargetsPureNet10_WithoutPlatformPackages()
    {
        var repoRoot = FindRepositoryRoot();
        var csproj = File.ReadAllText(Path.Combine(repoRoot, "AIRadio.Core", "AIRadio.Core.csproj"));

        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("-windows", csproj, StringComparison.OrdinalIgnoreCase);

        var forbiddenPackages = new[]
        {
            "Avalonia",
            "LibVLCSharp",
            "VideoLAN",
            "NAudio",
            "Whisper.net",
            "Velopack",
            "EdgeTTS.Net",
            "EdgeTtsSharp"
        };

        var hits = forbiddenPackages
            .Where(pkg => csproj.Contains(pkg, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(hits);
    }

    [Fact]
    public void CoreProductionCode_DoesNotCallEnvironmentGetFolderPathOrExposeLegacyMinimax()
    {
        var repoRoot = FindRepositoryRoot();
        var files = Directory.GetFiles(Path.Combine(repoRoot, "AIRadio.Core"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(files);

        var forbiddenTokens = new[]
        {
            "Environment.GetFolderPath",
            "IMinimaxService",
            "MinimaxService",
            "MinimaxApiException",
            "FromMinimaxBaseResponse",
            "MinimaxApiKey"
        };

        var violations = files
            .SelectMany(path =>
            {
                var content = File.ReadAllText(path);
                return forbiddenTokens
                    .Where(token => content.Contains(token, StringComparison.Ordinal))
                    .Select(token => $"{Path.GetRelativePath(repoRoot, path)} contains {token}");
            })
            .ToArray();

        Assert.Empty(violations);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AIRadio.Core", "AIRadio.Core.csproj")))
                return dir.FullName;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find AIRadio repository root.");
    }
}
