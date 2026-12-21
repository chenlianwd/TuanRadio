using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 上次成功检查更新的轻量记录：时间、当时的客户端版本与安装类型、当时发现的目标版本。
/// 不存任何更新包对象——下载进度与待重启状态都不跨启动恢复，这份记录也不能当作「已下载」的凭据。
/// </summary>
public sealed record UpdateStateRecord(
    DateTimeOffset LastSuccessUtc,
    string ClientVersion,
    bool IsInstalled,
    string? TargetVersion);

/// <summary>更新记录的读写：与应用设置同目录的单独文件，后台检查不触发整页设置保存。</summary>
public sealed class UpdateStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    // 两次成功检查可能挨得很近：同一个临时文件不能两边同时写，后来的那次要排在前面那次之后
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public UpdateStateStore(string path) => _path = path;

    /// <summary>读回记录；文件不存在、读不了、解析不了或字段不成形都按「没有记录」处理。</summary>
    public UpdateStateRecord? Load()
    {
        try
        {
            if (!File.Exists(_path))
                return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("lastSuccessUtc", out var timeElement) || timeElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("clientVersion", out var versionElement) || versionElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("isInstalled", out var installedElement)
                || installedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(
                    timeElement.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var lastSuccess))
            {
                return null;
            }

            var target = root.TryGetProperty("targetVersion", out var targetElement) &&
                         targetElement.ValueKind == JsonValueKind.String
                ? targetElement.GetString()
                : null;
            var clientVersion = versionElement.GetString();
            if (string.IsNullOrWhiteSpace(clientVersion))
                return null;

            return new UpdateStateRecord(
                lastSuccess.ToUniversalTime(),
                clientVersion.Trim(),
                installedElement.GetBoolean(),
                string.IsNullOrWhiteSpace(target) ? null : target.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug(ex, "Update state record at {Path} is unreadable; treating as never checked", _path);
            return null;
        }
    }

    /// <summary>原子写入：先写同目录的临时文件再替换正式文件；失败抛给调用方记日志。</summary>
    public async Task SaveAsync(UpdateStateRecord record, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteCore(record), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void WriteCore(UpdateStateRecord record)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(new
        {
            lastSuccessUtc = record.LastSuccessUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            clientVersion = record.ClientVersion,
            isInstalled = record.IsInstalled,
            targetVersion = record.TargetVersion,
        }, JsonOptions));
        AtomicFile.Move(tempPath, _path);
    }
}
