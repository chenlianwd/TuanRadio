using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using TuanRadio.Plugins;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

internal sealed class WindowsPluginPipe : IMusicChannel
{
    private readonly NamedPipeServerStream _pipe;
    private readonly PipeChannel _frames;
    private readonly KillOnCloseJob _job;
    private readonly Action _disconnected;
    private int _closed;
    internal Task Exit { get; private set; } = Task.CompletedTask;

    private WindowsPluginPipe(NamedPipeServerStream pipe, KillOnCloseJob job, Action disconnected)
    {
        _pipe = pipe;
        _frames = new(pipe, pipe);
        _job = job;
        _disconnected = disconnected;
    }

    internal static async Task<WindowsPluginPipe> StartAsync(string exe, VerifiedPlugin plugin, Action disconnected, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        var name = "TuanRadio-" + Guid.NewGuid().ToString("N");
        var job = KillOnCloseJob.TryCreate(singleProcess: true) ?? throw new IOException("Cannot supervise music process");
        WindowsPluginPipe? owner = null;
        try
        {
            using var container = new WindowsPluginContainer(plugin, exe);
            var pipe = container.CreatePipe(name);
            owner = new(pipe, job, disconnected);
            var process = Launch(exe, name, job, container);
            var pid = process.Id;
            var registration = lifetime.Register(() => owner.Close(false));
            owner.Exit = owner.ObserveExitAsync(process, exe, registration);
            await pipe.WaitForConnectionAsync(lifetime).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peer) || peer != pid)
                throw new UnauthorizedAccessException("Unexpected pipe peer");
            return owner;
        }
        catch
        {
            owner?.Close(false);
            job.Dispose();
            throw;
        }
    }

    private async Task ObserveExitAsync(Process process, string exe, CancellationTokenRegistration registration)
    {
        try { await process.WaitForExitAsync().ConfigureAwait(false); }
        finally
        {
            Close(true);
            registration.Dispose();
            process.Dispose();
            Cleanup(exe);
        }
    }

    internal static void Cleanup(string exe)
    {
        try
        {
            File.Delete(exe);
            Directory.Delete(Path.GetDirectoryName(exe)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Close(bool failed)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _job.Dispose();
        _pipe.Dispose();
        if (failed) _disconnected();
    }

    public async Task<byte[]> ExchangeAsync(byte[] request, CancellationToken cancellationToken)
    {
        try { return await _frames.ExchangeAsync(request, cancellationToken).ConfigureAwait(false); }
        catch
        {
            Close(true);
            throw;
        }
    }

    // Create suspended: a plugin cannot spawn a child before job assignment.
    private static Process Launch(string exe, string name, KillOnCloseJob job, WindowsPluginContainer container)
    {
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Attributes = container.Attributes };
        var command = new StringBuilder($"\"{exe}\" --music-pipe {name}");
        const uint suspended = 4, unicodeEnvironment = 0x400, noWindow = 0x08000000;
        var data = Path.Combine(container.Folder, "LocalState");
        var temp = Path.Combine(container.Folder, "TempState");
        var block = Encoding.Unicode.GetBytes($"APPDATA={data}\0DOTNET_BUNDLE_EXTRACT_BASE_DIR={temp}\\bundle\0" +
            $"LOCALAPPDATA={data}\0SystemRoot={Environment.GetEnvironmentVariable("SystemRoot")}\0" +
            $"TEMP={temp}\0TMP={temp}\0TUANRADIO_PLUGIN_DATA={data}\0USERPROFILE={container.Folder}\0\0");
        const uint extendedStartupInfo = 0x80000;
        if (!CreateProcessW(exe, command, 0, 0, false, suspended | unicodeEnvironment | noWindow | extendedStartupInfo,
                block, Path.GetDirectoryName(exe)!, ref startup, out var info))
            throw new Win32Exception();
        Process? process = null;
        try
        {
            container.VerifyIdentity(info.Process);
            process = Process.GetProcessById(info.ProcessId);
            if (!job.TryAssign(process) || ResumeThread(info.Thread) == uint.MaxValue)
                throw new Win32Exception();
            return process;
        }
        catch
        {
            TerminateProcess(info.Process, 1);
            process?.Dispose();
            throw;
        }
        finally
        {
            CloseHandle(info.Thread);
            CloseHandle(info.Process);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, byte[] environment, string directory,
        ref StartupInfo startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
