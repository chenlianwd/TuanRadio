using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TuanRadio.Plugins.Example;

// Probe only. One random route, one in-memory WAV. No filesystem or outbound requests.
internal sealed class ToneServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _root = "/" + Guid.NewGuid().ToString("N");
    private readonly Task _loop;
    internal string Address { get; }
    internal int Redirects;
    internal int Transfers;

    // Optionally end a full GET early, leaving Content-Length intact to exercise HTTP recovery.
    private readonly int? _cutAt;
    internal int ResumedTransfers;

    internal ToneServer(byte[] wav, int? cutAt = null)
    {
        _cutAt = cutAt;
        _listener.Start();
        Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_root}/start.wav";
        _loop = ServeAsync(wav, _stop.Token);
    }

    private async Task ServeAsync(byte[] wav, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(2000);
            try { await RespondAsync(client.GetStream(), wav, deadline.Token).ConfigureAwait(false); }
            catch (IOException) { } // Player closed the stream during stop/seek.
            catch (OperationCanceledException) { }
        }
    }

    private async Task RespondAsync(NetworkStream stream, byte[] wav, CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        int count = 0;
        while (count < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (n == 0) return;
            count += n;
            if (buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8) >= 0) break;
        }
        var lines = Encoding.ASCII.GetString(buffer, 0, count).Split("\r\n");
        var fields = lines[0].Split(' ');
        if (fields.Length != 3 || fields[0] is not ("GET" or "HEAD")) return;
        Task Header(string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {text}\r\nConnection: close\r\n\r\n"), token).AsTask();
        if (fields[1] == _root + "/start.wav")
        {
            Interlocked.Increment(ref Redirects);
            await Header($"302 Found\r\nLocation: {Address.Replace("/start.wav", "/tone.wav")}\r\nContent-Length: 0");
            return;
        }
        if (fields[1] != _root + "/tone.wav") return;
        const string prefix = "Range: bytes=";
        var range = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        int from = 0, to = wav.Length - 1;
        string status = "200 OK";
        if (range != null)
        {
            var parts = range[prefix.Length..].Split('-');
            if (parts.Length != 2 || !int.TryParse(parts[0], out from) || from < 0 ||
                (parts[1].Length > 0 && !int.TryParse(parts[1], out to)) || to < from || to >= wav.Length)
            {
                await Header($"416 Range Not Satisfiable\r\nContent-Range: bytes */{wav.Length}\r\nContent-Length: 0");
                return;
            }
            status = $"206 Partial Content\r\nContent-Range: bytes {from}-{to}/{wav.Length}";
        }
        int length = to - from + 1;
        await Header($"{status}\r\nContent-Type: audio/wav\r\nAccept-Ranges: bytes\r\nContent-Length: {length}");
        if (fields[0] == "GET")
        {
            if (_cutAt is int cut && from == 0 && length > cut)
                length = cut;
            await stream.WriteAsync(wav.AsMemory(from, length), token).ConfigureAwait(false);
            if (from == _cutAt && to == wav.Length - 1)
                Interlocked.Increment(ref ResumedTransfers);
            if (length > 1) Interlocked.Increment(ref Transfers);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _loop.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { _listener.Stop(); _stop.Dispose(); }
    }
}
