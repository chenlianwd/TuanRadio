using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services;

internal sealed class WindowsPluginPlatform(string folder) : IPluginPlatform, IPluginImporter, IPluginRecovery
{
    private const int MaxPackage = 128 * 1024 * 1024;
    // A scan can run between closing the writer and opening the preview, or during replacement.
    private static readonly ConcurrentDictionary<string, byte> ActiveStaging = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _root = Path.GetFullPath(folder);
    private FileSystemWatcher? _watcher;
    public event Action? Changed;

    private void Watch()
    {
        Directory.CreateDirectory(_root);
        RejectLink(_root);
        if (_watcher != null) return;
        _watcher = new FileSystemWatcher(_root, "*.trplugin");
        _watcher.Changed += OnChanged;
        _watcher.Renamed += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Error += (_, _) => Changed?.Invoke();
        _watcher.EnableRaisingEvents = true;
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => Changed?.Invoke();
    public void Dispose() => _watcher?.Dispose();

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Plugin links are not allowed");
    }

    private string Location(string id) => Path.Combine(_root, id + ".trplugin");

    private static bool IsUpdate(VerifiedPlugin old, VerifiedPlugin next) =>
        old.Manifest.ProviderId == next.Manifest.ProviderId && old.Package == next.Package &&
        old.SignerSha256 == next.SignerSha256 && old.Version < next.Version;

    public void Restore(VerifiedPlugin current, VerifiedPlugin previous)
    {
        if (!current.Manifest.IsValid() || !IsUpdate(previous, current)) throw new UnauthorizedAccessException();
        RejectLink(_root);
        var path = Location(current.Manifest.ProviderId);
        if (Verify(path) != current || Verify(path + ".previous") != previous)
            throw new UnauthorizedAccessException("Package changed since review");
        File.Replace(path + ".previous", path, null);
    }

    public void Remove(VerifiedPlugin reviewed)
    {
        if (!reviewed.Manifest.IsValid()) throw new InvalidDataException();
        RejectLink(_root);
        var path = Location(reviewed.Manifest.ProviderId);
        if (Verify(path) != reviewed) throw new UnauthorizedAccessException();
        File.Delete(path + ".previous");
        File.Delete(path);
    }

