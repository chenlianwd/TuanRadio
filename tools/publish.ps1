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
# Optional Authenticode signing: -SignTemplate (or the TUANRADIO_SIGN_TEMPLATE environment variable) is a
# command line in which {{file}} is replaced by the file to sign, e.g.
#   signtool sign /fd SHA256 /tr http://timestamp.digicert.com/td SHA256 /f cert.pfx /p "..." {{file}}
# When it is empty nothing is signed and the output is exactly what it was before.

param(
    [string]$Version = "",
    [switch]$PackInstaller,
    [string]$SignTemplate = $env:TUANRADIO_SIGN_TEMPLATE,
    [string[]]$SignInclude = @('AIRadio*.exe', 'AIRadio*.dll')
)

$ErrorActionPreference = 'Stop'

# Runs the template on one file and insists that the tool succeeded and actually changed the file.
function Invoke-CodeSign([string]$file) {
    # Split the template first so even a bare {{file}} stays one argument for paths with spaces.
    $parts = @([regex]::Matches($SignTemplate, '"([^"]*)"|(\S+)') | ForEach-Object {
        $part = if ($_.Groups[1].Success) { $_.Groups[1].Value } else { $_.Groups[2].Value }
        $part.Replace('{{file}}', $file)
    })
    if (-not $SignTemplate.Contains('{{file}}')) { $parts += $file }
    [string[]]$toolArguments = @($parts | Select-Object -Skip 1)
    $before = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    & $parts[0] @toolArguments
    if ($LASTEXITCODE -ne 0) { throw "Code signing failed with exit code ${LASTEXITCODE}: $file" }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -eq $before) {
        throw "Code signing left the file unchanged: $file"
    }
    Write-Host "    signed $(Split-Path -Leaf $file)"
}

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
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Invalid release version." }
$check = Join-Path $PSScriptRoot 'check-public.ps1'
$stageName = "TuanRadio-v$Version-$rid"

Write-Host "==> dotnet publish ($configuration, $rid, self-contained, public host, v$Version)"
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
dotnet publish $project -c $configuration -r $rid --self-contained -p:Version=$Version -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# PDBs are not needed to run the app.
Get-ChildItem -LiteralPath $publishDir -Recurse -Filter '*.pdb' |
    Remove-Item -Force

# Ship license texts with the archive so offline users can read them.
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $publishDir -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination $publishDir -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'licenses') -Destination $publishDir -Recurse -Force

& $check -Path $publishDir

# Stage as a single top-level folder so extracting does not scatter files.
$stageDir = Join-Path $outDir $stageName
if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
Move-Item -LiteralPath $publishDir -Destination $stageDir

# Sign the app's own binaries before anything is archived, so the portable zip and the update package carry them.
if ($SignTemplate) {
    $toSign = @($SignInclude | ForEach-Object { Get-ChildItem -LiteralPath $stageDir -Recurse -Filter $_ -File } |
        Sort-Object FullName -Unique)
    if ($toSign.Count -eq 0) { throw "Code signing was requested but nothing matched: $($SignInclude -join ', ')" }
    Write-Host "==> code signing ($($toSign.Count) files)"
    foreach ($file in $toSign) { Invoke-CodeSign $file.FullName }
}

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

& $check -Path $zipPath -ReferenceDirectory $stageDir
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

    $package = Join-Path $vpkOutDir "TuanRadio-$Version-full.nupkg"
    & $check -Path $package -ReferenceDirectory $stageDir
    $feed = Get-Content -LiteralPath (Join-Path $vpkOutDir 'releases.win.json') -Raw | ConvertFrom-Json
    $asset = @($feed.Assets | Where-Object { $_.FileName -eq (Split-Path $package -Leaf) })
    if ($asset.Count -ne 1 -or $asset[0].Size -ne (Get-Item $package).Length -or
        $asset[0].SHA256 -ne (Get-FileHash $package -Algorithm SHA256).Hash) { throw "Update feed mismatch" }
    # Unsigned Velopack setup bundles the verified full update package at EOF.
    $bundle = [IO.File]::OpenRead($setupPath)
    try {
        [void]$bundle.Seek(-$asset[0].Size, [IO.SeekOrigin]::End)
        if ((Get-FileHash -InputStream $bundle -Algorithm SHA256).Hash -ne $asset[0].SHA256) {
            throw "Installer payload differs from the verified update"
        }
    } finally { $bundle.Dispose() }
    # The installer is signed last: a signature is appended to the file, so the payload check above must run first.
    if ($SignTemplate) {
        Write-Host "==> code signing (installer)"
        Invoke-CodeSign $setupPath
    }
    $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$setupHash  $(Split-Path -Leaf $setupPath)" | Out-File -FilePath "$setupPath.sha256" -Encoding ascii
    $setupSizeMb = [math]::Round((Get-Item -LiteralPath $setupPath).Length / 1MB, 1)
    Write-Host "==> installer done: $setupPath ($setupSizeMb MB)"
    Write-Host "Setup SHA256: $setupHash"
}
