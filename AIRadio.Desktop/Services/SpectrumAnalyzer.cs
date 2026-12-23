using System;
using System.Threading;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi;
using NAudio.Wave;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>用 WasapiLoopbackCapture 抓系统输出 + FFT，产生 32 频段频谱（子项目 3，替换 EmitSimulatedSpectrum）。</summary>
public sealed class SpectrumAnalyzer : ISpectrumSource, IOutputResumeMonitor
{
    private const int BandCount = SpectrumFft.BandCount;
    private const int FftSize = SpectrumFft.FftSize;
    private const int FallbackIntervalMs = 33;
    private const int RealSpectrumTimeoutMs = 180;
    // 低于此峰值时，真实回环数据通常只是设备底噪；让播放态视觉兜底接管，
    // 避免底噪不断刷新时间戳，导致频谱条永远停在最小高度。
    private const float RealSpectrumActivityThreshold = 0.08f;

    private readonly object _captureGate = new();
    private readonly object _rebindGate = new();
    private WasapiLoopbackCapture? _capture;
    private MMDeviceEnumerator? _devices;
    private OutputChangeListener? _outputChanges;
    private long _lastCaptureRebindAtMs;
    private Timer? _rebindRetryTimer;
    private volatile Func<bool>? _isPlaybackActive;
    private readonly Func<long> _getTimestamp;
    private readonly Timer _fallbackTimer;
    private readonly bool _initializeCapture;
    private long _sleepTimeMs;
    private Func<Action?>? _prepareRecovery;
    private sealed record PendingRecovery(long Deadline, Action Recover)
    {
        public int LoopbackSignal;
        public int SessionObserved;
        public long NextProbe = Deadline - 2000;
    }
    private readonly Func<bool?> _hasPlayerOutput;
    private PendingRecovery? _pendingRecovery;

    Func<Action?>? IOutputResumeMonitor.PrepareRecovery
    {
        get => _prepareRecovery;
        set => _prepareRecovery = value;
    }
    private readonly object _publishGate = new();
    private readonly float[] _buffer = new float[FftSize];
    private readonly SpectrumFft _fft = new();

    private int _bufferCount;
    private long _lastRealSpectrumAtMs;
    private int _fallbackWarningLogged;
    private int _disposed;
    private int _rebindConsecutiveFailures;
    private const int MaxRebindRetries = 5;

    public event Action<float[]>? SpectrumReady;

    public void SetPlaybackActiveProvider(Func<bool>? isPlaybackActive)
        => _isPlaybackActive = isPlaybackActive;

    public SpectrumAnalyzer(Func<bool>? isPlaybackActive = null)
        : this(isPlaybackActive, () => Environment.TickCount64, initializeCapture: true)
    {
    }

