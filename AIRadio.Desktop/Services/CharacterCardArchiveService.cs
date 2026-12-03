using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 导入 .trdj 角色卡后的结果及后续配置提示。
/// </summary>
public sealed record CharacterCardImportResult(
    CharacterProfile Profile,
    bool NeedsLocalRefAudio,
    bool NeedsApiKey);

/// <summary>
/// 自定义主播角色卡（.trdj，标准 ZIP 容器）导出与导入服务。
/// 导出强制脱敏（剥离 API Key、本机参考音绝对路径、URL 凭据与查询串）；
/// 导入强制执行体积限额、防压缩炸弹、防路径穿越与图片魔数校验。
/// </summary>
public sealed class CharacterCardArchiveService
{
    public const int CurrentFormatVersion = 1;
    public const long MaxArchiveBytes = 5 * 1024 * 1024;
    public const long MaxUncompressedBytes = 8 * 1024 * 1024;
    private const int MaxManifestBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly ICustomCharacterStore _store;

    public CharacterCardArchiveService(ICustomCharacterStore store)
    {
        _store = store;
    }

    public void ExportCard(CharacterProfile profile, string destinationFilePath)
    {
        if (profile == null)
            throw new ArgumentNullException(nameof(profile));
        if (string.IsNullOrWhiteSpace(destinationFilePath))
            throw new ArgumentException("Destination file path is required.", nameof(destinationFilePath));

        var tts = profile.TtsConfig ?? new CharacterTtsConfig();
        var engine = TtsEngineKinds.Normalize(tts.Engine);

        var idleEntry = string.Empty;
        var speakingEntry = string.Empty;
        var blinkEntry = string.Empty;

        var idlePath = profile.IsCustom ? _store.ResolveAssetPath(profile.Id, profile.Avatar?.IdleImageFile) : null;
        var speakingPath = profile.IsCustom ? _store.ResolveAssetPath(profile.Id, profile.Avatar?.SpeakingImageFile) : null;
        var blinkPath = profile.IsCustom ? _store.ResolveAssetPath(profile.Id, profile.Avatar?.BlinkImageFile) : null;

        if (idlePath != null)
            idleEntry = $"assets/idle{Path.GetExtension(idlePath).ToLowerInvariant()}";
        if (speakingPath != null)
            speakingEntry = $"assets/speaking{Path.GetExtension(speakingPath).ToLowerInvariant()}";
        if (blinkPath != null)
            blinkEntry = $"assets/blink{Path.GetExtension(blinkPath).ToLowerInvariant()}";

        var manifest = new CharacterCardManifest
        {
            FormatVersion = CurrentFormatVersion,
            DisplayName = profile.DisplayName?.Trim() ?? "Custom DJ",
            Description = profile.Description?.Trim() ?? string.Empty,
            PersonalityPrompt = profile.PersonalityPrompt?.Trim() ?? string.Empty,
            AccentKey = CustomCharacterStore.NormalizeAccentKey(
                string.IsNullOrWhiteSpace(profile.AccentKey) ? profile.Id : profile.AccentKey),
            VoiceId = string.IsNullOrWhiteSpace(profile.VoiceId) ? "female-shaonv" : profile.VoiceId.Trim(),
            Avatar = new CharacterCardAvatar
            {
                Pixelate = profile.Avatar?.Pixelate ?? false,
                IdleAsset = idleEntry,
                SpeakingAsset = speakingEntry,
                BlinkAsset = blinkEntry
            },
            Tts = new CharacterCardTts
            {
                Engine = engine,
                BaseUrl = SanitizeExportBaseUrl(tts.BaseUrl),
                Model = tts.Model?.Trim() ?? string.Empty,
                Voice = tts.Voice?.Trim() ?? string.Empty,
                PromptText = tts.PromptText?.Trim() ?? string.Empty,
                PromptLang = string.IsNullOrWhiteSpace(tts.PromptLang) ? "zh" : tts.PromptLang.Trim(),
                TextLang = string.IsNullOrWhiteSpace(tts.TextLang) ? "auto" : tts.TextLang.Trim(),
                Speed = Math.Clamp(tts.Speed <= 0 ? 1.0 : tts.Speed, 0.5, 2.0),
                EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(tts.EdgePitchHz),
                EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(tts.EdgeRatePct),
                RequiresLocalRefAudio = engine == TtsEngineKinds.GptSovits,
                RequiresApiKey = engine is TtsEngineKinds.OpenAiCompatible or TtsEngineKinds.FishAudio
            }
        };

        var dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmpPath = destinationFilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
                var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
                var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var entryStream = manifestEntry.Open())
                    entryStream.Write(manifestBytes, 0, manifestBytes.Length);

