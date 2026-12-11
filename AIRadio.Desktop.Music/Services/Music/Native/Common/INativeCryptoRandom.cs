using System;
using System.Security.Cryptography;

namespace AIRadio.NativeProviders.Common;

/// <summary>
/// Clock and randomness abstraction for native provider cryptography and request building.
/// Production code uses <see cref="SystemNativeRuntime"/>; differential tests inject deterministic values.
/// </summary>
public interface INativeRuntime
{
    DateTimeOffset UtcNow { get; }
    void FillRandomBytes(Span<byte> destination);
    int NextInt(int maxExclusive);
}

public sealed class SystemNativeRuntime : INativeRuntime
{
    public static SystemNativeRuntime Shared { get; } = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public void FillRandomBytes(Span<byte> destination)
        => RandomNumberGenerator.Fill(destination);

    public int NextInt(int maxExclusive)
        => RandomNumberGenerator.GetInt32(maxExclusive);
}
