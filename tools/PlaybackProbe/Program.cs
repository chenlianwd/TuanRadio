using System.Diagnostics;
using System.Text.Json;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

// Offline core only. The engine signals Playing immediately and never opens a file or URL.
if (args.Contains("--stress"))
{
    PlaybackStress.Run();
    return;
}

bool voice = args.Contains("--dj");
var engine = new Mock<IPlaybackEngine>();
var output = new Mock<ITtsOutput>();
var search = new Mock<IMusicSearchService>();
var dj = new Mock<IDJService>();
var clock = new Stopwatch();
double? ready = null, playing = null, speech = null;
search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(() =>
    new List<OnlineTrack> { new() { Id = "audius:123", Title = "Opening", Artist = "Probe", Source = "audius" } });
search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/fixture");
dj.SetupGet(d => d.TtsEnabled).Returns(voice);
dj.Setup(d => d.GenerateTrackIntroductionAsync(null, It.IsAny<Track>())).ReturnsAsync(new DJScript { Text = "Hello" });
dj.Setup(d => d.GenerateSpeechAsync("Hello")).ReturnsAsync(new byte[] { 73, 68, 51, 3, 0, 0, 0, 0, 0, 0 });
var spoken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
output.Setup(o => o.Start(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<float>()))
    .Callback<byte[], string, int, float>((_, _, session, _) =>
    {
        speech = clock.Elapsed.TotalMilliseconds;
        output.Raise(o => o.PlaybackStopped += null, session, null!);
        spoken.TrySetResult();
    });
engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(request =>
{
    engine.Raise(e => e.Playing += null, request.Generation);
    playing = clock.Elapsed.TotalMilliseconds;
});
using var audio = new AudioService(engine.Object, output.Object);
var dispatcher = ImmediateUiDispatcher.Instance;
using var timer = new SleepTimerService(audio, uiScheduler: dispatcher.Scheduler);
using var scene = new SceneModeService(timer, uiScheduler: dispatcher.Scheduler);
var recommendations = new RecommendationService(Mock.Of<ILLMService>(), search.Object);
using var host = new RadioOrchestrator(audio, dj.Object, recommendations, timer, scene,
    uiDispatcher: dispatcher, clock: () => new DateTime(2026, 12, 26, 14, 0, 0));
host.ProgramUpdated += program =>
{
    if (program.Tracks.Any(t => t.IsPlayable)) ready ??= clock.Elapsed.TotalMilliseconds;
};
// Windows Stopwatch uses a system-wide counter. Include launch and mock setup separately.
var launchArg = Array.IndexOf(args, "--launch-ticks");
double? setup = launchArg >= 0 ? Stopwatch.GetElapsedTime(long.Parse(args[launchArg + 1])).TotalMilliseconds : null;
clock.Start();
if (!await host.StartStationAsync() || ready is null || playing is null)
    throw new InvalidOperationException("Missing opening track or playback event");
if (voice) await spoken.Task.WaitAsync(TimeSpan.FromSeconds(3));
var first = playing.Value;
double Switch(int i)
{
    var track = new Track { Id = $"local-{i}", Title = $"Track {i}", Artist = "Probe", FilePath = $"fixture-{i}.mp3" };
    playing = null;
    var start = clock.Elapsed.TotalMilliseconds;
    audio.PlayTrack(track);
    return (playing ?? throw new InvalidOperationException("Missing switch event")) - start;
}
Switch(0);
var switches = Enumerable.Range(1, 30).Select(Switch).ToArray();
Console.WriteLine(JsonSerializer.Serialize(new { setup, ready, first, speech, switches }));
