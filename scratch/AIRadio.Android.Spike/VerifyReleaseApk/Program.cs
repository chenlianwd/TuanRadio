using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace TuanRadio.AndroidSpike.VerifyReleaseApk;

internal static class Program
{
    private const string AppAssembly = "AIRadio.Android.Spike";
    private const string AppNamespace = "TuanRadio.AndroidSpike";

    private static readonly (string TypeName, string[] Callbacks)[] JniCallbacks =
    [
        ("MainActivity", ["OnStart:0", "OnStop:0"]),
        ("PlaybackService", ["OnGetSession:1"]),
        ("PlaybackService/ServiceLifecycle", ["OnDestroy:1"]),
        ("PlaybackService/SessionPlayer", ["GetState:0", "HandleSetPlayWhenReady:1", "HandleSetVolume:2", "HandleStop:0"]),
        ("PlaybackService/TransportCallback", ["OnConnect:2", "OnCustomCommand:4", "OnCustomCommand:5"]),
        ("PlaybackService/CompletedFuture", ["AttachCompleter:1"]),
        ("PlaybackService/MediaUriResolver", ["ResolveDataSpec:1"]),
        ("PlaybackObserver", ["OnMediaItemTransition:2", "OnPlayWhenReadyChanged:2", "OnIsPlayingChanged:1", "OnPlayerError:1", "OnTracksChanged:1"]),
        ("StreamTransferLog", ["OnTransferInitializing:3", "OnTransferStart:3"]),
        ("SessionAudioFocus", ["OnReceive:2", "OnPlaybackStateChanged:1", "OnIsPlayingChanged:1"]),
        ("SessionAudioFocus/FocusListener", ["OnAudioFocusChange:1"]),
        ("NarrationPlayback", ["OnPlaybackStateChanged:1", "OnIsPlayingChanged:1", "OnPlayerError:1"]),
        ("NarrationPlayback/NarrationDataSource", ["CreateDataSource:0"]),
    ];

    public static int Main(string[] args)
    {
        try
        {
            var options = ParseArgs(args);
            Verify(options);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Release APK verification failed: {ex.Message}");
            return 1;
        }
    }

    private static void Verify(Options opt)
    {
        var apkPath = Path.GetFullPath(opt.Apk);
        var buildApkPath = Path.GetFullPath(opt.BuildApk);
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var java = Path.Combine(opt.JavaBin, "java" + suffix);
        var aapt = Path.Combine(opt.BuildTools, "aapt" + suffix);
        var zipalign = Path.Combine(opt.BuildTools, "zipalign" + suffix);
        var dexdump = Path.Combine(opt.BuildTools, "dexdump" + suffix);
        var signer = Path.Combine(opt.BuildTools, "lib", "apksigner.jar");

        RunToolOrThrow(java, ["-jar", signer, "verify", apkPath], $"APK signature verification failed for {apkPath}.");
        RunToolOrThrow(zipalign, ["-c", "-P", "16", "4", apkPath], $"APK ZIP alignment verification failed for {apkPath}.");

        var jlo = LoadXml(Path.Combine(opt.LinkedDirectory, $"{AppAssembly}.jlo.xml"));
        var typeMap = LoadXml(Path.Combine(opt.LinkedDirectory, $"{AppAssembly}.typemap.xml"));
        var (managedMethods, typeTokens, mvid) = ReadLinkedAssembly(Path.Combine(opt.LinkedDirectory, $"{AppAssembly}.dll"));

        var expectedMvid = typeMap.SelectSingleNode("/api")?.Attributes?["mvid"]?.Value;
        if (!string.Equals(mvid, expectedMvid, StringComparison.Ordinal))
            throw new InvalidOperationException("The JNI type map does not match the linked application assembly.");

        foreach (var typeName in new[] { "App", "MainActivity", "PlaybackService" })
        {
            if (!HasMethod(managedMethods, $"{AppNamespace}.{typeName}", ".ctor:0"))
                throw new InvalidOperationException($"The linked {typeName} is missing its parameterless constructor.");
        }
        foreach (var method in new[] { "Initialize:0", "OnFrameworkInitializationCompleted:0" })
        {
            if (!HasMethod(managedMethods, $"{AppNamespace}.App", method))
                throw new InvalidOperationException($"Missing linked App.{method}.");
        }

        // Verify S5 visual renderer and S7 input/list controls survived trimming.
        if (!HasMethod(managedMethods, "AIRadio.Desktop.Views.SpectrumRenderer", "Render:1"))
            throw new InvalidOperationException("Missing linked SpectrumRenderer.Render:1.");
        if (!HasMethod(managedMethods, $"{AppNamespace}.StarfieldCanvas", "Render:1"))
            throw new InvalidOperationException("Missing linked StarfieldCanvas.Render:1.");
        if (!managedMethods.ContainsKey($"{AppNamespace}.VisualStagePanel"))
            throw new InvalidOperationException("Missing linked VisualStagePanel.");
        if (!managedMethods.ContainsKey($"{AppNamespace}.VisualPerformanceMeter"))
            throw new InvalidOperationException("Missing linked VisualPerformanceMeter.");
        if (!managedMethods.ContainsKey($"{AppNamespace}.InputAndListStagePanel"))
            throw new InvalidOperationException("Missing linked InputAndListStagePanel.");

        var pendingDex = new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal)
        {
            ["Lmono/MonoRuntimeProvider;"] = new(StringComparer.Ordinal),
            ["Landroidx/media3/session/MediaSessionService;"] = new(StringComparer.Ordinal),
            ["Landroidx/media3/exoplayer/hls/HlsMediaSource;"] = new(StringComparer.Ordinal),
            ["Landroidx/media3/datasource/ByteArrayDataSource;"] = new(StringComparer.Ordinal),
        };
        var javaNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var callbackCount = 0;

