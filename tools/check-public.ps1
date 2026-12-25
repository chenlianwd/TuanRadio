# Validate the staged host and the actual archives before upload. PowerShell 5.1+.
param(
    [Parameter(Mandatory=$true)][string]$Path,
    [string]$ReferenceDirectory,
    [string]$Linked
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$blockedPaths = '(^|/)(node_modules|server(-kugou)?|node(\.exe)?|providers-manifest\.json|yt-dlp(\.exe)?|probe_network\.xml|TuanRadio\.PlaybackProbe[^/]*)(/|$)'
$blockedCode = 'Native(Netease|Kugou)ApiClient|(Netease|Kugou|Kuwo|Migu|YouTube)MusicService|(Netease|Kugou)AccountService|KugouVerificationService|KugouPlaylistCacheStore|MusicApiServer|YtdlpManager|NeteaseCloudMusicApi|SoundCloudProvider|api\.soundcloud\.com|secure\.soundcloud\.com|ice[0-9]*\.somafm\.com|stream\.srg-ssr\.ch|play\.streamafrica\.net|music\.163\.com|music\.126\.net|\.kugou\.com|\.kuwo\.cn|\.migu\.cn|nodejs\.org|127\.0\.0\.1:3725[01]'
function Test-HostAssembly([string]$file) {
    # CLR metadata names are UTF-8. User strings are UTF-16.
    $data = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($file)).Replace([string][char]0, '')
    if ($data -match $blockedCode) { throw "Unexpected provider marker $($Matches[0]) in $file" }
}
function Test-ArchiveCopy($entry, [string]$file) {
    $stream = $entry.Open()
    try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
    finally { $stream.Dispose() }
    if ($hash -ne (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash) {
        throw "Archive differs from build output: $file"
    }
}
$item = Get-Item -LiteralPath $Path
$android = $item.Extension -eq '.apk'
$names = @('AIRadio.Core.dll','AIRadio.Desktop.Music.dll')
if ($android) { $names += 'AIRadio.Android.dll' } else { $names += 'AIRadio.dll' }
if ($item.PSIsContainer) {
    $ReferenceDirectory = $item.FullName
    foreach ($child in Get-ChildItem -LiteralPath $Path -Recurse -Force) {
        $relative = $child.FullName.Substring($item.FullName.Length).Replace('\','/')
        if ($relative -match $blockedPaths) { throw "Unexpected payload: $relative" }
    }
} else {
    $zip = [IO.Compression.ZipFile]::OpenRead($item.FullName)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName.Replace('\','/') -match $blockedPaths) { throw "Unexpected payload: $entry" }
        }
        if ($android) {
            $ReferenceDirectory = (Get-Item -LiteralPath $Linked).FullName
            $stores = @($zip.Entries | Where-Object {
                $_.FullName -match '^lib/[^/]+/(libassembly-store|libassemblies\.[^/]+\.blob)\.so$'
            })
            if ($stores.Count -ne 1) { throw 'Expected a single Android assembly store' }
            $parts = $stores[0].FullName.Split('/')
            $abi = $parts[1]
            $objRoot = Split-Path $ReferenceDirectory
            $candidates = @(
                (Join-Path $objRoot "app_shared_libraries/$abi/assembly-store.so"),
                (Join-Path $objRoot "app_shared_libraries/$abi/assemblies.$abi.blob.so"),
                (Join-Path $objRoot "app_shared_libraries/$abi/$($parts[2])"),
                (Join-Path $objRoot "android/assets/$abi/assemblies.blob")
            )
            $store = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            if (-not $store) { throw "Missing intermediate Android assembly store for $abi under $objRoot" }
            # The Android SDK wraps the raw XABA store in an ABI-specific ELF.
            $rawStore = [IO.File]::ReadAllBytes($store)
            $rawOffset = [Text.Encoding]::ASCII.GetString($rawStore).IndexOf('XABA', [StringComparison]::Ordinal)
            if ($rawOffset -lt 0) { throw "Invalid intermediate Android store: $store" }
            $payload = if ($rawOffset -eq 0) { $rawStore } else { $rawStore[$rawOffset..($rawStore.Length - 1)] }
            $stream = $stores[0].Open()
            $memory = [IO.MemoryStream]::new()
            try { $stream.CopyTo($memory); $elf = $memory.ToArray() }
            finally { $stream.Dispose(); $memory.Dispose() }
            $offset = [Text.Encoding]::ASCII.GetString($elf).IndexOf('XABA', [StringComparison]::Ordinal)
            if ($offset -lt 0 -or $offset + $payload.Length -gt $elf.Length) { throw 'Missing Android store' }
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                if ([BitConverter]::ToString($sha.ComputeHash($payload)) -ne
                    [BitConverter]::ToString($sha.ComputeHash($elf, $offset, $payload.Length))) {
                    throw 'APK assembly store differs from build output'
                }
            } finally { $sha.Dispose() }
        } else {
            foreach ($name in $names) {
                $entries = @($zip.Entries | Where-Object { $_.Name -eq $name })
                if ($entries.Count -ne 1) { throw "Expected one copy of $name" }
                Test-ArchiveCopy $entries[0] (Join-Path $ReferenceDirectory $name)
            }
        }
    } finally { $zip.Dispose() }
}
foreach ($name in $names) { Test-HostAssembly (Join-Path $ReferenceDirectory $name) }
Write-Host "Public host verified: $Path"
