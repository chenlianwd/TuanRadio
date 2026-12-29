using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

internal sealed class RematchRow(Track original, LegacyTrackMatch match)
{
    public Track Original { get; } = original;
    public LegacyTrackMatch Match { get; } = match;
    public IReadOnlyList<OnlineTrack> Candidates { get; private set; } = [];
    public OnlineTrack? Recommended { get; private set; }
    public OnlineTrack? Selected { get; set; }
    public bool Skipped { get; private set; }

    public void Choose(OnlineTrack? candidate, bool skip = false)
    {
        Selected = candidate;
        Skipped = candidate == null && skip;
    }

    public bool Searched { get; private set; }
    public bool Saved { get; set; }
    public string? Error { get; set; }
    public bool Retryable => Searched && !Saved && !Skipped && Selected == null && (Candidates.Count == 0 || Error != null);

    public void Complete(SearchOutcome result)
    {
        Searched = true;
        Error = result.PrimaryIssue is { } issue ? SourceStatusText.Format(issue, false) : null;
        Candidates = Match.Rank(result.Tracks).DistinctBy(t => t.Id, StringComparer.Ordinal).ToList();
        Recommended = null;
        if (Error != null || MusicIdentity.NormalizeMusicText(Match.Artist).Length == 0 || Match.DurationMs <= 0) return;
        // An otherwise plausible candidate with missing artist or duration also needs manual review.
        var matches = Candidates.Where(t => MusicIdentity.IsSameMusicIdentity(Match.Title, Match.Artist, t.Title, t.Artist) &&
            (t.DurationMs <= 0 || Math.Abs(t.DurationMs - Match.DurationMs) <= 5000)).Take(2).ToList();
        if (matches.Count != 1 || matches[0].DurationMs <= 0 ||
            MusicIdentity.NormalizeMusicText(matches[0].Artist).Length == 0) return;
        var best = matches[0];
        if (!string.IsNullOrWhiteSpace(Original.Album) && !string.IsNullOrWhiteSpace(best.Album) &&
            MusicIdentity.NormalizeMusicText(Original.Album) != MusicIdentity.NormalizeMusicText(best.Album)) return;
        Original.ProviderMetadata.TryGetValue("version", out var originalVersion);
        best.ProviderMetadata.TryGetValue("version", out var candidateVersion);
        if (!string.Equals(originalVersion?.Trim() ?? "", candidateVersion?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)) return;
        Recommended = best;
    }
}

internal sealed record RematchEdition(RematchRow Row, OnlineTrack Candidate, Track Resolved);

// A panel owns one snapshot. Pausing cancels only the in-flight request, keeping decisions in memory.
internal sealed class BatchRematch : IDisposable
{
    private readonly IMusicSourceBroker _broker;
    private readonly string? _initialProvider;
    private string? _provider;
    public IReadOnlyList<MusicProviderDescriptor> PluginTargets { get; }
    public bool CanChangeTarget => !Busy && !Closed && !Rows.Any(r => r.Searched);

    // A provider override is local to this preview. Do not mix candidates from two scopes.
    public bool ChooseTarget(string? pluginId)
    {
        if (!CanChangeTarget) return false;
        if (pluginId == null)
        {
            _provider = _initialProvider;
            return true;
        }
        var target = PluginTargets.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return false;
        _provider = target.Id;
        return true;
    }

