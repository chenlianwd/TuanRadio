#Requires -Version 7.4
param(
    [Parameter(Mandatory)] [string] $Apk,
    [Parameter(Mandatory)] [string] $BuildApk,
    [Parameter(Mandatory)] [string] $ApplicationId,
    [Parameter(Mandatory)] [int] $VersionCode,
    [Parameter(Mandatory)] [string] $LinkedDirectory,
    [Parameter(Mandatory)] [string] $BuildTools,
    [Parameter(Mandatory)] [string] $JavaBin
)

$ErrorActionPreference = 'Stop'
$appAssembly = 'AIRadio.Android.Spike'
$appNamespace = 'TuanRadio.AndroidSpike'
$jniCallbacks = [ordered]@{
    MainActivity                              = 'OnStart:0', 'OnStop:0'
    PlaybackService                           = 'OnGetSession:1'
    'PlaybackService/ServiceLifecycle'         = 'OnDestroy:1'
    'PlaybackService/SessionPlayer'            = 'GetState:0', 'HandleSetPlayWhenReady:1', 'HandleSetVolume:2', 'HandleStop:0'
    'PlaybackService/TransportCallback'        = 'OnConnect:2', 'OnCustomCommand:4', 'OnCustomCommand:5'
    'PlaybackService/CompletedFuture'          = 'AttachCompleter:1'
    'PlaybackService/MediaUriResolver'         = 'ResolveDataSpec:1'
    PlaybackObserver                          = 'OnMediaItemTransition:2', 'OnPlayWhenReadyChanged:2', 'OnIsPlayingChanged:1', 'OnPlayerError:1', 'OnTracksChanged:1'
    StreamTransferLog                         = 'OnTransferInitializing:3', 'OnTransferStart:3'
    SessionAudioFocus                         = 'OnReceive:2', 'OnPlaybackStateChanged:1', 'OnIsPlayingChanged:1'
    'SessionAudioFocus/FocusListener'           = 'OnAudioFocusChange:1'
    NarrationPlayback                         = 'OnPlaybackStateChanged:1', 'OnIsPlayingChanged:1', 'OnPlayerError:1'
    'NarrationPlayback/NarrationDataSource'    = 'CreateDataSource:0'
}

function Get-TypeName($reader, $type) {
    $name = $reader.GetString($type.Name)
    if ($type.IsNested) {
        $parent = Get-TypeName $reader ($reader.GetTypeDefinition($type.GetDeclaringType()))
        return "$parent/$name"
    }
    return "$($reader.GetString($type.Namespace)).$name"
}

function Get-ApkPayload($archive) {
    $payload = [Collections.Generic.Dictionary[string, IO.Compression.ZipArchiveEntry]]::new([StringComparer]::Ordinal)
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName.EndsWith('/') -or $entry.FullName -match '^META-INF/(MANIFEST\.MF|[^/]+\.(SF|RSA|DSA|EC)|SIG-[^/]+)$') {
            continue
        }
        $payload.Add($entry.FullName, $entry)
    }
    return $payload
}

function Get-ApkEntryHash($entry) {
    $stream = $entry.Open()
    try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}

function Assert-CurrentBuildPayload($apkArchive, $buildApkPath) {
    $buildArchive = [IO.Compression.ZipFile]::OpenRead($buildApkPath)
    try {
        $buildPayload = Get-ApkPayload $buildArchive
        $signedPayload = Get-ApkPayload $apkArchive
        if ($buildPayload.Count -ne $signedPayload.Count) {
            throw 'The signed APK payload entry count does not match the current build.'
        }
        foreach ($name in $buildPayload.Keys) {
            if (!$signedPayload.ContainsKey($name) -or $signedPayload[$name].Length -ne $buildPayload[$name].Length -or
                (Get-ApkEntryHash $signedPayload[$name]) -cne (Get-ApkEntryHash $buildPayload[$name])) {
                throw "The signed APK payload differs from the current build at $name."
            }
        }
    }
    finally { $buildArchive.Dispose() }
}

