# TuanRadio release packaging script.
# Usage: powershell -File tools\publish.ps1 [-Version 1.0.0] [-PackInstaller]
# Version defaults to <Version> in AIRadio.Desktop.csproj.
# Produces: release\TuanRadio-v{version}-win-x64\ (staged folder, root layer of the zip)
#           release\TuanRadio-v{version}-win-x64.zip
#           release\TuanRadio-v{version}-win-x64.zip.sha256
# When -PackInstaller is specified, also produces in release\velopack\:
#           TuanRadio-win-Setup.exe (+ .sha256)
#           TuanRadio-{version}-full.nupkg
#           releases.win.json
# Also reused by .github/workflows/release.yml - keep it PowerShell 5.1 compatible
# (no ?? operator, no ternary) and ASCII-only to avoid codepage issues.

param(
    [string]$Version = "",
    [switch]$PackInstaller
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'AIRadio.Desktop\AIRadio.Desktop.csproj'
$configuration = 'Release'
$rid = 'win-x64'
$outDir = Join-Path $repoRoot 'release'
$publishDir = Join-Path $outDir 'publish'

if (-not $Version) {
    $csproj = [xml](Get-Content -LiteralPath $project)
    foreach ($group in $csproj.Project.PropertyGroup) {
        if ($group.Version) { $Version = $group.Version.Trim(); break }
    }
}
if (-not $Version) { throw "Version not resolved; pass -Version explicitly." }
$stageName = "TuanRadio-v$Version-$rid"

Write-Host "==> dotnet publish ($configuration, $rid, self-contained, full providers, v$Version)"
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
dotnet publish $project -c $configuration -r $rid --self-contained -p:Version=$Version -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# PDBs are not needed to run the app.
Get-ChildItem -LiteralPath $publishDir -Recurse -Filter '*.pdb' |
    Remove-Item -Force

# providers-manifest.json is written by an AfterTargets=Build Exec into $(TargetDir)
# (the RID bin folder), which publish does not pick up when -o overrides the output.
$manifestInPublish = Join-Path $publishDir 'providers-manifest.json'
if (-not (Test-Path -LiteralPath $manifestInPublish)) {
    $binManifest = Join-Path $repoRoot "AIRadio.Desktop\bin\$configuration\net10.0-windows10.0.19041.0\$rid\providers-manifest.json"
    if (Test-Path -LiteralPath $binManifest) {
        Copy-Item -LiteralPath $binManifest -Destination $manifestInPublish -Force
    } else {
        throw "providers-manifest.json not found at $binManifest (full providers build required for release archive)."
    }
}

# Bundle a pinned node.exe so the Netease/Kugou proxies work without Node installed
# or network access. Version/hash must match EnvironmentManager.cs (same SHASUMS256 value).
$nodeVersion = 'v20.18.3'
$nodeSha256 = '11D483DFBA711BC7C9BCB513E80A2941BE0C2E7CBF62753755785B9A6E80A731'
$nodeZipName = "node-$nodeVersion-win-x64.zip"
$nodeCache = Join-Path $outDir 'cache'
New-Item -ItemType Directory -Force -Path $nodeCache | Out-Null
$nodeZip = Join-Path $nodeCache $nodeZipName
$nodeUrls = @(
    "https://nodejs.org/dist/$nodeVersion/$nodeZipName",
    "https://registry.npmmirror.com/-/binary/node/$nodeVersion/$nodeZipName"
)
function Test-NodeZip([string]$path) {
    (Test-Path -LiteralPath $path) -and ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $nodeSha256)
}
if (-not (Test-NodeZip $nodeZip)) {
    # PS 5.1 renders a progress bar per chunk, which slows large downloads badly.
    $ProgressPreference = 'SilentlyContinue'
    foreach ($u in $nodeUrls) {
        try {
            Write-Host "==> downloading $u"
            Invoke-WebRequest -Uri $u -OutFile $nodeZip -UseBasicParsing
            if (Test-NodeZip $nodeZip) { break }
            Write-Warning "SHA256 mismatch from $u"
        } catch {
            Write-Warning "download failed from ${u}: $_"
        }
    }
}
if (-not (Test-NodeZip $nodeZip)) { throw "Node.js $nodeVersion zip unavailable or hash mismatch." }

$nodeOutDir = Join-Path $publishDir 'runtime\node'
New-Item -ItemType Directory -Force -Path $nodeOutDir | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipArchive = [System.IO.Compression.ZipFile]::OpenRead($nodeZip)
try {
    $entry = $zipArchive.Entries | Where-Object { $_.FullName -eq "node-$nodeVersion-win-x64/node.exe" } | Select-Object -First 1
    if (-not $entry) { throw "node.exe not found in $nodeZipName" }
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $nodeOutDir 'node.exe'), $true)
    # MIT requires the copyright/permission notice to travel with the binary.
    $lic = $zipArchive.Entries | Where-Object { $_.FullName -eq "node-$nodeVersion-win-x64/LICENSE" } | Select-Object -First 1
    if (-not $lic) { throw "LICENSE not found in $nodeZipName" }
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($lic, (Join-Path $nodeOutDir 'LICENSE'), $true)
} finally {
    $zipArchive.Dispose()
}
Write-Host "==> bundled node.exe $nodeVersion"