        foreach (var (name, callbacks) in JniCallbacks)
        {
            var managedName = $"{AppNamespace}.{name}";
            var assemblyName = managedName.Replace('/', '+') + $", {AppAssembly}";
            var peer = jlo.SelectSingleNode($"/api/jcw-types/type[@partial_assembly_qualified_name='{assemblyName}']")
                ?? throw new InvalidOperationException($"No generated Java peer for {managedName}.");

            var pkg = peer.Attributes?["package"]?.Value ?? string.Empty;
            var peerName = peer.Attributes?["name"]?.Value ?? string.Empty;
            var javaName = $"{pkg}/{peerName}";

            var entry = typeMap.SelectSingleNode($"/api/module/types-scratch/entry[@java-name='{javaName}']");
            if (entry is null ||
                !string.Equals(entry.Attributes?["managed-type-name"]?.Value, managedName, StringComparison.Ordinal) ||
                !int.TryParse(entry.Attributes?["token"]?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var entryToken) ||
                !typeTokens.TryGetValue(managedName, out var expectedToken) ||
                entryToken != expectedToken)
            {
                throw new InvalidOperationException($"The JNI type map does not resolve {javaName} to the linked {managedName}.");
            }

            javaNames[name] = javaName.Replace('/', '.');
            var pending = new Dictionary<string, bool>(StringComparer.Ordinal);
            pendingDex[$"L{javaName};"] = pending;
            if (name is "MainActivity" or "PlaybackService")
                pending["<init>()V"] = false;
            if (name == "MainActivity")
            {
                var extendsType = peer.Attributes?["extends_type"]?.Value ?? string.Empty;
                pendingDex["L" + extendsType.Replace('.', '/') + ";"] = new(StringComparer.Ordinal);
            }

            foreach (var callback in callbacks)
            {
                if (!HasMethod(managedMethods, managedName, callback))
                    throw new InvalidOperationException($"Missing linked callback {managedName}.{callback}.");

                var parts = callback.Split(':');
                var methodName = parts[0];
                var arity = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var javaMethod = char.ToLowerInvariant(methodName[0]) + methodName[1..];

                var methodNodes = peer.SelectNodes($"methods/method[@name='{javaMethod}']");
                var matches = new List<XmlNode>();
                if (methodNodes is not null)
                {
                    foreach (XmlNode node in methodNodes)
                    {
                        var jniSig = node.Attributes?["jni_signature"]?.Value ?? string.Empty;
                        var paramMatch = Regex.Match(jniSig, @"^\(([^)]*)\)");
                        var paramCount = Regex.Matches(paramMatch.Groups[1].Value, @"\[*(?:[BCDFIJSZ]|L[^;]+;)").Count;
                        if (paramCount == arity)
                            matches.Add(node);
                    }
                }

                if (matches.Count != 1)
                    throw new InvalidOperationException($"Expected one JNI descriptor for {managedName}.{callback}.");

                var signature = matches[0].Attributes?["jni_signature"]?.Value ?? string.Empty;
                var nativeMethod = (matches[0].Attributes?["method"]?.Value ?? string.Empty).Split(':')[0];
                pending[javaMethod + signature] = false;
                pending[nativeMethod + signature] = true;
                callbackCount++;
            }
        }

