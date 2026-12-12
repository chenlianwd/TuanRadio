using System.Buffers.Binary;
using Android.Media;
using AIRadio.Desktop.Services;
using Encoding = Android.Media.Encoding;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android 原生按住说话录音实现（基于 AudioRecord，16 kHz / 16-bit / 单声道 PCM WAV）。
/// 在后台读取线程持续写入临时 WAV 并实时更新峰值振幅，停止时回写 RIFF 数据长度并触发回调。
/// </summary>
public sealed class AndroidVoiceRecorder : IVoiceRecorder
{
    private const int SampleRateHz = 16_000;
    private const int BitsPerSample = 16;
    private const int Channels = 1;
    private const int WavHeaderSize = 44;
    private const int MaximumPcmBytes =
        SampleRateHz * Channels * (BitsPerSample / 8) * CloudSttService.MaximumRecordingSeconds;

    public IVoiceRecorderSession StartRecording(string outputWavPath, Action<VoiceCaptureResult> onStopped)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputWavPath);
        ArgumentNullException.ThrowIfNull(onStopped);

        var session = new AndroidVoiceRecorderSession(outputWavPath, onStopped);
        try { session.Start(); }
        catch
        {
            session.Dispose();
            throw;
        }
        return session;
    }

    private sealed class AndroidVoiceRecorderSession : IVoiceRecorderSession
    {
        private readonly Action<VoiceCaptureResult> _onStopped;
        private readonly CancellationTokenSource _cts = new();
        private AudioRecord? _recorder;
        private Task? _captureTask;
        private long _recordedBytes;
        private int _peakAmplitude;
        private int _stoppedFlag;
        private int _disposed;

        public string WavFilePath { get; }
        public long RecordedBytes => Interlocked.Read(ref _recordedBytes);
        public int PeakAmplitude => Volatile.Read(ref _peakAmplitude);

        public AndroidVoiceRecorderSession(string outputWavPath, Action<VoiceCaptureResult> onStopped)
        {
            WavFilePath = outputWavPath;
            _onStopped = onStopped;
        }

        public void Start()
        {
            var dir = Path.GetDirectoryName(WavFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var minBuffer = AudioRecord.GetMinBufferSize(SampleRateHz, ChannelIn.Mono, Encoding.Pcm16bit);
            if (minBuffer <= 0)
                throw new InvalidOperationException("Android AudioRecord does not support 16kHz mono PCM16.");

            var bufferBytes = Math.Max(minBuffer * 2, 4096);
            var recorder = new AudioRecord(
                AudioSource.Mic,
                SampleRateHz,
                ChannelIn.Mono,
                Encoding.Pcm16bit,
                bufferBytes);

            if (recorder.State != State.Initialized)
            {
                recorder.Release();
                recorder.Dispose();
                throw new InvalidOperationException("Android AudioRecord failed to initialize (check microphone permission).");
            }

            _recorder = recorder;
            try
            {
                recorder.StartRecording();
                if (recorder.RecordingState != RecordState.Recording)
                    throw new InvalidOperationException("Android AudioRecord did not start.");
            }
            catch
            {
                _recorder = null;
                try { recorder.Release(); }
                finally { recorder.Dispose(); }
                throw;
            }
            _captureTask = Task.Run(() => CaptureLoop(recorder, bufferBytes));
        }

        public void StopRecording()
        {
            if (Interlocked.Exchange(ref _stoppedFlag, 1) != 0)
                return;

            try { _cts.Cancel(); } catch { }
            try
            {
                if (_recorder is { RecordingState: RecordState.Recording } rec)
                    rec.Stop();
            }
            catch
            {
                // Best-effort stop; capture loop finishes and releases hardware.
            }
        }

        private void CaptureLoop(AudioRecord recorder, int bufferBytes)
        {
            Exception? error = null;
            try
            {
                using var fs = new FileStream(WavFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                var header = new byte[WavHeaderSize];
                fs.Write(header, 0, header.Length);

                var buffer = new byte[bufferBytes];
                while (!_cts.IsCancellationRequested && RecordedBytes < MaximumPcmBytes)
                {
                    var size = (int)Math.Min(buffer.Length, MaximumPcmBytes - RecordedBytes);
                    var read = recorder.Read(buffer, 0, size);
                    if (read > 0)
                    {
                        read -= read % (BitsPerSample / 8);
                        fs.Write(buffer, 0, read);
                        Interlocked.Add(ref _recordedBytes, read);

                        var localPeak = Volatile.Read(ref _peakAmplitude);
                        for (var i = 0; i + 1 < read; i += 2)
                        {
                            var sample = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i, 2));
                            var abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
                            if (abs > localPeak)
                                localPeak = abs;
                        }
                        Volatile.Write(ref _peakAmplitude, localPeak);
                    }
                    else if (read < 0)
                    {
                        if (!_cts.IsCancellationRequested)
                            throw new IOException("Android AudioRecord could not read audio.");
                        break;
                    }
                }

                WriteWavHeader(header, (int)Math.Min(int.MaxValue, Interlocked.Read(ref _recordedBytes)));
                fs.Seek(0, SeekOrigin.Begin);
                fs.Write(header, 0, header.Length);
                fs.Flush();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex;
            }
            finally
            {
                try
                {
                    if (recorder.RecordingState == RecordState.Recording)
                        recorder.Stop();
                }
                catch { }
                try { recorder.Release(); } catch { }
                recorder.Dispose();
                _recorder = null;

                _onStopped(new VoiceCaptureResult(
                    WavFilePath,
                    RecordedBytes,
                    PeakAmplitude,
                    error));
            }
        }

        private static void WriteWavHeader(byte[] header, int pcmDataBytes)
        {
            var byteRate = SampleRateHz * Channels * (BitsPerSample / 8);
            var blockAlign = (short)(Channels * (BitsPerSample / 8));

            header[0] = (byte)'R';
            header[1] = (byte)'I';
            header[2] = (byte)'F';
            header[3] = (byte)'F';
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 36 + pcmDataBytes);
            header[8] = (byte)'W';
            header[9] = (byte)'A';
            header[10] = (byte)'V';
            header[11] = (byte)'E';
            header[12] = (byte)'f';
            header[13] = (byte)'m';
            header[14] = (byte)'t';
            header[15] = (byte)' ';
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(20, 2), 1); // PCM
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(22, 2), Channels);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24, 4), SampleRateHz);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28, 4), byteRate);
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(32, 2), blockAlign);
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(34, 2), BitsPerSample);
            header[36] = (byte)'d';
            header[37] = (byte)'a';
            header[38] = (byte)'t';
            header[39] = (byte)'a';
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40, 4), pcmDataBytes);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            StopRecording();
            try { _captureTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }
}