                WriteAssetEntry(archive, idleEntry, idlePath);
                WriteAssetEntry(archive, speakingEntry, speakingPath);
                WriteAssetEntry(archive, blinkEntry, blinkPath);
            }

            File.Move(tmpPath, destinationFilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    public CharacterCardImportResult ImportCard(string archiveFilePath)
    {
        if (string.IsNullOrWhiteSpace(archiveFilePath) || !File.Exists(archiveFilePath))
            throw new FileNotFoundException("Character card file not found.", archiveFilePath);

        var info = new FileInfo(archiveFilePath);
        if (info.Length <= 0)
            throw new InvalidOperationException("Character card file is empty.");
        if (info.Length > MaxArchiveBytes)
            throw new InvalidOperationException($"Character card exceeds the {MaxArchiveBytes / (1024 * 1024)} MB limit.");

        var newId = CustomCharacterStore.CreateNewCustomId();
        var createdAssets = false;

        try
        {
            using var fs = new FileStream(archiveFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            ValidateArchiveEntries(archive);

            var manifestEntry = FindEntryNormalized(archive, "manifest.json")
                ?? throw new InvalidOperationException("Invalid character card: missing manifest.json.");

            long totalRead = 0;
            var manifestBytes = ReadEntryBounded(manifestEntry, MaxManifestBytes, ref totalRead);
            var manifest = JsonSerializer.Deserialize<CharacterCardManifest>(manifestBytes, JsonOptions)
                ?? throw new InvalidOperationException("Invalid character card manifest.");

            if (manifest.FormatVersion < 1 || manifest.FormatVersion > CurrentFormatVersion)
                throw new InvalidOperationException($"Unsupported character card version: {manifest.FormatVersion}.");

            var displayName = TrimMax(manifest.DisplayName, CustomCharacterStore.MaxDisplayNameLength);
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = "Imported DJ";

            var avatarConfig = new CharacterAvatarConfig
            {
                Pixelate = manifest.Avatar?.Pixelate ?? false
            };

            if (!string.IsNullOrWhiteSpace(manifest.Avatar?.IdleAsset))
            {
                avatarConfig.IdleImageFile = ImportAssetFromArchive(archive, manifest.Avatar.IdleAsset, newId, "idle", ref totalRead);
                createdAssets = true;
            }
            if (!string.IsNullOrWhiteSpace(manifest.Avatar?.SpeakingAsset))
            {
                avatarConfig.SpeakingImageFile = ImportAssetFromArchive(archive, manifest.Avatar.SpeakingAsset, newId, "speaking", ref totalRead);
                createdAssets = true;
            }
            if (!string.IsNullOrWhiteSpace(manifest.Avatar?.BlinkAsset))
            {
                avatarConfig.BlinkImageFile = ImportAssetFromArchive(archive, manifest.Avatar.BlinkAsset, newId, "blink", ref totalRead);
                createdAssets = true;
            }

            var engine = TtsEngineKinds.Normalize(manifest.Tts?.Engine);
            var rawSpeed = manifest.Tts?.Speed ?? 1.0;
            var speed = !double.IsFinite(rawSpeed) || rawSpeed <= 0 ? 1.0 : Math.Clamp(rawSpeed, 0.5, 2.0);
            var ttsConfig = new CharacterTtsConfig
            {
                Engine = engine,
                BaseUrl = SanitizeExportBaseUrl(manifest.Tts?.BaseUrl),
                Model = TrimMax(manifest.Tts?.Model, 120),
                Voice = TrimMax(manifest.Tts?.Voice, 120),
                // 导入强制置空本机路径，防止外部卡片引用任意宿主机文件
                RefAudioPath = string.Empty,
                PromptText = TrimMax(manifest.Tts?.PromptText, 500),
                PromptLang = string.IsNullOrWhiteSpace(manifest.Tts?.PromptLang) ? "zh" : TrimMax(manifest.Tts.PromptLang, 20),
                TextLang = string.IsNullOrWhiteSpace(manifest.Tts?.TextLang) ? "auto" : TrimMax(manifest.Tts.TextLang, 20),
                Speed = speed,
                EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(manifest.Tts?.EdgePitchHz ?? 0),
                EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(manifest.Tts?.EdgeRatePct ?? 0),
                ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(newId)
            };

            var profile = new CharacterProfile
            {
                Id = newId,
                DisplayName = displayName,
                Description = TrimMax(manifest.Description, CustomCharacterStore.MaxDescriptionLength),
                PersonalityPrompt = TrimMax(manifest.PersonalityPrompt, CustomCharacterStore.MaxPersonalityLength),
                AccentKey = CustomCharacterStore.NormalizeAccentKey(manifest.AccentKey),
                VoiceId = string.IsNullOrWhiteSpace(manifest.VoiceId) ? "female-shaonv" : TrimMax(manifest.VoiceId, 80),
                IsCustom = true,
                Avatar = avatarConfig,
                TtsConfig = ttsConfig
            };

            var needsLocalRefAudio = engine == TtsEngineKinds.GptSovits;
            var needsApiKey = engine is TtsEngineKinds.OpenAiCompatible or TtsEngineKinds.FishAudio;
            return new CharacterCardImportResult(profile, needsLocalRefAudio, needsApiKey);
        }
        catch
        {
            if (createdAssets)
                _store.DeleteCharacterAssets(newId);
            throw;
        }
    }

    private string ImportAssetFromArchive(
        ZipArchive archive,
        string entryPath,
        string characterId,
        string slot,
        ref long totalRead)
    {
        var normalized = NormalizeSafeEntryPath(entryPath);
        if (normalized == null || !normalized.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid asset path in character card.");

        var entry = FindEntryNormalized(archive, normalized)
            ?? throw new InvalidOperationException($"Missing asset entry: {normalized}");

        var bytes = ReadEntryBounded(entry, CustomCharacterStore.MaxAvatarFileBytes, ref totalRead);
        return _store.ImportAvatarImageBytes(characterId, slot, bytes, Path.GetExtension(normalized));
    }

    private static ZipArchiveEntry? FindEntryNormalized(ZipArchive archive, string normalizedTarget)
    {
        foreach (var entry in archive.Entries)
        {
            if (string.Equals(NormalizeSafeEntryPath(entry.FullName), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    private static void ValidateArchiveEntries(ZipArchive archive)
    {
        if (archive.Entries.Count > 16)
            throw new InvalidOperationException("Character card contains too many entries.");

        foreach (var entry in archive.Entries)
        {
            if (NormalizeSafeEntryPath(entry.FullName) == null)
                throw new InvalidOperationException($"Unsafe entry path in character card: {entry.FullName}");
        }
    }

    internal static string? NormalizeSafeEntryPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var normalized = raw.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':') || normalized.Contains(".."))
            return null;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > 2)
            return null;

        foreach (var seg in segments)
        {
            if (seg is "." or ".." || seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
        }

        return string.Join('/', segments);
    }

    private static byte[] ReadEntryBounded(ZipArchiveEntry entry, int entryMaxBytes, ref long totalRead)
    {
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long entryTotal = 0;
        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
                break;

            entryTotal += read;
            totalRead += read;
            if (entryTotal > entryMaxBytes || totalRead > MaxUncompressedBytes)
                throw new InvalidOperationException("Character card decompressed size exceeded safety limits.");

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static void WriteAssetEntry(ZipArchive archive, string entryName, string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(entryName) || string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return;

        var bytes = File.ReadAllBytes(sourcePath);
        if (bytes.Length == 0 || bytes.Length > CustomCharacterStore.MaxAvatarFileBytes)
            return;

        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    private static string SanitizeExportBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return string.Empty;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.Host}{path}"
            : $"{uri.Scheme}://{uri.Host}:{uri.Port}{path}";
    }

    private static string TrimMax(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private sealed class CharacterCardManifest
    {
        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string PersonalityPrompt { get; set; } = string.Empty;
        public string AccentKey { get; set; } = "haru";
        public string VoiceId { get; set; } = "female-shaonv";
        public CharacterCardAvatar? Avatar { get; set; }
        public CharacterCardTts? Tts { get; set; }
    }

    private sealed class CharacterCardAvatar
    {
        public bool Pixelate { get; set; }
        public string IdleAsset { get; set; } = string.Empty;
        public string SpeakingAsset { get; set; } = string.Empty;
        public string BlinkAsset { get; set; } = string.Empty;
    }

    private sealed class CharacterCardTts
    {
        public string Engine { get; set; } = TtsEngineKinds.Edge;
        public string BaseUrl { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Voice { get; set; } = string.Empty;
        public string PromptText { get; set; } = string.Empty;
        public string PromptLang { get; set; } = "zh";
        public string TextLang { get; set; } = "auto";
        public double Speed { get; set; } = 1.0;
        public int EdgePitchHz { get; set; }
        public int EdgeRatePct { get; set; }
        public bool RequiresLocalRefAudio { get; set; }
        public bool RequiresApiKey { get; set; }
    }
}
