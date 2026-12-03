using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 本地自定义主播持久化与图片资产管理接口。
/// </summary>
public interface ICustomCharacterStore
{
    string CharactersFilePath { get; }
    string AssetsRootDirectory { get; }

    IReadOnlyList<CharacterProfile> LoadAll();
    void SaveAll(IEnumerable<CharacterProfile> customCharacters);
    string ImportAvatarImage(string characterId, string slot, string sourceFilePath);
    string ImportAvatarImageBytes(string characterId, string slot, byte[] imageBytes, string? extensionHint = null);
    void DeleteCharacterAssets(string characterId);
    string? ResolveAssetPath(string characterId, string? relativeFileName);
    void SyncVisualRegistry(IEnumerable<CharacterProfile> customCharacters);
}

/// <summary>
/// 本地自定义主播存储实现：
/// 元数据原子写入 %APPDATA%\AIRadio\characters.json，头像资产隔离存于 characters\{id}\ 目录。
/// 所有自定义 API Key 均交由 ISecureStorage 管理，绝不落盘到此文件。
/// </summary>
public sealed class CustomCharacterStore : ICustomCharacterStore
{
    public const int MaxCustomCharacters = 40;
    public const int MaxAvatarFileBytes = 2 * 1024 * 1024;
    public const int MaxDisplayNameLength = 40;
    public const int MaxDescriptionLength = 120;
    public const int MaxPersonalityLength = 4000;

    private static readonly Regex SafeIdRegex = new("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidAccentKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "haru", "hiyori", "mao", "mark", "natori", "ren"
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();

    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIRadio");

    public string CharactersFilePath { get; }
    public string AssetsRootDirectory { get; }

    public CustomCharacterStore(string? baseDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? DefaultDataDirectory : baseDirectory;
        CharactersFilePath = Path.Combine(root, "characters.json");
        AssetsRootDirectory = Path.Combine(root, "characters");
    }

    public static string CreateNewCustomId() => $"custom_{Guid.NewGuid():N}"[..19];

    public static string NormalizeAccentKey(string? accentKey)
    {
        if (!string.IsNullOrWhiteSpace(accentKey))
        {
            var trimmed = accentKey.Trim().ToLowerInvariant();
            if (ValidAccentKeys.Contains(trimmed))
                return trimmed;
        }
        return "haru";
    }

    public static string GetTtsApiKeySlot(string characterId)
        => $"tuanradio_tts_{SanitizeId(characterId)}";

    public IReadOnlyList<CharacterProfile> LoadAll()
    {
        lock (_gate)
        {
            if (!File.Exists(CharactersFilePath))
                return Array.Empty<CharacterProfile>();

            try
            {
                var json = File.ReadAllText(CharactersFilePath);
                var doc = JsonSerializer.Deserialize<CustomCharacterFilePayload>(json, JsonOptions);
                if (doc?.Characters == null || doc.Characters.Count == 0)
                    return Array.Empty<CharacterProfile>();

                var builtInIds = new HashSet<string>(
                    CharacterProfile.Presets.Select(p => p.Id),
                    StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var results = new List<CharacterProfile>();

                foreach (var dto in doc.Characters)
                {
                    if (results.Count >= MaxCustomCharacters)
                        break;
                    var id = SanitizeId(dto.Id);
                    if (string.IsNullOrEmpty(id) || builtInIds.Contains(id) || !seen.Add(id))
                        continue;

                    results.Add(FromDto(dto, id));
                }

                return results;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to load custom characters from {Path}", CharactersFilePath);
                return Array.Empty<CharacterProfile>();
            }
        }
    }

    public void SaveAll(IEnumerable<CharacterProfile> customCharacters)
    {
        lock (_gate)
        {
            var builtInIds = new HashSet<string>(
                CharacterProfile.Presets.Select(p => p.Id),
                StringComparer.OrdinalIgnoreCase);
            var list = new List<CustomCharacterDto>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var profile in customCharacters)
            {
                if (!profile.IsCustom || list.Count >= MaxCustomCharacters)
                    continue;

                var id = SanitizeId(profile.Id);
                if (string.IsNullOrEmpty(id) || builtInIds.Contains(id) || !seen.Add(id))
                    continue;

                list.Add(ToDto(profile, id));
            }

            var payload = new CustomCharacterFilePayload
            {
                FormatVersion = 1,
                Characters = list
            };

            var dir = Path.GetDirectoryName(CharactersFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tmpPath = CharactersFilePath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                var json = JsonSerializer.Serialize(payload, JsonOptions);
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, CharactersFilePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                    // best effort cleanup
                }
            }
        }
    }