function Assert-Arm64Libraries($libraries) {
    foreach ($library in $libraries) {
        $stream = $library.Open()
        $memory = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($memory)
            $bytes = $memory.ToArray()
            if ($bytes.Length -lt 64 -or [BitConverter]::ToUInt32($bytes, 0) -ne 0x464C457F -or
                $bytes[4] -ne 2 -or $bytes[5] -ne 1 -or [BitConverter]::ToUInt16($bytes, 18) -ne 183) {
                throw "$($library.FullName) is not a little-endian arm64 ELF library."
            }

            $table = [BitConverter]::ToUInt64($bytes, 32)
            $stride = [BitConverter]::ToUInt16($bytes, 54)
            $count = [BitConverter]::ToUInt16($bytes, 56)
            if ($stride -lt 56 -or $table + $stride * $count -gt $bytes.Length) {
                throw "Invalid ELF program header table in $($library.FullName)."
            }
            $loads = 0
            for ($index = 0; $index -lt $count; $index++) {
                $header = [int]($table + $index * $stride)
                if ([BitConverter]::ToUInt32($bytes, $header) -ne 1) { continue }
                $loads++
                $offset = [BitConverter]::ToUInt64($bytes, $header + 8)
                $address = [BitConverter]::ToUInt64($bytes, $header + 16)
                $alignment = [BitConverter]::ToUInt64($bytes, $header + 48)
                if ($alignment -lt 16384 -or $offset % 16384 -ne $address % 16384) {
                    throw "$($library.FullName) has an ELF LOAD segment incompatible with 16 KB pages."
                }
            }
            if ($loads -eq 0) { throw "No ELF LOAD segments in $($library.FullName)." }
        }
        finally {
            $stream.Dispose()
            $memory.Dispose()
        }
    }
}

$apkPath = (Resolve-Path -LiteralPath $Apk).Path
$buildApkPath = (Resolve-Path -LiteralPath $BuildApk).Path
$suffix = if ($IsWindows) { '.exe' } else { '' }
$java = Join-Path $JavaBin "java$suffix"
$aapt = Join-Path $BuildTools "aapt$suffix"
$zipalign = Join-Path $BuildTools "zipalign$suffix"
$dexdump = Join-Path $BuildTools "dexdump$suffix"
$signer = Join-Path $BuildTools 'lib/apksigner.jar'
& $java -jar $signer verify $apkPath
if ($LASTEXITCODE -ne 0) { throw "APK signature verification failed for $apkPath." }
& $zipalign -c -P 16 4 $apkPath
if ($LASTEXITCODE -ne 0) { throw "APK ZIP alignment verification failed for $apkPath." }

[xml] $jlo = Get-Content -LiteralPath (Join-Path $LinkedDirectory "$appAssembly.jlo.xml") -Raw
[xml] $typeMap = Get-Content -LiteralPath (Join-Path $LinkedDirectory "$appAssembly.typemap.xml") -Raw
$assemblyStream = [IO.File]::OpenRead((Join-Path $LinkedDirectory "$appAssembly.dll"))
$pe = [System.Reflection.PortableExecutable.PEReader]::new($assemblyStream)
$managedMethods = @{}
$typeTokens = @{}
try {
    $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    if ($reader.GetGuid($reader.GetModuleDefinition().Mvid).ToString('N') -cne $typeMap.api.mvid) {
        throw 'The JNI type map does not match the linked application assembly.'
    }
    foreach ($handle in $reader.TypeDefinitions) {
        $type = $reader.GetTypeDefinition($handle)
        $name = Get-TypeName $reader $type
        $typeTokens[$name] = [System.Reflection.Metadata.Ecma335.MetadataTokens]::GetToken(
            [System.Reflection.Metadata.EntityHandle] $handle)
        $managedMethods[$name] = foreach ($methodHandle in $type.GetMethods()) {
            $method = $reader.GetMethodDefinition($methodHandle)
            if ($method.RelativeVirtualAddress -eq 0) { continue }
            $signature = $reader.GetBlobReader($method.Signature)
            if ($signature.ReadSignatureHeader().IsGeneric) { $null = $signature.ReadCompressedInteger() }
            "$($reader.GetString($method.Name)):$($signature.ReadCompressedInteger())"
        }
    }
}
finally {
    $pe.Dispose()
    $assemblyStream.Dispose()
}

