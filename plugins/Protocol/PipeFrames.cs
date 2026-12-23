using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TuanRadio.Plugins;

public static class PipeFrames
{
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        int read = await stream.ReadAsync(prefix, token).ConfigureAwait(false);
        if (read == 0) return null;
        await stream.ReadExactlyAsync(prefix.AsMemory(read), token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > MusicProtocol.MaxBytes)
            throw new InvalidDataException("Invalid music frame size");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return data;
    }

    public static async Task WriteAsync(Stream stream, byte[] data, CancellationToken token)
    {
        if (data.Length is <= 0 or > MusicProtocol.MaxBytes)
            throw new InvalidDataException("Invalid music frame size");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, data.Length);
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        await stream.WriteAsync(data, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}

public sealed class PipeChannel(Stream input, Stream output) : IMusicChannel
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _broken;

    public async Task<byte[]> ExchangeAsync(byte[] request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // After cancellation a partial frame or late reply may be in flight. Require a new connection.
            if (_broken) throw new IOException("Music pipe disconnected");
            if (request.Length is <= 0 or > MusicProtocol.MaxBytes)
                throw new InvalidDataException("Invalid music frame size");
            _broken = true;
            await PipeFrames.WriteAsync(output, request, cancellationToken).ConfigureAwait(false);
            var data = await PipeFrames.ReadAsync(input, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException();
            _broken = false;
            return data;
        }
        finally { _gate.Release(); }
    }
}
