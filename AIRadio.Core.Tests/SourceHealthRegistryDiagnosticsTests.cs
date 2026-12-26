using System;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class SourceHealthRegistryDiagnosticsTests
{
    [Fact]
    public void SearchRecovery_SeparatesNoMatchFromPartialFailureAndTemporaryPause()
    {
        var ok = new SourceSearchStatus("Local", "ok", 0, null);
        var disabled = new SourceSearchStatus("Private", "disabled", 0, "Server not configured");
        var empty = new SearchOutcome([], [disabled, ok]);
        Assert.False(empty.CanRetry);
        Assert.False(empty.IsIncomplete);
        Assert.Null(empty.PrimaryIssue);

        var paused = disabled with { RetryAfter = TimeSpan.FromMilliseconds(1200) };
        var interrupted = empty with { Report = [ok, paused] };
        Assert.True(interrupted.CanRetry);
        Assert.True(interrupted.IsIncomplete);
        Assert.Same(paused, interrupted.PrimaryIssue);
        Assert.Contains("2", SourceStatusText.Format(paused));
        Assert.DoesNotContain("Server not configured", SourceStatusText.Format(paused));

        var login = new SourceSearchStatus("Plugin", "failed", 0, "private", FailureKind: MusicSourceFailureKind.PluginSignIn);
        Assert.False(login.CanRetry);
        var partial = new SearchOutcome([new OnlineTrack { Id = "local:a" }], [ok, paused, login]);
        Assert.Same(login, partial.PrimaryIssue);
        Assert.False(partial.IsIncomplete);
        Assert.True(partial.CanRetry);
        Assert.DoesNotContain("private", SourceStatusText.Format(login));
    }

    [Fact]
    public void Snapshot_BoundsRecentWindowAndKeepsOperationTimestamps()
    {
        var now = new DateTimeOffset(2026, 9, 25, 0, 0, 0, TimeSpan.Zero);
        var registry = new SourceHealthRegistry(() => now);
        registry.RecordSuccess("source", SourceOperation.Search);
        var searchAt = now;
        now = now.AddMinutes(1);
        registry.RecordSuccess("source", SourceOperation.Resolution);
        for (var index = 0; index < 21; index++)
            registry.RecordTransportFailure("source", SourceOperation.Resolution);

        var snapshot = registry.Snapshot("source");
        Assert.Equal(searchAt, snapshot.LastSearchSuccessUtc);
        Assert.Equal(now, snapshot.LastResolutionSuccessUtc);
        Assert.Equal(20, snapshot.RecentRequestCount);
        Assert.Equal(0, snapshot.RecentSuccessCount);
        Assert.True(snapshot.CircuitRemaining > TimeSpan.Zero);
        registry.Reset("source");
        Assert.Equal(TimeSpan.Zero, registry.Snapshot("source").CircuitRemaining);
    }

    [Fact]
    public void BusinessResponse_ResetsCircuitWithoutClaimingPlayableMedia()
    {
        var registry = new SourceHealthRegistry();
        registry.RecordTransportFailure("source", SourceOperation.Resolution);
        registry.RecordTransportFailure("source", SourceOperation.Resolution);

        registry.RecordBusinessResponse("source");

        var snapshot = registry.Snapshot("source");
        Assert.Equal(0, snapshot.ConsecutiveTransportFailures);
        Assert.Null(snapshot.LastResolutionSuccessUtc);
        Assert.Equal(3, snapshot.RecentRequestCount);
        Assert.Equal(1, snapshot.RecentSuccessCount);
    }
}
