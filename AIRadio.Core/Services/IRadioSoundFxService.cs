using System;

namespace AIRadio.Desktop.Services;

public enum RadioFxKind
{
    /// <summary>FM 调频扫频：快速频率滑动与带通白噪声脉冲，用于 DJ 串场播报前过渡。</summary>
    TuningSweep,

    /// <summary>台呼微鸣音：双音清脆复古提示音，用于换台/节目单刷新。</summary>
    StationChime
}

public interface IRadioSoundFxService : IDisposable
{
    bool IsEnabled { get; set; }
    float Volume { get; set; }
    void PlayFx(RadioFxKind kind);
    byte[] GetSynthesizedPcm(RadioFxKind kind);
}

/// <summary>无音效输出占位实现（用于无硬件单元测试或未配置音效引擎的宿主）。</summary>
public sealed class NullRadioSoundFxService : IRadioSoundFxService
{
    public bool IsEnabled { get; set; }
    public float Volume { get; set; } = 0.8f;
    public void PlayFx(RadioFxKind kind) { }
    public byte[] GetSynthesizedPcm(RadioFxKind kind) => Array.Empty<byte>();
    public void Dispose() { }
}
