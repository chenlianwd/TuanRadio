using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

public sealed class NoOnlineLyrics : ILyricService
{
    public Task<LyricResult?> GetLyricsAsync(Track track, CancellationToken cancellationToken)
        => Task.FromResult<LyricResult?>(null);
}
