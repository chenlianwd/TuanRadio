using System.Diagnostics;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

if (args is ["--source"])
{
    var source = new ExampleSource();
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    while (await PipeFrames.ReadAsync(input, CancellationToken.None) is { } frame)
        await PipeFrames.WriteAsync(output, source.Exchange(frame), CancellationToken.None);
    return;
}

if (args is not ([] or ["--silent"])) throw new ArgumentException("Expected no arguments or --silent");
string[] vlcOptions = args is ["--silent"] ? ["--aout=dummy", "--no-video"] : [];

// The test executable can only launch its own fixed example. No plugin discovery in the pilot.
var start = new ProcessStartInfo(Environment.ProcessPath!)
{
    UseShellExecute = false,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    CreateNoWindow = true
};
if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    start.ArgumentList.Add(typeof(Probe).Assembly.Location);
start.ArgumentList.Add("--source");
using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start example");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
try
{
    await Probe.RunAsync(new PipeChannel(child.StandardOutput.BaseStream, child.StandardInput.BaseStream),
        () => new AIRadio.Desktop.Services.LibVlcPlaybackEngine(vlcOptions), Console.WriteLine, timeout.Token);
    child.StandardInput.Close();
    await child.WaitForExitAsync(timeout.Token);
    if (child.ExitCode != 0) throw new IOException("Source did not exit normally");
    Console.WriteLine("PASS: handshake, search, resolve, EOF");
}
finally
{
    try
    {
        if (!child.HasExited) child.Kill(entireProcessTree: true);
    }
    catch (InvalidOperationException) { }
}