    public string FormatSourceName(string? sourceId)
    {
        var prefix = sourceId?.Split(':')[0];
        if (string.IsNullOrEmpty(prefix)) return "";
        if (_broker is MusicSourceBroker sources)
        {
            var plugin = sources.Plugins.FirstOrDefault(p =>
                string.Equals(p.Descriptor.Id, prefix, StringComparison.OrdinalIgnoreCase));
            if (plugin != null) return plugin.Descriptor.LocalizedName;
        }
        return AppLanguage.MusicSourceName(prefix);
    }
    private readonly Func<IReadOnlyList<RematchEdition>, CancellationToken, Task<bool>> _commit;
    private readonly TimeSpan _spacing;
    private CancellationTokenSource? _active;
    private readonly IReadOnlyList<RematchRow> _allRows;
    private IReadOnlyList<RematchRow> _filteredRows;
    public IReadOnlyList<(string Prefix, string Label, int Count)> OriginFilters { get; }
    public string? OriginFilter { get; private set; }
    public int TotalCount => _allRows.Count;
    public IReadOnlyList<RematchRow> Rows => OriginFilter == null ? _allRows : _filteredRows;
    public bool Busy => _active != null;
    public bool Saving { get; private set; }
    private int _closed;
    public bool Closed => Volatile.Read(ref _closed) != 0;
    public string Scope { get; }
    public string Status { get; private set; } = "";
    public event Action? Changed;

