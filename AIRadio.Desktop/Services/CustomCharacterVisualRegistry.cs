using System;
using System.Collections.Generic;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 自定义主播视觉快照（供头像控件与专属识别色转换器跨视图零侵入查询）。
/// </summary>
public sealed record CustomCharacterVisualInfo(
    string CharacterId,
    string DisplayName,
    string AccentKey,
    bool Pixelate,
    string? IdleImagePath,
    string? SpeakingImagePath,
    string? BlinkImagePath,
    long Version);

/// <summary>
/// 进程级线程安全自定义主播视觉注册表。
/// 由 CustomCharacterStore / SettingsViewModel 在加载与保存后刷新，
/// 供 DjPixelAvatarView（主窗口、选主播弹层、聊天历史）与 CharacterAccentConverter 实时读取。
/// </summary>
public static class CustomCharacterVisualRegistry
{
    private static readonly object Gate = new();
    private static Dictionary<string, CustomCharacterVisualInfo> _byId = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _nameToId = new(StringComparer.OrdinalIgnoreCase);
    private static long _version;

    public static event Action? Changed;

    public static long CurrentVersion
    {
        get { lock (Gate) return _version; }
    }

    public static void ReplaceAll(IEnumerable<CustomCharacterVisualInfo> entries)
    {
        var nextById = new Dictionary<string, CustomCharacterVisualInfo>(StringComparer.OrdinalIgnoreCase);
        var nextNameToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long ver;

        lock (Gate)
        {
            ver = ++_version;
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.CharacterId))
                    continue;
                var stamped = entry with { Version = ver };
                nextById[stamped.CharacterId] = stamped;
                if (!string.IsNullOrWhiteSpace(stamped.DisplayName) && !nextNameToId.ContainsKey(stamped.DisplayName))
                    nextNameToId[stamped.DisplayName] = stamped.CharacterId;
            }

            _byId = nextById;
            _nameToId = nextNameToId;
        }

        Changed?.Invoke();
    }

    public static void Upsert(CustomCharacterVisualInfo entry)
    {
        if (string.IsNullOrWhiteSpace(entry.CharacterId))
            return;

        lock (Gate)
        {
            var ver = ++_version;
            var stamped = entry with { Version = ver };
            _byId[stamped.CharacterId] = stamped;
            RebuildNameIndexLocked();
        }

        Changed?.Invoke();
    }

    public static void Remove(string characterId)
    {
        if (string.IsNullOrWhiteSpace(characterId))
            return;

        var removed = false;
        lock (Gate)
        {
            removed = _byId.Remove(characterId.Trim());
            if (removed)
            {
                _version++;
                RebuildNameIndexLocked();
            }
        }

        if (removed)
            Changed?.Invoke();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            _byId.Clear();
            _nameToId.Clear();
            _version++;
        }

        Changed?.Invoke();
    }

    public static bool TryGet(string? idOrName, out CustomCharacterVisualInfo info)
    {
        if (!string.IsNullOrWhiteSpace(idOrName))
        {
            var key = idOrName.Trim();
            lock (Gate)
            {
                if (_byId.TryGetValue(key, out info!))
                    return true;
                if (_nameToId.TryGetValue(key, out var resolvedId) && _byId.TryGetValue(resolvedId, out info!))
                    return true;
            }
        }

        info = null!;
        return false;
    }

    public static string? TryGetAccentKey(string? idOrName)
        => TryGet(idOrName, out var info) && !string.IsNullOrWhiteSpace(info.AccentKey)
            ? info.AccentKey
            : null;

    private static void RebuildNameIndexLocked()
    {
        _nameToId.Clear();
        foreach (var kv in _byId)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value.DisplayName) && !_nameToId.ContainsKey(kv.Value.DisplayName))
                _nameToId[kv.Value.DisplayName] = kv.Key;
        }
    }
}