foreach ($typeName in @('App', 'MainActivity', 'PlaybackService')) {
    if ($managedMethods["$appNamespace.$typeName"] -cnotcontains '.ctor:0') {
        throw "The linked $typeName is missing its parameterless constructor."
    }
}
foreach ($method in @('Initialize:0', 'OnFrameworkInitializationCompleted:0')) {
    if ($managedMethods["$appNamespace.App"] -cnotcontains $method) { throw "Missing linked App.$method." }
}

$pendingDex = @{
    'Lmono/MonoRuntimeProvider;'                         = @{}
    'Landroidx/media3/session/MediaSessionService;'      = @{}
    'Landroidx/media3/exoplayer/hls/HlsMediaSource;'     = @{}
    'Landroidx/media3/datasource/ByteArrayDataSource;'   = @{}
}
$javaNames = @{}
$callbackCount = 0
foreach ($name in $jniCallbacks.Keys) {
    $managedName = "$appNamespace.$name"
    $assemblyName = $managedName.Replace('/', '+') + ", $appAssembly"
    $peer = $jlo.SelectSingleNode("/api/jcw-types/type[@partial_assembly_qualified_name='$assemblyName']")
    if ($null -eq $peer) { throw "No generated Java peer for $managedName." }

    $javaName = "$($peer.package)/$($peer.name)"
    $entry = $typeMap.SelectSingleNode("/api/module/types-scratch/entry[@java-name='$javaName']")
    if ($null -eq $entry -or $entry.'managed-type-name' -cne $managedName -or $entry.token -ne $typeTokens[$managedName]) {
        throw "The JNI type map does not resolve $javaName to the linked $managedName."
    }
    $javaNames[$name] = $javaName.Replace('/', '.')
    $pending = [Collections.Generic.Dictionary[string, bool]]::new([StringComparer]::Ordinal)
    $pendingDex["L$javaName;"] = $pending
    if ($name -in @('MainActivity', 'PlaybackService')) { $pending['<init>()V'] = $false }
    if ($name -eq 'MainActivity') { $pendingDex['L' + $peer.extends_type.Replace('.', '/') + ';'] = @{} }

    foreach ($callback in $jniCallbacks[$name]) {
        if ($managedMethods[$managedName] -cnotcontains $callback) { throw "Missing linked callback $managedName.$callback." }
        $methodName, $arity = $callback.Split(':')
        $javaMethod = $methodName.Substring(0, 1).ToLowerInvariant() + $methodName.Substring(1)
        $binding = @($peer.SelectNodes("methods/method[@name='$javaMethod']") | Where-Object {
            $parameters = [regex]::Match($_.jni_signature, '^\(([^)]*)\)').Groups[1].Value
            [regex]::Matches($parameters, '\[*(?:[BCDFIJSZ]|L[^;]+;)').Count -eq [int]$arity
        })
        if ($binding.Count -ne 1) { throw "Expected one JNI descriptor for $managedName.$callback." }
        $signature = $binding[0].jni_signature
        $nativeMethod = $binding[0].method.Split(':')[0]
        $pending[$javaMethod + $signature] = $false
        $pending[$nativeMethod + $signature] = $true
        $callbackCount++
    }
}

$manifest = (& $aapt dump xmltree $apkPath AndroidManifest.xml) -join "`n"
if ($LASTEXITCODE -ne 0) { throw 'Could not read the packaged Android manifest.' }
$package = [regex]::Escape($ApplicationId)
$versionHex = $VersionCode.ToString('x')
if ($manifest -cnotmatch "(?m)^ {4}A: package=`"$package`"" -or
    $manifest -cnotmatch "(?m)^ {4}A: android:versionCode\([^)]*\)=\(type 0x10\)0x$versionHex\b") {
    throw "APK identity does not match $ApplicationId version code $VersionCode."
}
$components = $manifest -split '(?m)(?=^ {6}E: )'
$activity = @($components | Where-Object { $_.StartsWith('      E: activity ') -and $_.Contains('"' + $javaNames.MainActivity + '"') })
$service = @($components | Where-Object { $_.StartsWith('      E: service ') -and $_.Contains('"' + $javaNames.PlaybackService + '"') })
$runtimeProvider = @($components | Where-Object { $_.StartsWith('      E: provider ') -and $_ -cmatch 'android:name\([^)]*\)="mono\.MonoRuntimeProvider"' })
if ($activity.Count -ne 1 -or $activity[0] -notmatch 'android.intent.action.MAIN' -or $activity[0] -notmatch 'android.intent.category.LAUNCHER') {
    throw 'The packaged manifest is missing the spike launcher.'
}
if ($service.Count -ne 1 -or $service[0] -notmatch 'androidx.media3.session.MediaSessionService' -or $service[0] -notmatch 'android:foregroundServiceType[^\n]*0x2\b' -or
    $manifest -notmatch '"android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK"') {
    throw 'The packaged manifest is missing the Media3 playback foreground service or permission.'
}
if ($runtimeProvider.Count -ne 1 -or
    $runtimeProvider[0] -cnotmatch "android:authorities\([^)]*\)=`"$package\.mono\.MonoRuntimeProvider\.__mono_init__`"") {
    throw 'The packaged manifest is missing the Mono runtime startup provider.'
}