        var manifest = RunToolOrThrow(aapt, ["dump", "xmltree", apkPath, "AndroidManifest.xml"],
            "Could not read the packaged Android manifest.");
        var escapedPkg = Regex.Escape(opt.ApplicationId);
        var versionHex = opt.VersionCode.ToString("x", CultureInfo.InvariantCulture);
        if (!Regex.IsMatch(manifest, $@"(?m)^ {{4}}A: package=""{escapedPkg}""") ||
            !Regex.IsMatch(manifest, $@"(?m)^ {{4}}A: android:versionCode\([^)]*\)=\(type 0x10\)0x{versionHex}\b"))
        {
            throw new InvalidOperationException($"APK identity does not match {opt.ApplicationId} version code {opt.VersionCode}.");
        }

        var components = Regex.Split(manifest, @"(?m)(?=^ {6}E: )");
        var activities = components.Where(c => c.StartsWith("      E: activity ", StringComparison.Ordinal) && c.Contains($"\"{javaNames["MainActivity"]}\"", StringComparison.Ordinal)).ToArray();
        var services = components.Where(c => c.StartsWith("      E: service ", StringComparison.Ordinal) && c.Contains($"\"{javaNames["PlaybackService"]}\"", StringComparison.Ordinal)).ToArray();
        var providers = components.Where(c => c.StartsWith("      E: provider ", StringComparison.Ordinal) && Regex.IsMatch(c, @"android:name\([^)]*\)=""mono\.MonoRuntimeProvider""")).ToArray();

