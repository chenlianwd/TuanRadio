using System;
using System.IO;
using System.Linq;

namespace AIRadio.Core.Tests;

public class CoreBoundaryTests
{
    private static readonly string[] ForbiddenPackages =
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

    [Theory]
    [InlineData("AIRadio.Core", "AIRadio.Core.csproj")]
    [InlineData("AIRadio.Desktop.Music", "AIRadio.Desktop.Music.csproj")]
    public void SharedLibraries_TargetPureNet10_WithoutPlatformPackages(string projectDir, string csprojName)
    {
        var repoRoot = FindRepositoryRoot();
        var csproj = File.ReadAllText(Path.Combine(repoRoot, projectDir, csprojName));

        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("-windows", csproj, StringComparison.OrdinalIgnoreCase);

        var hits = ForbiddenPackages
            .Where(pkg => csproj.Contains(pkg, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(hits);
    }

    [Fact]
    public void CoreProductionCode_DoesNotUsePlatformPathsOrLegacyMinimax()
    {
        var repoRoot = FindRepositoryRoot();
        var files = EnumerateProductionCs(Path.Combine(repoRoot, "AIRadio.Core"));
        Assert.NotEmpty(files);

        var forbiddenTokens = new[]
        {
            "Environment.GetFolderPath",
            "DllImport",
            "LibraryImport",
            "Process.Start",
            "IMinimaxService",
            "MinimaxService",
            "MinimaxApiException",
            "FromMinimaxBaseResponse",
            "MinimaxApiKey"
        };

        var violations = FindViolations(repoRoot, files, forbiddenTokens);
        Assert.Empty(violations);
    }

    [Fact]
    public void MusicLibraryProductionCode_DoesNotUseWindowsInteropOrShellProcesses()
    {
        var repoRoot = FindRepositoryRoot();
        var files = EnumerateProductionCs(Path.Combine(repoRoot, "AIRadio.Desktop.Music"));
        Assert.NotEmpty(files);

        var forbiddenTokens = new[]
        {
            "Environment.GetFolderPath",
            "DllImport",
            "LibraryImport",
            "advapi32.dll",
            "Process.Start",
            "YtdlpManager",
            "YouTubeMusicService",
            "WindowsSecureStorage"
        };

        var violations = FindViolations(repoRoot, files, forbiddenTokens);
        Assert.Empty(violations);
    }

    private static string[] EnumerateProductionCs(string rootDir)
        => Directory.GetFiles(rootDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private static string[] FindViolations(string repoRoot, string[] files, string[] forbiddenTokens)
        => files
            .SelectMany(path =>
            {
                var content = File.ReadAllText(path);
                return forbiddenTokens
                    .Where(token => content.Contains(token, StringComparison.Ordinal))
                    .Select(token => $"{Path.GetRelativePath(repoRoot, path)} contains {token}");
            })
            .ToArray();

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