    internal SpectrumAnalyzer(
        Func<bool>? isPlaybackActive,
        Func<long> getTimestamp,
        bool initializeCapture, Func<bool?>? hasPlayerOutput = null)
    {
        _isPlaybackActive = isPlaybackActive;
        _getTimestamp = getTimestamp;
        _initializeCapture = initializeCapture;
        _hasPlayerOutput = hasPlayerOutput ?? (initializeCapture ? HasPlayerOutput : () => null);
        _fallbackTimer = new Timer(_ => EmitFallbackIfNeeded(), null, Timeout.Infinite, Timeout.Infinite);

        if (!initializeCapture)
        {
            _capture = null;
            return;
        }

        try
        {
            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnCaptureStopped;
        }
        catch (Exception ex)
        {
            // 无音频设备时仍允许播放态视觉兜底运行。
            Log.Warning(ex, "Spectrum loopback capture is unavailable; visual fallback remains available");
            _capture = null;
        }
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // 切换默认设备时旧端点可能仍在发静音包，不会触发 RecordingStopped。
        if (_initializeCapture && _outputChanges is null)
        {
            _outputChanges = new OutputChangeListener(() => RebindCapture("output changed or resumed"));
            _sleepTimeMs = GetSleepTimeMs();
            try
            {
                _devices = new MMDeviceEnumerator();
                System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(
                    _devices.RegisterEndpointNotificationCallback(_outputChanges));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Spectrum output device notifications unavailable");
            }
        }

        try
        {
            _capture?.StartRecording();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Spectrum loopback capture could not start; visual fallback remains available");
        }

        _fallbackTimer.Change(100, FallbackIntervalMs);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        // 重建窗口的竞态防护：旧实例已 detach 但在飞回调仍会进入，且此刻 _capture 可能
        // 已指向新实例——以 sender 为准取格式并校验仍是当前实例，否则与新建实例的回调
        // 互相踩踏共享缓冲/按错误格式解析
        if (sender is not WasapiLoopbackCapture active || !ReferenceEquals(active, _capture)) return;

        try
        {
            var format = active.WaveFormat;
            var channels = Math.Max(1, format.Channels);
            var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
            var blockAlign = format.BlockAlign > 0
                ? format.BlockAlign
                : channels * bytesPerSample;
            var frameCount = e.BytesRecorded / blockAlign;

            for (int frame = 0; frame < frameCount; frame++)
            {
                var frameOffset = frame * blockAlign;
                float mono = 0;
                for (int channel = 0; channel < channels; channel++)
                {
                    var sampleOffset = frameOffset + channel * bytesPerSample;
                    mono += ReadSample(e.Buffer, sampleOffset, bytesPerSample, format.Encoding);
                }

                _buffer[_bufferCount++] = mono / channels;
                if (_bufferCount >= FftSize)
                {
                    ProcessFft();
                    _bufferCount = 0;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Spectrum loopback data could not be processed");
            _bufferCount = 0;
        }
    }

    /// <summary>
    /// 回环采集绑定构造时的默认输出设备；设备移除或故障可能停止采集并触发 RecordingStopped。
    /// 冷却限流后按新默认设备重建，频谱随之恢复；期间由播放态视觉兜底接管。
    /// </summary>
    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_captureGate)
        {
            if (_capture is null || !ReferenceEquals(sender, _capture))
                return; // 陈旧实例（或实例已清空）的停止事件，忽略

            var now = _getTimestamp();
            if (now - _lastCaptureRebindAtMs < 30_000)
            {
                // 设备反复切换时限流，本次不重建；但停止的旧实例不会再发 RecordingStopped，
                // 必须安排一次冷却到期后的重建，否则真实频谱会静默死亡直到重启
                ScheduleCaptureRebindRetry();
                return;
            }
            _lastCaptureRebindAtMs = now;
        }

        // 停止通知可能就在采集线程上，不能在这里等待旧设备退出。
        ThreadPool.QueueUserWorkItem(_ => RebindCapture("capture stopped"));
    }

    /// <summary>冷却到期后的一次性重建兜底（Timer 回调线程）。</summary>
    private void ScheduleCaptureRebindRetry()
    {
        lock (_captureGate) // Monitor 可重入：允许在已持锁的 OnCaptureStopped 内调用
        {
            if (Volatile.Read(ref _disposed) != 0 || _rebindRetryTimer != null)
                return;

            _rebindRetryTimer = new Timer(
                _ => RebindCapture("delayed rebind after cooldown"),
                null,
                TimeSpan.FromSeconds(35),
                Timeout.InfiniteTimeSpan);
        }
    }

    // 唤醒、端点变化和旧实例停止可能同时到达。串行重建，最后一次通知按最新默认设备取流。
    private void RebindCapture(string reason)
    {
        lock (_rebindGate)
            RebindCaptureCore(reason);
    }