        if (activities.Length != 1 || !activities[0].Contains("android.intent.action.MAIN", StringComparison.Ordinal) ||
            !activities[0].Contains("android.intent.category.LAUNCHER", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The packaged manifest is missing the spike launcher.");
        }
        if (services.Length != 1 || !services[0].Contains("androidx.media3.session.MediaSessionService", StringComparison.Ordinal) ||
            !Regex.IsMatch(services[0], @"android:foregroundServiceType[^\n]*0x2\b") ||
            !manifest.Contains("\"android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK\"", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The packaged manifest is missing the Media3 playback foreground service or permission.");
        }
        if (providers.Length != 1 ||
            !Regex.IsMatch(providers[0], $@"android:authorities\([^)]*\)=""{escapedPkg}\.mono\.MonoRuntimeProvider\.__mono_init__"""))
        {
            throw new InvalidOperationException("The packaged manifest is missing the Mono runtime startup provider.");
        }

        using var archive = ZipFile.OpenRead(apkPath);
        var dexTempFiles = new List<string>();
        try
        {
            AssertCurrentBuildPayload(archive, buildApkPath);
            foreach (var asset in new[] { "s0-tone.wav", "s2-bed.wav", "s2-voice.wav" })
            {
                if (archive.GetEntry($"assets/{asset}") is null)
                    throw new InvalidOperationException($"Missing packaged audio asset {asset}.");
            }

            var libraries = archive.Entries
                .Where(e => Regex.IsMatch(e.FullName, @"^lib/[^/]+/[^/]+\.so$"))
                .ToArray();
            var libNames = new HashSet<string>(libraries.Select(l => l.FullName), StringComparer.Ordinal);
            foreach (var requiredLib in new[] { "libxamarin-app.so", "libmonodroid.so", "libmonosgen-2.0.so", "libassemblies.arm64-v8a.blob.so" })
            {
                if (!libNames.Contains($"lib/arm64-v8a/{requiredLib}"))
                    throw new InvalidOperationException($"Missing packaged arm64 runtime library {requiredLib}.");
            }
            if (libraries.Any(l => !l.FullName.StartsWith("lib/arm64-v8a/", StringComparison.Ordinal)))
                throw new InvalidOperationException("The Release APK must only contain arm64 libraries.");

            AssertArm64Libraries(libraries);

            foreach (var dexEntry in archive.Entries.Where(e => Regex.IsMatch(e.FullName, @"^classes\d*\.dex$")))
            {
                var tmp = Path.GetTempFileName();
                dexTempFiles.Add(tmp);
                dexEntry.ExtractToFile(tmp, overwrite: true);
            }
            if (dexTempFiles.Count == 0)
                throw new InvalidOperationException("The APK contains no DEX files.");

            VerifyDexDefinitions(dexdump, dexTempFiles, pendingDex);
            Console.WriteLine($"S4/S5/S7 verified current signed APK payload, launcher, Mono startup, foreground service, S5/S7 UI controls, {callbackCount} JNI callbacks and {libraries.Length} arm64 libraries with 16 KB alignment.");
        }
        finally
        {
            foreach (var file in dexTempFiles)
            {
                try { File.Delete(file); } catch { /* best effort */ }
            }
        }
    }

    private static void VerifyDexDefinitions(
        string dexdump,
        List<string> dexFiles,
        Dictionary<string, Dictionary<string, bool>> pendingDex)
    {
        var dumpOutput = RunToolOrThrow(dexdump, dexFiles, "Could not read the packaged DEX definitions.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, bool>? methods = null;
        string? methodName = null;
        string? methodSignature = null;

        using var reader = new StringReader(dumpOutput);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("  Class descriptor", StringComparison.Ordinal))
            {
                var parts = line.Split('\'');
                var descriptor = parts.Length >= 2 ? parts[1] : string.Empty;
                pendingDex.TryGetValue(descriptor, out methods);
                methodName = null;
                methodSignature = null;
                if (methods is not null)
                    seen.Add(descriptor);
            }
            else if (methods is not null)
            {
                var nameMatch = Regex.Match(line, @"^ {6}name\s+: '([^']+)'$");
                if (nameMatch.Success)
                {
                    methodName = nameMatch.Groups[1].Value;
                    methodSignature = null;
                    continue;
                }

                var typeMatch = Regex.Match(line, @"^ {6}type\s+: '(\([^']+)'$");
                if (typeMatch.Success && methodName is not null)
                {
                    methodSignature = methodName + typeMatch.Groups[1].Value;
                    continue;
                }

                if (methodSignature is not null && Regex.IsMatch(line, @"^ {6}access\s+:"))
                {
                    var isNative = Regex.IsMatch(line, @"\bNATIVE\b");
                    var isAbstract = Regex.IsMatch(line, @"\bABSTRACT\b");
                    if (methods.TryGetValue(methodSignature, out var expectedNative) &&
                        expectedNative == isNative &&
                        !isAbstract)
                    {
                        methods.Remove(methodSignature);
                    }
                    methodSignature = null;
                }
            }
        }

        foreach (var (descriptor, remaining) in pendingDex)
        {
            if (!seen.Contains(descriptor))
                throw new InvalidOperationException($"Missing packaged DEX class {descriptor}.");
            if (remaining.Count != 0)
                throw new InvalidOperationException($"Missing packaged DEX methods on {descriptor}: {string.Join(", ", remaining.Keys)}.");
        }
    }