$archive = [IO.Compression.ZipFile]::OpenRead($apkPath)
$dexFiles = [Collections.Generic.List[string]]::new()
$dumpPath = $null
try {
    Assert-CurrentBuildPayload $archive $buildApkPath
    foreach ($name in @('s0-tone.wav', 's2-bed.wav', 's2-voice.wav')) {
        if ($null -eq $archive.GetEntry("assets/$name")) { throw "Missing packaged audio asset $name." }
    }
    $libraries = @($archive.Entries | Where-Object FullName -match '^lib/[^/]+/[^/]+\.so$')
    foreach ($name in @('libxamarin-app.so', 'libmonodroid.so', 'libmonosgen-2.0.so', 'libassemblies.arm64-v8a.blob.so')) {
        if ("lib/arm64-v8a/$name" -cnotin $libraries.FullName) { throw "Missing packaged arm64 runtime library $name." }
    }
    if (@($libraries | Where-Object FullName -notlike 'lib/arm64-v8a/*').Count -ne 0) {
        throw 'The Release APK must only contain arm64 libraries.'
    }
    Assert-Arm64Libraries $libraries

    foreach ($entry in $archive.Entries | Where-Object FullName -match '^classes\d*\.dex$') {
        $file = [IO.Path]::GetTempFileName()
        $dexFiles.Add($file)
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $file, $true)
    }
    if ($dexFiles.Count -eq 0) { throw 'The APK contains no DEX files.' }
    $dumpPath = [IO.Path]::GetTempFileName()
    & $dexdump @dexFiles > $dumpPath
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the packaged DEX definitions.' }

    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $methods = $null
    foreach ($line in [IO.File]::ReadLines($dumpPath)) {
        if ($line.StartsWith('  Class descriptor', [StringComparison]::Ordinal)) {
            $descriptor = $line.Split("'")[1]
            $methods = $pendingDex[$descriptor]
            $methodSignature = $null
            if ($null -ne $methods) { $null = $seen.Add($descriptor) }
        }
        elseif ($null -ne $methods) {
            if ($line -cmatch "^      name\s+: '([^']+)'$") { $methodName = $Matches[1]; $methodSignature = $null }
            elseif ($line -cmatch "^      type\s+: '(\([^']+)'$") { $methodSignature = $methodName + $Matches[1] }
            elseif ($methodSignature -and $line -cmatch '^      access\s+:') {
                if ($methods.ContainsKey($methodSignature) -and $methods[$methodSignature] -eq ($line -cmatch '\bNATIVE\b') -and
                    $line -cnotmatch '\bABSTRACT\b') {
                    $null = $methods.Remove($methodSignature)
                }
                $methodSignature = $null
            }
        }
    }
    foreach ($descriptor in $pendingDex.Keys) {
        if (!$seen.Contains($descriptor)) { throw "Missing packaged DEX class $descriptor." }
        if ($pendingDex[$descriptor].Count -ne 0) {
            throw "Missing packaged DEX methods on $descriptor $($pendingDex[$descriptor].Keys -join ', ')."
        }
    }
    Write-Output "S4 verified current signed APK payload, launcher, Mono startup and foreground service, $callbackCount JNI callbacks and $($libraries.Count) arm64 libraries with 16 KB alignment."
}
finally {
    $archive.Dispose()
    foreach ($file in $dexFiles) { Remove-Item -LiteralPath $file -Force }
    if ($dumpPath) { Remove-Item -LiteralPath $dumpPath -Force }
}