    private void RebindCaptureCore(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        WasapiLoopbackCapture? replacement = null;
        try
        {
            WasapiLoopbackCapture? previous;
            lock (_captureGate)
            {
                _rebindRetryTimer?.Dispose();
                _rebindRetryTimer = null;
                previous = _capture;
                _capture = null;
            }
            if (previous != null)
                StopAndDisposeCapture(previous);
            if (Volatile.Read(ref _disposed) != 0)
                return;

            replacement = new WasapiLoopbackCapture();
            replacement.DataAvailable += OnDataAvailable;
            replacement.RecordingStopped += OnCaptureStopped;
            lock (_captureGate)
            {
                _capture = replacement;
                // 旧设备缓冲的残留样本不得混入新设备的帧：重建即重置累积计数
                _bufferCount = 0;
                Interlocked.Exchange(ref _lastRealSpectrumAtMs, 0);
            }
            replacement.StartRecording();
            Volatile.Write(ref _rebindConsecutiveFailures, 0);
            Log.Information("Spectrum loopback capture rebound ({Reason})", reason);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Spectrum loopback capture rebind failed; visual fallback remains available");
            // StartRecording 失败的实例已挂在 _capture 上但永远不会开始录音，也不会触发
            // RecordingStopped：必须主动摘除并安排冷却重试，否则真实频谱永久失效直到重启
            if (replacement != null)
            {
                lock (_captureGate)
                {
                    if (ReferenceEquals(_capture, replacement))
                        _capture = null;
                }
                StopAndDisposeCapture(replacement);
            }
            // 持续失败（无回环设备等）时限制重试次数：无限每 35s 一次的告警循环没有意义
            if (Interlocked.Increment(ref _rebindConsecutiveFailures) <= MaxRebindRetries)
                ScheduleCaptureRebindRetry();
            else
                Log.Information(
                    "Spectrum loopback rebind gave up after {Count} consecutive failures; visual fallback only",
                    MaxRebindRetries);
        }
    }

