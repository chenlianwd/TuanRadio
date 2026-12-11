using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// Windows 桌面端 TTS 人声播放实现（基于 NAudio WaveOutEvent + TtsLevelTap）。
/// </summary>
public sealed class NaudioTtsOutput : ITtsOutput
{
    private readonly object _stateGate = new();
    private WaveOutEvent? _output;
    private WaveStream? _reader;
    private EventHandler<StoppedEventArgs>? _stoppedHandler;
    private string? _currentFile;
    private int _activeSessionId;
    private int _disposed;

    public bool IsPlaying
    {
        get
        {
            lock (_stateGate)
            {
                return _output?.PlaybackState == NAudio.Wave.PlaybackState.Playing;
            }
        }
    }

    public event Action<float>? LevelChanged;
    public event Action<int, Exception?>? PlaybackStopped;

    public void Start(byte[] audioData, string extension, int sessionId, float volume)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Stop();

        var tempPath = WriteTempFile(audioData, extension);
        WaveStream? reader = null;
        WaveOutEvent? output = null;
        var committed = false;
        try
        {
            reader = CreateReader(tempPath);
            // 播放链内嵌音量探针：徽章辉光跟随真实音量，不依赖系统 loopback（蓝牙 HFP 下频谱采不到数据）
            var tap = new TtsLevelTap(reader, level => LevelChanged?.Invoke(level));
            output = new WaveOutEvent { DesiredLatency = 120 };
            output.Init(tap);
            TrySetVolume(output, volume);
            EventHandler<StoppedEventArgs> stoppedHandler = (_, e) => OnPlaybackStopped(e, sessionId, tempPath);
            output.PlaybackStopped += stoppedHandler;

            lock (_stateGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    output.PlaybackStopped -= stoppedHandler;
                    DisposeResources(output, reader, tempPath);
                    return;
                }

                _reader = reader;
                _output = output;
                _stoppedHandler = stoppedHandler;
                _currentFile = tempPath;
                _activeSessionId = sessionId;
                committed = true;
            }

            output.Play();
            var signature = BitConverter.ToString(audioData.Take(Math.Min(8, audioData.Length)).ToArray());
            Log.Information("TTS NAudio playback started: {Bytes} bytes, header={Header}, file={File}", audioData.Length, signature, tempPath);
        }
        catch
        {
            Stop();
            if (!committed)
                DisposeResources(output, reader, tempPath);
            else
                CleanupFile(tempPath);
            throw;
        }
    }

    public void Pause()
    {
        WaveOutEvent? output;
        lock (_stateGate)
        {
            output = _output;
        }

        try { output?.Pause(); } catch (Exception ex) { Log.Debug(ex, "TTS pause failed"); }
        // 暂停后探针不再被读、事件停发（且 IsSpeaking 保持 true）：
        // 显式归零让徽章辉光落回基线呼吸暂停，而非冻结在暂停前峰值恒亮
        LevelChanged?.Invoke(0f);
    }

    public void Resume()
    {
        WaveOutEvent? output;
        lock (_stateGate)
        {
            output = _output;
        }

        try { output?.Play(); } catch (Exception ex) { Log.Debug(ex, "TTS resume failed"); }
    }

    public void Stop()
    {
        WaveOutEvent? output;
        WaveStream? reader;
        string? file;

        lock (_stateGate)
        {
            output = _output;
            reader = _reader;
            file = _currentFile;
            if (output != null && _stoppedHandler != null)
                output.PlaybackStopped -= _stoppedHandler;
            _stoppedHandler = null;
            _output = null;
            _reader = null;
            _currentFile = null;
            _activeSessionId = 0;
        }

        DisposeResources(output, reader, file);
        // 强停路径没有 EOF 读，探针停在最后峰值：显式归零，防残留电平带入下一说话段首帧
        LevelChanged?.Invoke(0f);
    }

    public void SetVolume(float volume)
    {
        WaveOutEvent? output;
        lock (_stateGate)
        {
            output = _output;
        }

        if (output != null)
            TrySetVolume(output, volume);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Stop();
    }

    private void OnPlaybackStopped(StoppedEventArgs e, int sessionId, string tempPath)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        WaveOutEvent? output;
        WaveStream? reader;
        lock (_stateGate)
        {
            if (_activeSessionId != sessionId || _currentFile != tempPath)
                return;

            output = _output;
            reader = _reader;
            if (output != null && _stoppedHandler != null)
                output.PlaybackStopped -= _stoppedHandler;
            _stoppedHandler = null;
            _output = null;
            _reader = null;
            _currentFile = null;
            _activeSessionId = 0;
        }

        if (e.Exception != null)
            Log.Warning(e.Exception, "TTS NAudio playback failed");
        else
            Log.Information("TTS playback ended");

        PlaybackStopped?.Invoke(sessionId, e.Exception);

        // NAudio raises PlaybackStopped from its playback thread or captured sync context;
        // release native resources off-thread so the callback path stays short and non-reentrant.
        _ = Task.Run(() => DisposeResources(output, reader, tempPath));
    }

    private static string WriteTempFile(byte[] audioData, string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tts_{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, audioData);
        return path;
    }

    private static WaveStream CreateReader(string filePath)
    {
        if (filePath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var wavReader = new WaveFileReader(filePath);
                if (wavReader.WaveFormat.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat)
                    return wavReader;
                wavReader.Dispose();
            }
            catch
            {
                // 压缩格式 WAV 回退给 MediaFoundationReader 解码
            }
        }

        return new MediaFoundationReader(filePath);
    }

    private static void TrySetVolume(WaveOutEvent output, float volume)
    {
        try
        {
            output.Volume = Math.Clamp(volume, 0f, 1f);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to set TTS output volume; continuing with device default volume");
        }
    }

    private static void CleanupFile(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            try { File.Delete(path); } catch { }
    }

    private static void DisposeResources(WaveOutEvent? output, WaveStream? reader, string? file)
    {
        try { output?.Stop(); } catch (Exception ex) { Log.Debug(ex, "TTS output stop failed during cleanup"); }
        try { output?.Dispose(); } catch (Exception ex) { Log.Debug(ex, "TTS output dispose failed during cleanup"); }
        try { reader?.Dispose(); } catch (Exception ex) { Log.Debug(ex, "TTS reader dispose failed during cleanup"); }
        CleanupFile(file ?? string.Empty);
    }
}