    public bool ChooseOrigin(string? prefix)
    {
        if (!CanChangeTarget) return false;
        if (string.IsNullOrWhiteSpace(prefix))
        {
            if (OriginFilter == null) return true;
            OriginFilter = null;
            _filteredRows = _allRows;
            Changed?.Invoke();
            return true;
        }
        var match = OriginFilters.FirstOrDefault(o => string.Equals(o.Prefix, prefix, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(match.Prefix)) return false;
        OriginFilter = match.Prefix;
        _filteredRows = _allRows.Where(r =>
            string.Equals(r.Original.SourceId?.Split(':')[0], match.Prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        Changed?.Invoke();
        return true;
    }

    public BatchRematch(IEnumerable<Track> originals, IMusicSourceBroker broker, string? provider, string scope,
        Func<IReadOnlyList<RematchEdition>, CancellationToken, Task<bool>> commit, TimeSpan? spacing = null,
        Func<Track, LegacyTrackMatch?>? matchFactory = null)
    {
        _broker = broker;
        _initialProvider = _provider = provider;
        PluginTargets = broker is MusicSourceBroker sources
            ? sources.Plugins.Where(p => p.CanPlaySearchResults && sources.IsProviderEnabled(p.Descriptor.Id)
                && !p.Descriptor.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Descriptor).ToArray()
            : [];
        Scope = scope;
        _commit = commit;
        _spacing = spacing ?? TimeSpan.FromMilliseconds(300);
        matchFactory ??= LegacyTrackMatch.FromTrack;
        _allRows = originals.Select(t => matchFactory(t) is { } match
            ? new RematchRow(t, match) : null).OfType<RematchRow>().ToList();
        _filteredRows = _allRows;
        var groups = _allRows
            .Select(r => r.Original.SourceId?.Split(':')[0])
            .Where(p => !string.IsNullOrEmpty(p))
            .GroupBy(p => p!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Prefix: g.Key, Label: FormatSourceName(g.Key + ":"), Count: g.Count()))
            .ToArray();
        OriginFilters = groups.Length > 1 ? groups : [];
        broker.ProviderConfigurationChanged += SourcesChanged;
        if (broker is MusicSourceBroker music) music.SessionInvalidated += SessionInvalidated;
    }

    private void SessionInvalidated(string providerId)
    {
        if (string.IsNullOrEmpty(_provider) || string.Equals(_provider, providerId, StringComparison.OrdinalIgnoreCase))
            Dispose();
    }

    private void SourcesChanged(object? sender, EventArgs e) => Dispose();

    public void SelectRecommended()
    {
        if (Busy || Closed) return;
        foreach (var row in Rows.Where(r => !r.Saved && !r.Skipped && r.Error == null)) row.Selected ??= row.Recommended;
        Changed?.Invoke();
    }

    public void Pause()
    {
        if (!Saving) CancelActive();
    }

    private void CancelActive()
    {
        try { _active?.Cancel(); }
        catch (ObjectDisposedException) { /* A background source change raced completion. */ }
    }

    public Task SearchAsync(bool retry = false) => RunAsync(false, retry);
    public Task SaveAsync() => RunAsync(true, false);

    private async Task RunAsync(bool saving, bool retry)
    {
        if (Busy || Closed) return;
        var work = Rows.Where(r => !r.Saved && (saving ? r.Selected != null :
            retry ? r.Retryable : !r.Searched)).ToList();
        if (work.Count == 0) return;
        using var cts = _active = new CancellationTokenSource();
        if (Closed) { _active = null; return; }
        var token = cts.Token;
        Saving = saving;
        var editions = new List<RematchEdition>();
        try
        {
            for (var i = 0; i < work.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = work[i];
                Status = (saving ? AppLanguage.T("核对版本", "Checking") : AppLanguage.T("匹配中", "Searching")) +
                    $" {i + 1}/{work.Count} · {row.Match.Title}";
                Changed?.Invoke();
                token.ThrowIfCancellationRequested();
                if (i > 0) await Task.Delay(_spacing, token);
                try
                {
                    if (!saving)
                    {
                        var outcome = _broker is MusicSourceBroker sources
                            ? await sources.SearchForRematchAsync(row.Match.Query, 10, _provider, token)
                            : await _broker.SearchAcrossProvidersWithReportAsync(row.Match.Query, 10, _provider, token);
                        token.ThrowIfCancellationRequested();
                        row.Complete(outcome);
                        if (outcome.Tracks.Count == 0 && outcome.Report.Any(s => s.RetryAfter.HasValue))
                        {
                            Status = row.Error ?? AppLanguage.T("音源暂时不可用", "Source temporarily unavailable");
                            return;
                        }
                        continue;
                    }
                    var choice = row.Selected!;
                    if (!row.Candidates.Contains(choice)) continue;
                    var request = choice.CopyForResolution();
                    var result = _broker is MusicSourceBroker broker
                        ? await broker.ResolveExactEditionAsync(request, token)
                        : await _broker.ResolveTrackAsync(request, true, token);
                    token.ThrowIfCancellationRequested();
                    if (result == null || result.FellBack || result.IsPreview || string.IsNullOrWhiteSpace(result.Url) ||
                        result.Track.ToSourceId() != choice.Id || request.Id != choice.Id)
                    {
                        row.Error = AppLanguage.T("所选版本不可用，请换一版或重试", "Unavailable. Choose another version or retry.");
                        continue;
                    }
                    editions.Add(new(row, choice, request.ToTrack(result)));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    if (!saving) row.Complete(new SearchOutcome([], []));
                    row.Error = AppLanguage.T("请求失败，请重试", "Request failed. Please retry.");
                }
            }
            token.ThrowIfCancellationRequested();
            if (!saving)
            {
                Status = AppLanguage.T("搜索完成，请核对版本", "Search complete. Review versions.");
                return;
            }
            if (editions.Count > 0 && !await _commit(editions, token))
            {
                Status = AppLanguage.T("未能全部保存，请重试", "Some changes were not saved. Please retry.");
                return;
            }
            foreach (var edition in editions)
            {
                edition.Row.Saved = true;
                edition.Row.Error = null;
                edition.Row.Selected = null;
            }
            Status = AppLanguage.T($"已保存 {editions.Count} 首，失败 {work.Count - editions.Count} 首",
                $"Saved {editions.Count}, failed {work.Count - editions.Count}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = AppLanguage.T("已暂停", "Paused");
        }
        catch (Exception)
        {
            Status = AppLanguage.T("操作失败，请重试", "Operation failed. Please retry.");
        }
        finally
        {
            Saving = false;
            _active = null;
            Changed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _broker.ProviderConfigurationChanged -= SourcesChanged;
        if (_broker is MusicSourceBroker music) music.SessionInvalidated -= SessionInvalidated;
        CancelActive();
        Changed?.Invoke();
    }
}