    private void StopAndDisposeCapture(WasapiLoopbackCapture capture)
    {
        try
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnCaptureStopped;
            try { capture.StopRecording(); } catch { }
            capture.Dispose();
        }
        catch
        {
            // 清理路径不再向上抛：调用方处于 catch/收尾分支，再抛会让重建兜底中断
        }
    }

    private void ProcessFft()
    {
        var data = new float[BandCount];
        if (Volatile.Read(ref _pendingRecovery) is { } pending && _buffer.AsSpan().ContainsAnyExcept(0f))
            Volatile.Write(ref pending.LoopbackSignal, 1);
        BoostQuietFrame(_buffer);
        _fft.ComputeBands(_buffer, data);
        HandleCapturedSpectrum(data);
    }

    // 部分蓝牙端点的回环样本已经过音量衰减，整帧可能低于 FFT 的 -60 dB 显示下限。
    // 只调整分析缓冲区，忽略静音及一个 16 位量化单位以内的底噪，并限制最大增益。
    internal static void BoostQuietFrame(Span<float> samples)
    {
        float peak = 0;
        foreach (var sample in samples)
            peak = Math.Max(peak, Math.Abs(sample));
        if (peak <= 1f / 32768 || peak >= 0.02f)
            return;

        var gain = Math.Min(256f, 0.02f / peak);
        for (var i = 0; i < samples.Length; i++)
            samples[i] *= gain;
    }

    // 自动唤醒不一定发 PowerModeChanged。Windows 的两种启动计时分别包含和排除睡眠，
    // 差值不受调整系统时间、暂停播放或线程池延迟影响。
    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    [DllImport("kernel32.dll")]
    private static extern bool QueryUnbiasedInterruptTime(out ulong ticks);

    private static long GetSleepTimeMs() =>
        QueryUnbiasedInterruptTime(out var awake) ? (long)GetTickCount64() - (long)(awake / 10000) : 0;

    // 只查询唤醒后的短窗口。主动静音时也保留会话，避免反复重开。
    private static bool? HasPlayerOutput()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var manager = device.AudioSessionManager;
            try
            {
                // WASAPI 回环采集本身占用本进程的默认会话，电平包含其他应用的声音。
                // LibVLC 在独立会话播放。用系统返回的实例标识排除默认会话，不解析标识格式。
                var loopbackId = manager.AudioSessionControl.GetSessionInstanceIdentifier;
                var sessions = manager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    if (session.GetProcessID == Environment.ProcessId &&
                        session.State == AudioSessionState.AudioSessionStateActive &&
                        IsPlaybackSession(session.GetSessionInstanceIdentifier, loopbackId) &&
                        (session.SimpleAudioVolume.Mute || session.SimpleAudioVolume.Volume == 0 ||
                         session.AudioMeterInformation.MasterPeakValue > 0))
                        return true;
                }
                return false;
            }
            finally
            {
                manager.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not inspect playback session after wake");
            return null;
        }
    }

    internal static bool IsPlaybackSession(string sessionId, string loopbackId)
        => !string.IsNullOrEmpty(sessionId) && !string.Equals(sessionId, loopbackId, StringComparison.Ordinal);

    // 部分设备在唤醒后能启动采集，却一直没有有效样本，也不触发停止事件。
    // 给驱动一次额外的就绪时间。独立于播放恢复，即使播放器已经出声也要检查。
    private long _resumeCaptureDeadline;
    internal bool TakeCaptureRetry(long now)
    {
        var deadline = Volatile.Read(ref _resumeCaptureDeadline);
        if (deadline == 0 || now < deadline ||
            Interlocked.CompareExchange(ref _resumeCaptureDeadline, 0, deadline) != deadline)
            return false;
        var last = Interlocked.Read(ref _lastRealSpectrumAtMs);
        return last == 0 || last < deadline - 4000;
    }

    internal void CheckResume(long sleepTimeMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (sleepTimeMs - Interlocked.Exchange(ref _sleepTimeMs, sleepTimeMs) >= 1000)
        {
            Volatile.Write(ref _resumeCaptureDeadline, _getTimestamp() + 5000);
            _outputChanges?.OnResume();
            var recover = _prepareRecovery?.Invoke();
            Interlocked.Exchange(ref _pendingRecovery, recover == null ? null :
                new PendingRecovery(_getTimestamp() + 3000, recover));
            return;
        }

        if (TakeCaptureRetry(_getTimestamp()))
            _outputChanges?.OnResume();

        // 恢复设备后每隔 350ms 看一次本进程电平。仅查询失败时才用系统混音兜底。
        var pending = Volatile.Read(ref _pendingRecovery);
        if (pending == null)
            return;
        var now = _getTimestamp();
        var next = Volatile.Read(ref pending.NextProbe);
        if (now < next || Interlocked.CompareExchange(ref pending.NextProbe,
                now >= pending.Deadline ? long.MaxValue : Math.Min(now + 350, pending.Deadline), next) != next)
            return;
        var output = _hasPlayerOutput();
        if (output == true)
        {
            Interlocked.CompareExchange(ref _pendingRecovery, null, pending);
            return;
        }
        if (output == false)
            Volatile.Write(ref pending.SessionObserved, 1);
        if (now >= pending.Deadline &&
            ReferenceEquals(Interlocked.CompareExchange(ref _pendingRecovery, null, pending), pending) &&
            (Volatile.Read(ref pending.SessionObserved) != 0 || Volatile.Read(ref pending.LoopbackSignal) == 0))
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                try { pending.Recover(); }
                catch (Exception ex) { Log.Warning(ex, "Audio output recovery after resume failed"); }
            });
        }
    }

    private void EmitFallbackIfNeeded()
    {
        if (_initializeCapture && OperatingSystem.IsWindows())
            CheckResume(GetSleepTimeMs());
        if (_isPlaybackActive == null || Volatile.Read(ref _disposed) != 0)
            return;

        bool isPlaybackActive;
        try
        {
            isPlaybackActive = _isPlaybackActive();
        }
        catch
        {
            return;
        }

        if (!isPlaybackActive)
            return;

        var now = _getTimestamp();
        var lastRealSpectrumAtMs = Interlocked.Read(ref _lastRealSpectrumAtMs);
        if (lastRealSpectrumAtMs > 0 && now - lastRealSpectrumAtMs < RealSpectrumTimeoutMs)
            return;

        if (Interlocked.Exchange(ref _fallbackWarningLogged, 1) == 0)
        {
            Log.Warning("Spectrum loopback capture produced no recent data; using playback visual fallback");
        }

        PublishSpectrum(CreateFallbackSpectrum(now / 1000.0));
    }

    private void HandleCapturedSpectrum(float[] data)
    {
        var now = _getTimestamp();
        var hasMeaningfulSignal = false;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] >= RealSpectrumActivityThreshold)
            {
                hasMeaningfulSignal = true;
                break;
            }
        }

        if (hasMeaningfulSignal)
        {
            if (Volatile.Read(ref _pendingRecovery) is { } pending)
                Volatile.Write(ref pending.LoopbackSignal, 1);
            Interlocked.Exchange(ref _lastRealSpectrumAtMs, now);
            Interlocked.Exchange(ref _fallbackWarningLogged, 0);
            PublishSpectrum(data);
            return;
        }

        // 短暂静音沿用真实频谱；持续静音不更新时间戳，让播放态兜底接管。
        var lastRealSpectrumAtMs = Interlocked.Read(ref _lastRealSpectrumAtMs);
        if (lastRealSpectrumAtMs > 0 && now - lastRealSpectrumAtMs < RealSpectrumTimeoutMs)
            PublishSpectrum(data);
    }

    private void PublishSpectrum(float[] data)
    {
        lock (_publishGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            SpectrumReady?.Invoke(data);
        }
    }

    internal void RunFallbackTickForTesting() => EmitFallbackIfNeeded();

    internal void PushCapturedSpectrumForTesting(float[] data) => HandleCapturedSpectrum(data);

    // 只测分析这一段（唤醒判定、增益、分频），不起真实采集
    internal void PushCapturedFrameForTesting(ReadOnlySpan<float> frame)
    {
        frame.CopyTo(_buffer);
        ProcessFft();
    }

    internal static float[] CreateFallbackSpectrum(double time)
    {
        var beat = 0.5 + 0.5 * Math.Sin(time * 3.2);
        var bassPulse = Math.Pow(Math.Max(0, Math.Sin(time * 5.8)), 2);
        var midPulse = 0.5 + 0.5 * Math.Sin(time * 2.1 + Math.Sin(time * 0.7));
        var treblePulse = 0.2 + 0.2 * (0.5 + 0.5 * Math.Sin(time * 8.7));
        var data = new float[BandCount];

        for (int i = 0; i < data.Length; i++)
        {
            var band = i / (double)(data.Length - 1);
            var envelope = band < 0.25
                ? 0.55 * bassPulse
                : band < 0.7
                    ? 0.38 * midPulse
                    : 0.24 * treblePulse;
            var wave = 0.24 * Math.Sin(time * (7 + band * 12) + i * 0.55);
            data[i] = (float)Math.Clamp(0.12 + envelope + beat * 0.18 + wave, 0.04, 1);
        }

        return data;
    }

    private static float ReadSample(byte[] buffer, int offset, int bytesPerSample, WaveFormatEncoding encoding)
    {
        if (offset < 0 || offset + bytesPerSample > buffer.Length)
            return 0;

        if (encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample >= 4)
            return BitConverter.ToSingle(buffer, offset);

        return bytesPerSample switch
        {
            2 => BitConverter.ToInt16(buffer, offset) / 32768f,
            3 => Read24BitSample(buffer, offset),
            4 => BitConverter.ToInt32(buffer, offset) / 2147483648f,
            _ => 0
        };
    }

    private static float Read24BitSample(byte[] buffer, int offset)
    {
        var value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        if ((value & 0x800000) != 0)
            value |= unchecked((int)0xFF000000);
        return value / 8388608f;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_devices is not null)
        {
            try
            {
                if (_outputChanges is not null)
                    _devices.UnregisterEndpointNotificationCallback(_outputChanges);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not unregister spectrum device notifications");
            }
            _devices.Dispose();
        }
        _outputChanges?.Dispose();

        // DisposeAsync 会等待已排队的 Timer 回调退出，避免回调在下游 Subject
        // 已释放后继续发布。发布锁同时等待可能正在执行的采集回调完成。
        _fallbackTimer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        lock (_rebindGate)
        {
            WasapiLoopbackCapture? capture;
            lock (_captureGate)
            {
                Interlocked.Exchange(ref _pendingRecovery, null);
                _rebindRetryTimer?.Dispose();
                _rebindRetryTimer = null;
                capture = _capture;
                _capture = null;
            }
            if (capture != null)
                StopAndDisposeCapture(capture);
        }

        lock (_publishGate)
        {
            SpectrumReady = null;
        }
    }

    // 不在 Windows 通知线程上释放或创建音频设备。合并一次切换带来的多条角色通知。
    internal sealed class OutputChangeListener(Action rebind) : IMMNotificationClient, IDisposable
    {
        private readonly Timer _timer = new(_ => rebind(), null, Timeout.Infinite, Timeout.Infinite);

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow != DataFlow.Render || role is not (Role.Console or Role.Multimedia))
                return;
            Schedule(400);
        }

        public void OnResume() => Schedule(1000);

        private void Schedule(int delayMs)
        {
            try { _timer.Change(delayMs, Timeout.Infinite); }
            catch (ObjectDisposedException) { } // 注销时已有通知在途
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string deviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
        public void Dispose() => _timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
