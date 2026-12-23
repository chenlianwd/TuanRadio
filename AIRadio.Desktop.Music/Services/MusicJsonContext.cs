using System.Collections.Generic;
using System.Text.Json.Serialization;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 音乐域默认（紧凑、PascalCase）JSON 源生成上下文，消除裁剪模式下的反射序列化（IL2026）。
/// </summary>
#if !TUANRADIO_PUBLIC
[JsonSerializable(typeof(KugouDeviceIdentity))]
#endif
[JsonSerializable(typeof(LocalLibraryProvider.LocalLibraryIndex))]
[JsonSerializable(typeof(OpenSubsonicProvider.ServerConfig))]
internal sealed partial class MusicCompactJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 音乐域持久化（缩进、camelCase）JSON 源生成上下文，与既有磁盘文件格式逐字段兼容。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PodcastStorage.PodcastStoreSnapshot))]
[JsonSerializable(typeof(List<CustomRadioStorage.CustomStationRecord>))]
#if !TUANRADIO_PUBLIC
[JsonSerializable(typeof(KugouPlaylistCacheStore.KugouPlaylistCacheSnapshot))]
#endif
internal sealed partial class MusicIndentedCamelJsonContext : JsonSerializerContext
{
}
