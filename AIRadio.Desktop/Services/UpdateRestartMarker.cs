using System;
using System.IO;
using System.Text.Json;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 「重启更新」那一刻的现场：更新前是不是停着的。只给重启后的第一次启动看：
/// 现在的版本正是当时要更新到的那一版才照它办；看完即删，版本对不上（更新没成）也删掉。
/// </summary>
public sealed class UpdateRestartMarker
{
    public static readonly string DefaultPath = DesktopAppPaths.Instance.GetAppDataPath("update-restart.json");

    private readonly string _path;

    public UpdateRestartMarker(string path) => _path = path;

    /// <summary>写不进去只记日志：不能因为这份记录挡住重启更新。</summary>
    public void Save(string? targetVersion, bool paused)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var tempPath = _path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(new
            {
                targetVersion = targetVersion?.Trim(),
                paused,
            }));
            AtomicFile.Move(tempPath, _path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Update restart marker at {Path} could not be written", _path);
        }
    }

    /// <summary>
    /// 读出并删掉记录。只有版本对得上才返回 true；文件不在、读不了、不成形都按「没有记录」处理。
    /// </summary>
    public bool TryConsume(string? currentVersion, out bool paused)
    {
        paused = false;
        string json;
        try
        {
            if (!File.Exists(_path))
                return false;
            json = File.ReadAllText(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Update restart marker at {Path} is unreadable; treating as none", _path);
            return false;
        }

        // 读到了就照它办：删不掉（正被杀毒或索引读着）只记日志，最坏是下一次启动再停一次待机
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Update restart marker at {Path} could not be removed", _path);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("targetVersion", out var target) || target.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("paused", out var pausedElement)
                || pausedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !SameVersion(target.GetString(), currentVersion))
            {
                return false;
            }

            paused = pausedElement.GetBoolean();
            return true;
        }
        catch (JsonException ex)
        {
            Log.Debug(ex, "Update restart marker at {Path} is malformed; treating as none", _path);
            return false;
        }
    }

    private static bool SameVersion(string? left, string? right)
        => Normalize(left) is { Length: > 0 } normalized
           && string.Equals(normalized, Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? version)
        => (version ?? string.Empty).Trim().TrimStart('v', 'V');
}