    private static void AssertCurrentBuildPayload(ZipArchive signedArchive, string buildApkPath)
    {
        using var buildArchive = ZipFile.OpenRead(buildApkPath);
        var buildPayload = GetApkPayload(buildArchive);
        var signedPayload = GetApkPayload(signedArchive);
        if (buildPayload.Count != signedPayload.Count)
            throw new InvalidOperationException("The signed APK payload entry count does not match the current build.");

        foreach (var (name, buildEntry) in buildPayload)
        {
            if (!signedPayload.TryGetValue(name, out var signedEntry) ||
                signedEntry.Length != buildEntry.Length ||
                !string.Equals(GetEntrySha256(signedEntry), GetEntrySha256(buildEntry), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The signed APK payload differs from the current build at {name}.");
            }
        }
    }

    private static Dictionary<string, ZipArchiveEntry> GetApkPayload(ZipArchive archive)
    {
        var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') ||
                Regex.IsMatch(entry.FullName, @"^META-INF/(MANIFEST\.MF|[^/]+\.(SF|RSA|DSA|EC)|SIG-[^/]+)$"))
            {
                continue;
            }
            map.Add(entry.FullName, entry);
        }
        return map;
    }

    private static string GetEntrySha256(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void AssertArm64Libraries(ZipArchiveEntry[] libraries)
    {
        foreach (var library in libraries)
        {
            using var stream = library.Open();
            using var mem = new MemoryStream();
            stream.CopyTo(mem);
            var bytes = mem.ToArray();
            if (bytes.Length < 64 ||
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)) != 0x464C457Fu ||
                bytes[4] != 2 ||
                bytes[5] != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(18, 2)) != 183)
            {
                throw new InvalidOperationException($"{library.FullName} is not a little-endian arm64 ELF library.");
            }

            var table = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(32, 8));
            var stride = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(54, 2));
            var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(56, 2));
            if (stride < 56 || table + (ulong)stride * count > (ulong)bytes.Length)
                throw new InvalidOperationException($"Invalid ELF program header table in {library.FullName}.");

            var loads = 0;
            for (var index = 0; index < count; index++)
            {
                var header = (int)(table + (ulong)index * stride);
                if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(header, 4)) != 1)
                    continue;
                loads++;
                var offset = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(header + 8, 8));
                var address = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(header + 16, 8));
                var alignment = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(header + 48, 8));
                if (alignment < 16384 || offset % 16384 != address % 16384)
                    throw new InvalidOperationException($"{library.FullName} has an ELF LOAD segment incompatible with 16 KB pages.");
            }
            if (loads == 0)
                throw new InvalidOperationException($"No ELF LOAD segments in {library.FullName}.");
        }
    }

    private static (Dictionary<string, HashSet<string>> Methods, Dictionary<string, int> Tokens, string Mvid) ReadLinkedAssembly(string dllPath)
    {
        using var stream = File.OpenRead(dllPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString("N");
        var methods = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tokens = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = GetTypeName(reader, type);
            tokens[name] = MetadataTokens.GetToken(handle);
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0)
                    continue;
                var sig = reader.GetBlobReader(method.Signature);
                if (sig.ReadSignatureHeader().IsGeneric)
                    _ = sig.ReadCompressedInteger();
                set.Add($"{reader.GetString(method.Name)}:{sig.ReadCompressedInteger()}");
            }
            methods[name] = set;
        }

        return (methods, tokens, mvid);
    }

    private static string GetTypeName(MetadataReader reader, TypeDefinition type)
    {
        var name = reader.GetString(type.Name);
        if (type.IsNested)
        {
            var parent = GetTypeName(reader, reader.GetTypeDefinition(type.GetDeclaringType()));
            return $"{parent}/{name}";
        }
        var ns = reader.GetString(type.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private static bool HasMethod(Dictionary<string, HashSet<string>> methods, string typeName, string sig)
        => methods.TryGetValue(typeName, out var set) && set.Contains(sig);

    private static XmlDocument LoadXml(string path)
    {
        var doc = new XmlDocument();
        doc.Load(path);
        return doc;
    }

    private static string RunToolOrThrow(string fileName, IReadOnlyList<string> arguments, string failureMessage)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"{failureMessage}\n{detail.Trim()}");
        }
        return stdout;
    }

    private static Options ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith('-') && i + 1 < args.Length)
            {
                map[args[i].TrimStart('-')] = args[++i];
            }
        }

        string Require(string key) => map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new ArgumentException($"Missing required argument -{key}.");

        return new Options(
            Apk: Require("Apk"),
            BuildApk: Require("BuildApk"),
            ApplicationId: Require("ApplicationId"),
            VersionCode: int.Parse(Require("VersionCode"), CultureInfo.InvariantCulture),
            LinkedDirectory: Require("LinkedDirectory"),
            BuildTools: Require("BuildTools"),
            JavaBin: Require("JavaBin"));
    }

    private sealed record Options(
        string Apk,
        string BuildApk,
        string ApplicationId,
        int VersionCode,
        string LinkedDirectory,
        string BuildTools,
        string JavaBin);
}
