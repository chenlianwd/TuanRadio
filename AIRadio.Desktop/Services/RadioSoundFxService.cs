using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 复古电台声音质感引擎：波形由两端共用的程序化合成生成（44.1kHz 16-bit PCM），这里只负责用 NAudio 播放。
/// </summary>
public class RadioSoundFxService : IRadioSoundFxService
{
    private const int SampleRate = RadioSoundFxSynthesizer.SampleRate;
    private static readonly byte[] TuningSweepPcm = RadioSoundFxSynthesizer.TuningSweep();
    private static readonly byte[] StationChimePcm = RadioSoundFxSynthesizer.StationChime();

    private readonly ConcurrentDictionary<WaveOutEvent, byte> _activeOutputs = new();
    private int _disposed;

    public bool IsEnabled { get; set; } = true;
    private float _volume = 0.8f;
    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public byte[] GetSynthesizedPcm(RadioFxKind kind) => kind switch
    {
        RadioFxKind.StationChime => StationChimePcm,
        _ => TuningSweepPcm
    };

    public void PlayFx(RadioFxKind kind)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
            return;

        var pcm = GetSynthesizedPcm(kind);
        if (pcm.Length == 0)
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            MemoryStream? ms = null;
            RawSourceWaveStream? raw = null;
            WaveOutEvent? waveOut = null;

            try
            {
                ms = new MemoryStream(pcm);
                raw = new RawSourceWaveStream(ms, new WaveFormat(SampleRate, 16, 1));
                waveOut = new WaveOutEvent { DesiredLatency = 80 };
                waveOut.Init(raw);
                try { waveOut.Volume = Math.Clamp(Volume, 0f, 1f); } catch { }

                _activeOutputs.TryAdd(waveOut, 0);

                waveOut.PlaybackStopped += (s, e) =>
                {
                    _activeOutputs.TryRemove(waveOut, out byte _);
                    try
                    {
                        waveOut.Dispose();
                        raw.Dispose();
                        ms.Dispose();
                    }
                    catch { }
                };

                waveOut.Play();
            }
            catch (Exception ex)
            {
                if (waveOut != null)
                    _activeOutputs.TryRemove(waveOut, out byte _);

                // 无音频设备/驱动不可用时降级静默，不影响主流程
                Log.Debug(ex, "RadioSoundFx playback skipped or failed on current device");
                try { waveOut?.Dispose(); } catch { }
                try { raw?.Dispose(); } catch { }
                try { ms?.Dispose(); } catch { }
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var output in _activeOutputs.Keys)
        {
            try
            {
                output.Stop();
                output.Dispose();
            }
            catch { }
        }
        _activeOutputs.Clear();
    }
}
