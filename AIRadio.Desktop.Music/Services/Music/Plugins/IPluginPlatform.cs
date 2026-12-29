using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

internal sealed record PluginScan(IReadOnlyList<VerifiedPlugin> Items, int Rejected = 0,
    IReadOnlyDictionary<string, VerifiedPlugin>? Backups = null, int Incompatible = 0);

internal interface IPluginRecovery
{
    void Restore(VerifiedPlugin current, VerifiedPlugin previous);
}

internal interface IPluginPlatform : IDisposable
{
    event Action? Changed;
    PluginScan Scan();
    Task<IMusicChannel> OpenAsync(VerifiedPlugin reviewed, Action disconnected, CancellationToken lifetime);
}

internal interface IPluginImporter
{
    Task ImportAsync(Stream package, CancellationToken token);
    Task<IPluginPreview> PreviewAsync(Stream package, CancellationToken token);
    void Remove(VerifiedPlugin reviewed);
}

internal interface IPluginPreview : IDisposable
{
    VerifiedPlugin Item { get; }
    VerifiedPlugin? Current { get; }
    void Commit(CancellationToken token);
}
