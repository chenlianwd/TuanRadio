using System;
using System.Threading;
using NAudio.Wave;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>Windows 桌面端 NAudio 语音录制实现（16 kHz / 16-bit / 单声道 WAV）。</summary>
public sealed class NaudioVoiceRecorder : IVoiceRecorder
{
    private readonly Func<IWaveIn>? _deviceFactory;

    public NaudioVoiceRecorder(Func<IWaveIn>? deviceFactory = null)
    {
        _deviceFactory = deviceFactory;
    }

    public IVoiceRecorderSession StartRecording(string outputWavPath, Action<VoiceCaptureResult> onStopped)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputWavPath);
        ArgumentNullException.ThrowIfNull(onStopped);

        IWaveIn? waveIn = null;
        WaveFileWriter? writer = null;
        try
        {
            // 工厂返回 null 一律按"启动失败"走异常清理，绝不静默回退真实麦克风
            waveIn = _deviceFactory is null
                ? new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1) }
                : _deviceFactory()
                    ?? throw new InvalidOperationException("Recording device factory returned null.");
            writer = new WaveFileWriter(outputWavPath, waveIn.WaveFormat);
            return new NaudioVoiceRecorderSession(waveIn, writer, outputWavPath, onStopped);
        }
        catch
        {
            try { writer?.Dispose(); } catch { }
            try { waveIn?.Dispose(); } catch { }
            throw;
        }
    }

    internal static int ComputePeakAmplitude16Bit(byte[] buffer, int bytesRecorded)
    {
        var peak = 0;
        for (var i = 0; i + 1 < bytesRecorded; i += 2)
        {
            var sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            var abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
            if (abs > peak)
                peak = abs;
        }
        return peak;
    }

    private sealed class NaudioVoiceRecorderSession : IVoiceRecorderSession
    {
        private readonly IWaveIn _waveIn;
        private readonly WaveFileWriter _writer;
        private readonly Action<VoiceCaptureResult> _onStopped;
        private readonly object _writeGate = new();
        private bool _writerDisposed;
        private int _stoppedFired;
        private int _disposed;
        private long _recordedBytes;
        private int _peakAmplitude;

        public string WavFilePath { get; }
        public long RecordedBytes => Volatile.Read(ref _recordedBytes);
        public int PeakAmplitude => Volatile.Read(ref _peakAmplitude);

        public NaudioVoiceRecorderSession(
            IWaveIn waveIn,
            WaveFileWriter writer,
            string wavPath,
            Action<VoiceCaptureResult> onStopped)
        {
            _waveIn = waveIn;
            _writer = writer;
            WavFilePath = wavPath;
            _onStopped = onStopped;

            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;

            try
            {
                _waveIn.StartRecording();
            }
            catch
            {
                DetachAndCleanup();
                throw;
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0)
                return;

            lock (_writeGate)
            {
                if (_writerDisposed)
                    return;

                try
                {
                    _writer.Write(e.Buffer, 0, e.BytesRecorded);
                    _recordedBytes += e.BytesRecorded;
                    var peak = ComputePeakAmplitude16Bit(e.Buffer, e.BytesRecorded);
                    if (peak > _peakAmplitude)
                        _peakAmplitude = peak;
                }
                catch (ObjectDisposedException) { }
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            DetachAndCleanup();
            if (Interlocked.Exchange(ref _stoppedFired, 1) != 0)
                return;

            _onStopped(new VoiceCaptureResult(
                WavFilePath,
                RecordedBytes,
                PeakAmplitude,
                e.Exception));
        }

        public void StopRecording()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _waveIn.StopRecording();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _waveIn.StopRecording(); } catch (Exception ex) { Log.Debug(ex, "Failed to stop recording on dispose"); }
            DetachAndCleanup();
        }

        private void DetachAndCleanup()
        {
            _waveIn.DataAvailable -= OnDataAvailable;
            _waveIn.RecordingStopped -= OnRecordingStopped;

            lock (_writeGate)
            {
                if (!_writerDisposed)
                {
                    _writerDisposed = true;
                    try { _writer.Dispose(); } catch (Exception ex) { Log.Debug(ex, "Failed to close WAV writer"); }
                }
            }

            try { _waveIn.Dispose(); } catch (Exception ex) { Log.Debug(ex, "Failed to close recording device"); }
        }
    }
}
