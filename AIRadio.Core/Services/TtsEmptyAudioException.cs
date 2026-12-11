using System;

namespace AIRadio.Desktop.Services;

/// <summary>语音合成请求被接受却没有产出任何声音。</summary>
public sealed class TtsEmptyAudioException : InvalidOperationException
{
    public TtsEmptyAudioException(string message) : base(message)
    {
    }
}