    public PluginScan Scan()
    {
        Watch();
        SweepAbandonedStaging();
        var items = new List<VerifiedPlugin>();
        var backups = new Dictionary<string, VerifiedPlugin>();
        int rejected = 0;
        int incompatible = 0;
        foreach (var path in Directory.EnumerateFiles(_root, "*.trplugin").Take(33))
        {
            if (items.Count + rejected >= 32) throw new InvalidDataException("Too many plugin packages");
            try
            {
                var item = Verify(path);
                if (!path.Equals(Location(item.Manifest.ProviderId), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Misplaced package");
                items.Add(item);
                if (File.Exists(path + ".previous"))
                {
                    var previous = Verify(path + ".previous");
                    if (IsUpdate(previous, item)) backups.Add(item.Manifest.ProviderId, previous);
                    else rejected++;
                }
            }
            catch (PluginCompatibilityException) { rejected++; incompatible++; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException
                or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
            {
                rejected++;
            }
        }
        return new(items, rejected, backups, incompatible);
    }

    public async Task ImportAsync(Stream package, CancellationToken token)
    {
        using var preview = await PreviewAsync(package, token);
        preview.Commit(token);
    }

    public async Task<IPluginPreview> PreviewAsync(Stream package, CancellationToken token)
    {
        Watch();
        SweepAbandonedStaging();
        var temp = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        if (!ActiveStaging.TryAdd(temp, 0)) throw new IOException();
        var created = false;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                created = true;
                var buffer = new byte[65536];
                int count;
                while ((count = await package.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (output.Length + count > MaxPackage) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
            }
            var plugin = Verify(temp);
            var path = Location(plugin.Manifest.ProviderId);
            if (!File.Exists(path) && Directory.EnumerateFiles(_root, "*.trplugin").Take(32).Count() >= 32)
                throw new InvalidDataException("Too many plugin packages");
            var old = File.Exists(path) ? Verify(path) : null;
            if (old != null && old != plugin && !IsUpdate(old, plugin))
                throw new UnauthorizedAccessException("Unexpected replacement");
            return new Preview(_root, temp, path, plugin, old);
        }
        catch
        {
            if (created) ReleaseStaging(temp);
            else ActiveStaging.TryRemove(temp, out _);
            throw;
        }
    }

    private static void ReleaseStaging(string temp)
    {
        try { File.Delete(temp); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { ActiveStaging.TryRemove(temp, out _); }
    }

    // Only our own GUID-named staging files are eligible for cleanup.
    private void SweepAbandonedStaging()
    {
        foreach (var path in Directory.EnumerateFiles(_root, "*.tmp"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) ||
                ActiveStaging.ContainsKey(path)) continue;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class Preview(string root, string temp, string path, VerifiedPlugin item,
        VerifiedPlugin? current) : IPluginPreview
    {
        // Held until the preview is over, so the cleanup above can tell this file from an abandoned one
        private readonly FileStream _hold = new(temp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        public VerifiedPlugin Item => item;
        public VerifiedPlugin? Current => current;
        public void Commit(CancellationToken token)
        {
            RejectLink(root);
            if (Verify(temp) != item || (File.Exists(path) ? Verify(path) : null) != current)
                throw new UnauthorizedAccessException("Installation changed during review");
            token.ThrowIfCancellationRequested();
            if (current == item) return;
            // Replacing a file fails while any handle holds the replacement, so the hold ends with the wait
            _hold.Dispose();
            if (current == null)
            {
                if (Directory.EnumerateFiles(root, "*.trplugin").Take(32).Count() >= 32)
                    throw new InvalidDataException("Too many plugin packages");
                File.Move(temp, path);
                return;
            }
            if (File.Exists(path + ".previous")) RejectLink(path + ".previous");
            File.Replace(temp, path, path + ".previous");
        }
        public void Dispose()
        {
            _hold.Dispose();
            ReleaseStaging(temp);
        }
    }

    // Fixed four-entry envelope. Never use archive paths as destination paths.
    internal static VerifiedPlugin Verify(string path, Stream? executable = null)
    {
        RejectLink(path);
        using var file = File.OpenRead(path);
        if (file.Length > MaxPackage) throw new InvalidDataException();
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count != 4) throw new InvalidDataException();
        ZipArchiveEntry Entry(string name, int max)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException();
            if (entry.Length <= 0 || entry.Length > max) throw new InvalidDataException();
            return entry;
        }
        byte[] Read(string name, int max)
        {
            var entry = Entry(name, max);
            using var stream = entry.Open();
            var data = new byte[entry.Length];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) throw new InvalidDataException();
            return data;
        }

        var json = Read("plugin.json", 8192);
        using var certificate = X509CertificateLoader.LoadCertificate(Read("publisher.cer", 16384));
        using var key = certificate.GetRSAPublicKey();
        if (key == null || key.KeySize < 2048 || certificate.NotBefore > DateTime.Now ||
            certificate.NotAfter < DateTime.Now) throw new InvalidDataException("Invalid publisher");
        var entry = Entry("plugin.exe", MaxPackage);
        using var input = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long total = 0;
        int n;
        while ((n = input.Read(buffer)) != 0)
        {
            if ((total += n) > entry.Length) throw new InvalidDataException();
            hash.AppendData(buffer, 0, n);
            executable?.Write(buffer, 0, n);
        }
        var digest = hash.GetHashAndReset();
        byte[] signed = [.. "TuanRadio.Plugin.v1"u8, .. SHA256.HashData(json), .. digest];
        if (total != entry.Length || !key.VerifyData(signed, Read("signature.bin", 1024),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("Invalid package signature");
        var manifest = PluginManifest.Parse(json, preflight: true);
        return new(manifest, manifest.Package, certificate.GetCertHashString(HashAlgorithmName.SHA256),
            manifest.Version, PluginManifest.Supported, Convert.ToHexString(digest));
    }

    public async Task<IMusicChannel> OpenAsync(VerifiedPlugin reviewed, Action disconnected, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!reviewed.Manifest.IsValid()) throw new InvalidDataException();
        RejectLink(_root);
        var dir = Directory.CreateTempSubdirectory("TuanRadio-Plugin-").FullName;
        var exe = Path.Combine(dir, "plugin.exe");
        try
        {
            using (var output = new FileStream(exe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                if (Verify(Location(reviewed.Manifest.ProviderId), output) != reviewed)
                    throw new UnauthorizedAccessException();
            // Only the signed single-file executable is staged, no archive-supplied sidecars.
            using var locked = File.OpenRead(exe);
            if (Convert.ToHexString(SHA256.HashData(locked)) != reviewed.Revision)
                throw new UnauthorizedAccessException();
            return await WindowsPluginPipe.StartAsync(exe, reviewed, disconnected, lifetime).ConfigureAwait(false);
        }
        catch
        {
            WindowsPluginPipe.Cleanup(exe);
            throw;
        }
    }
}