# Smoke-check bundled Node proxies before archiving: fail the release if node_modules
# or any desktop-used Kugou module was missed during clean-checkout publish.
$bundledNodeExe = Join-Path $nodeOutDir 'node.exe'
$requiredProxyPaths = @(
    (Join-Path $publishDir 'server\start.js'),
    (Join-Path $publishDir 'server\node_modules\NeteaseCloudMusicApi\server.js'),
    (Join-Path $publishDir 'server-kugou\start.js'),
    (Join-Path $publishDir 'server-kugou\node_modules\express\package.json')
)
foreach ($reqPath in $requiredProxyPaths) {
    if (-not (Test-Path -LiteralPath $reqPath)) {
        throw "Bundled proxy verification failed: missing required file $reqPath"
    }
}
Write-Host "==> verifying bundled Netease & Kugou proxies with bundled node.exe"
$smokeScript = @'
const fs = require('node:fs');
const path = require('node:path');
const root = process.argv[1];
const neteaseDir = path.join(root, 'server');
require(path.join(neteaseDir, 'node_modules', 'NeteaseCloudMusicApi', 'generateConfig'));
require(path.join(neteaseDir, 'node_modules', 'NeteaseCloudMusicApi', 'server'));
const kugouDir = path.join(root, 'server-kugou');
require(path.join(kugouDir, 'server.js'));
const modDir = path.join(kugouDir, 'module');
const mods = fs.readdirSync(modDir).filter((f) => f.endsWith('.js') && !f.startsWith('_'));
const requiredModules = [
  'search.js', 'song_url.js', 'song_url_auth_merge.js', 'song_url_auth.js', 'song_auth.js',
  'login_qr_key.js', 'login_qr_check.js', 'login_token.js', 'register_dev.js',
  'user_verify.js', 'user_vip_detail.js', 'user_detail.js', 'user_playlist.js',
  'playlist_track_all_new.js', 'verify_bridge_start.js', 'verify_bridge_info.js',
  'verify_bridge_submit.js', 'get_verify_info.js', 'verify_user_info.js'
];
const missingModules = requiredModules.filter((f) => !mods.includes(f));
if (missingModules.length) {
  throw new Error('Missing required modules in bundled server-kugou/module: ' + missingModules.join(', '));
}
for (const f of mods) {
  require(path.join(modDir, f));
}
console.log('Proxy smoke check passed: netease + ' + mods.length + ' kugou modules');
'@
& $bundledNodeExe -e $smokeScript $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "Bundled proxy smoke check failed with exit code $LASTEXITCODE"
}

# Ship license texts with the archive so offline users can read them.
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $publishDir -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination $publishDir -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'licenses') -Destination $publishDir -Recurse -Force

# Stage as a single top-level folder so extracting does not scatter files.
$stageDir = Join-Path $outDir $stageName
if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
Move-Item -LiteralPath $publishDir -Destination $stageDir

$zipPath = Join-Path $outDir "$stageName.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

$sevenZip = Get-Command '7z' -ErrorAction SilentlyContinue
if ($sevenZip) {
    Write-Host "==> compressing with 7z"
    # 7z keeps the staged folder name as the zip root layer.
    & 7z a -tzip $zipPath $stageDir | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7z failed with exit code $LASTEXITCODE" }
} else {
    # Compress-Archive on Windows PowerShell 5.1 writes entry names with backslashes; tools other
    # than Explorer and 7-Zip then read each entry as one flat file name. bsdtar ships with
    # Windows 10 and writes standard names, keeping the staged folder as the zip root layer.
    Write-Host "==> compressing with bsdtar (7z not on PATH)"
    $bsdtar = Join-Path $env:SystemRoot 'System32\tar.exe'
    if (-not (Test-Path -LiteralPath $bsdtar)) { throw "bsdtar not found at $bsdtar; install 7-Zip or add 7z to PATH." }
    Push-Location -LiteralPath $outDir
    try {
        & $bsdtar -a -c -f $zipPath $stageName
        if ($LASTEXITCODE -ne 0) { throw "bsdtar failed with exit code $LASTEXITCODE" }
    } finally {
        Pop-Location
    }
}

$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $zipPath)" | Out-File -FilePath "$zipPath.sha256" -Encoding ascii

$sizeMb = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
Write-Host "==> done: $zipPath ($sizeMb MB)"
Write-Host "SHA256: $hash"

if ($PackInstaller) {
    $vpkCmd = Get-Command 'vpk' -ErrorAction SilentlyContinue
    if ($vpkCmd) {
        $vpkExe = $vpkCmd.Source
    } else {
        $toolCandidate = Join-Path $env:USERPROFILE '.dotnet\tools\vpk.exe'
        if (Test-Path -LiteralPath $toolCandidate) {
            $vpkExe = $toolCandidate
        } else {
            throw "vpk CLI not found on PATH or at $toolCandidate. Install with: dotnet tool install -g vpk"
        }
    }

    $vpkOutDir = Join-Path $outDir 'velopack'
    if (Test-Path -LiteralPath $vpkOutDir) { Remove-Item -LiteralPath $vpkOutDir -Recurse -Force }
    $iconPath = Join-Path $repoRoot 'AIRadio.Desktop\Assets\airadio.ico'

    Write-Host "==> vpk pack (TuanRadio v$Version)"
    & $vpkExe pack `
        --packId 'TuanRadio' `
        --packVersion $Version `
        --packDir $stageDir `
        --mainExe 'AIRadio.exe' `
        --packTitle 'TuanRadio FM' `
        --runtime $rid `
        --channel 'win' `
        --icon $iconPath `
        --outputDir $vpkOutDir
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE" }

    $setupPath = Join-Path $vpkOutDir 'TuanRadio-win-Setup.exe'
    if (-not (Test-Path -LiteralPath $setupPath)) {
        throw "Expected installer not found at $setupPath"
    }

    $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$setupHash  $(Split-Path -Leaf $setupPath)" | Out-File -FilePath "$setupPath.sha256" -Encoding ascii
    $setupSizeMb = [math]::Round((Get-Item -LiteralPath $setupPath).Length / 1MB, 1)
    Write-Host "==> installer done: $setupPath ($setupSizeMb MB)"
    Write-Host "Setup SHA256: $setupHash"
}
