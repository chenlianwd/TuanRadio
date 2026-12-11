using System;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 跨平台频谱数据源契约（Windows 由 WASAPI 回环 FFT 提供，Android 可接模拟或可视化采样）。
/// </summary>
public interface ISpectrumSource : IDisposable
{
    event Action<float[]>? SpectrumReady;
    void Start();
    void SetPlaybackActiveProvider(Func<bool>? isPlaybackActive);
}

/// <summary>无硬件占位频谱源。</summary>
public sealed class NullSpectrumSource : ISpectrumSource
{
    public event Action<float[]>? SpectrumReady { add { } remove { } }
    public void Start() { }
    public void SetPlaybackActiveProvider(Func<bool>? isPlaybackActive) { }
    public void Dispose() { }
}