    public string ImportAvatarImage(string characterId, string slot, string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("Avatar image file not found.", sourceFilePath);

        var fileInfo = new FileInfo(sourceFilePath);
        if (fileInfo.Length <= 0)
            throw new InvalidOperationException("Avatar image file is empty.");
        if (fileInfo.Length > MaxAvatarFileBytes)
            throw new InvalidOperationException($"Avatar image exceeds the {MaxAvatarFileBytes / (1024 * 1024)} MB limit.");

        var bytes = File.ReadAllBytes(sourceFilePath);
        return ImportAvatarImageBytes(characterId, slot, bytes, Path.GetExtension(sourceFilePath));
    }

    public string ImportAvatarImageBytes(string characterId, string slot, byte[] imageBytes, string? extensionHint = null)
    {
        var safeId = SanitizeId(characterId);
        if (string.IsNullOrEmpty(safeId))
            throw new ArgumentException("Invalid character ID.", nameof(characterId));

        var safeSlot = NormalizeSlot(slot);
        if (imageBytes == null || imageBytes.Length == 0)
            throw new InvalidOperationException("Avatar image is empty.");
        if (imageBytes.Length > MaxAvatarFileBytes)
            throw new InvalidOperationException($"Avatar image exceeds the {MaxAvatarFileBytes / (1024 * 1024)} MB limit.");

        var detectedExt = DetectSupportedImageExtension(imageBytes);
        if (detectedExt == null)
            throw new InvalidOperationException("Unsupported image format. Please choose PNG, JPEG, WebP, or BMP.");

        lock (_gate)
        {
            var charDir = Path.Combine(AssetsRootDirectory, safeId);
            Directory.CreateDirectory(charDir);

            // 清理同一槽位旧扩展名文件，避免目录下残留孤儿文件
            foreach (var existing in Directory.EnumerateFiles(charDir, $"{safeSlot}.*"))
            {
                try { File.Delete(existing); } catch { }
            }

            var fileName = $"{safeSlot}{detectedExt}";
            var destPath = Path.Combine(charDir, fileName);
            var tmpPath = destPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmpPath, imageBytes);
                File.Move(tmpPath, destPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }

            return fileName;
        }
    }

    public void DeleteCharacterAssets(string characterId)
    {
        var safeId = SanitizeId(characterId);
        if (string.IsNullOrEmpty(safeId))
            return;

        lock (_gate)
        {
            var charDir = Path.Combine(AssetsRootDirectory, safeId);
            if (!Directory.Exists(charDir))
                return;

            try
            {
                Directory.Delete(charDir, recursive: true);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not delete custom character asset directory for {Id}", safeId);
            }
        }
    }

    public string? ResolveAssetPath(string characterId, string? relativeFileName)
    {
        var safeId = SanitizeId(characterId);
        if (string.IsNullOrEmpty(safeId) || string.IsNullOrWhiteSpace(relativeFileName))
            return null;

        var trimmed = relativeFileName.Trim();
        // 严格要求单段文件名，防路径穿越（../ 或盘符或分隔符）
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..") || Path.IsPathRooted(trimmed))
            return null;
        if (!string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
            return null;

        var fullRoot = Path.GetFullPath(Path.Combine(AssetsRootDirectory, safeId));
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, trimmed));
        if (!candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;

        return File.Exists(candidate) ? candidate : null;
    }

    public void SyncVisualRegistry(IEnumerable<CharacterProfile> customCharacters)
    {
        var entries = new List<CustomCharacterVisualInfo>();
        foreach (var profile in customCharacters)
        {
            if (!profile.IsCustom || string.IsNullOrWhiteSpace(profile.Id))
                continue;

            var avatar = profile.Avatar;
            entries.Add(new CustomCharacterVisualInfo(
                CharacterId: profile.Id,
                DisplayName: profile.DisplayName,
                AccentKey: NormalizeAccentKey(profile.AccentKey),
                Pixelate: avatar?.Pixelate ?? false,
                IdleImagePath: ResolveAssetPath(profile.Id, avatar?.IdleImageFile),
                SpeakingImagePath: ResolveAssetPath(profile.Id, avatar?.SpeakingImageFile),
                BlinkImagePath: ResolveAssetPath(profile.Id, avatar?.BlinkImageFile),
                Version: 0));
        }

        CustomCharacterVisualRegistry.ReplaceAll(entries);
    }

    /// <summary>
    /// 按文件头魔数验证受支持的图片格式（PNG / JPEG / WebP / BMP）。
    /// </summary>
    public static string? DetectSupportedImageExtension(byte[] bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ".png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return ".webp";
        }

        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return ".bmp";

        return null;
    }

    internal static string SanitizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var trimmed = raw.Trim();
        return SafeIdRegex.IsMatch(trimmed) ? trimmed : string.Empty;
    }

    private static string NormalizeSlot(string? slot) => (slot?.Trim().ToLowerInvariant()) switch
    {
        "speaking" => "speaking",
        "blink" => "blink",
        _ => "idle"
    };

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static CharacterProfile FromDto(CustomCharacterDto dto, string id)
    {
        var name = Truncate(dto.DisplayName, MaxDisplayNameLength);
        if (string.IsNullOrEmpty(name))
            name = "Custom DJ";

        var desc = Truncate(dto.Description, MaxDescriptionLength);
        var personality = Truncate(dto.PersonalityPrompt, MaxPersonalityLength);
        var voiceId = string.IsNullOrWhiteSpace(dto.VoiceId) ? "female-shaonv" : dto.VoiceId.Trim();

        var avatar = dto.Avatar != null
            ? new CharacterAvatarConfig
            {
                Pixelate = dto.Avatar.Pixelate,
                IdleImageFile = SanitizeFileName(dto.Avatar.IdleImageFile),
                SpeakingImageFile = SanitizeFileName(dto.Avatar.SpeakingImageFile),
                BlinkImageFile = SanitizeFileName(dto.Avatar.BlinkImageFile)
            }
            : new CharacterAvatarConfig();

        var tts = dto.TtsConfig != null
            ? new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.Normalize(dto.TtsConfig.Engine),
                BaseUrl = dto.TtsConfig.BaseUrl?.Trim() ?? string.Empty,
                Model = dto.TtsConfig.Model?.Trim() ?? string.Empty,
                Voice = dto.TtsConfig.Voice?.Trim() ?? string.Empty,
                RefAudioPath = dto.TtsConfig.RefAudioPath?.Trim() ?? string.Empty,
                PromptText = dto.TtsConfig.PromptText?.Trim() ?? string.Empty,
                PromptLang = string.IsNullOrWhiteSpace(dto.TtsConfig.PromptLang) ? "zh" : dto.TtsConfig.PromptLang.Trim(),
                TextLang = string.IsNullOrWhiteSpace(dto.TtsConfig.TextLang) ? "auto" : dto.TtsConfig.TextLang.Trim(),
                Speed = Math.Clamp(dto.TtsConfig.Speed <= 0 ? 1.0 : dto.TtsConfig.Speed, 0.5, 2.0),
                EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(dto.TtsConfig.EdgePitchHz),
                EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(dto.TtsConfig.EdgeRatePct),
                ApiKeySlot = string.IsNullOrWhiteSpace(dto.TtsConfig.ApiKeySlot)
                    ? GetTtsApiKeySlot(id)
                    : dto.TtsConfig.ApiKeySlot.Trim()
            }
            : new CharacterTtsConfig { ApiKeySlot = GetTtsApiKeySlot(id) };

        return new CharacterProfile
        {
            Id = id,
            DisplayName = name,
            Description = desc,
            VoiceId = voiceId,
            PersonalityPrompt = personality,
            IsCustom = true,
            AccentKey = NormalizeAccentKey(dto.AccentKey),
            Avatar = avatar,
            TtsConfig = tts
        };
    }

    private static CustomCharacterDto ToDto(CharacterProfile profile, string id)
    {
        var avatar = profile.Avatar ?? new CharacterAvatarConfig();
        var tts = profile.TtsConfig ?? new CharacterTtsConfig();

        return new CustomCharacterDto
        {
            Id = id,
            DisplayName = Truncate(profile.DisplayName, MaxDisplayNameLength),
            Description = Truncate(profile.Description, MaxDescriptionLength),
            VoiceId = string.IsNullOrWhiteSpace(profile.VoiceId) ? "female-shaonv" : profile.VoiceId.Trim(),
            PersonalityPrompt = Truncate(profile.PersonalityPrompt, MaxPersonalityLength),
            AccentKey = NormalizeAccentKey(profile.AccentKey),
            Avatar = new CharacterAvatarDto
            {
                Pixelate = avatar.Pixelate,
                IdleImageFile = SanitizeFileName(avatar.IdleImageFile),
                SpeakingImageFile = SanitizeFileName(avatar.SpeakingImageFile),
                BlinkImageFile = SanitizeFileName(avatar.BlinkImageFile)
            },
            TtsConfig = new CharacterTtsDto
            {
                Engine = TtsEngineKinds.Normalize(tts.Engine),
                BaseUrl = tts.BaseUrl?.Trim() ?? string.Empty,
                Model = tts.Model?.Trim() ?? string.Empty,
                Voice = tts.Voice?.Trim() ?? string.Empty,
                RefAudioPath = tts.RefAudioPath?.Trim() ?? string.Empty,
                PromptText = tts.PromptText?.Trim() ?? string.Empty,
                PromptLang = string.IsNullOrWhiteSpace(tts.PromptLang) ? "zh" : tts.PromptLang.Trim(),
                TextLang = string.IsNullOrWhiteSpace(tts.TextLang) ? "auto" : tts.TextLang.Trim(),
                Speed = Math.Clamp(tts.Speed <= 0 ? 1.0 : tts.Speed, 0.5, 2.0),
                EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(tts.EdgePitchHz),
                EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(tts.EdgeRatePct),
                ApiKeySlot = string.IsNullOrWhiteSpace(tts.ApiKeySlot) ? GetTtsApiKeySlot(id) : tts.ApiKeySlot.Trim()
            }
        };
    }

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        var trimmed = name.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..") || Path.IsPathRooted(trimmed))
            return string.Empty;
        return Path.GetFileName(trimmed);
    }

    private sealed class CustomCharacterFilePayload
    {
        public int FormatVersion { get; set; } = 1;
        public List<CustomCharacterDto> Characters { get; set; } = new();
    }

    private sealed class CustomCharacterDto
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string VoiceId { get; set; } = string.Empty;
        public string PersonalityPrompt { get; set; } = string.Empty;
        public string AccentKey { get; set; } = "haru";
        public CharacterAvatarDto? Avatar { get; set; }
        public CharacterTtsDto? TtsConfig { get; set; }
    }

    private sealed class CharacterAvatarDto
    {
        public bool Pixelate { get; set; }
        public string IdleImageFile { get; set; } = string.Empty;
        public string SpeakingImageFile { get; set; } = string.Empty;
        public string BlinkImageFile { get; set; } = string.Empty;
    }

    private sealed class CharacterTtsDto
    {
        public string Engine { get; set; } = TtsEngineKinds.Edge;
        public string BaseUrl { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Voice { get; set; } = string.Empty;
        public string RefAudioPath { get; set; } = string.Empty;
        public string PromptText { get; set; } = string.Empty;
        public string PromptLang { get; set; } = "zh";
        public string TextLang { get; set; } = "auto";
        public double Speed { get; set; } = 1.0;
        public int EdgePitchHz { get; set; }
        public int EdgeRatePct { get; set; }
        public string ApiKeySlot { get; set; } = string.Empty;
    }
}
