# Build and pack the example plugin fixtures for the Windows plugin process tests, then optionally run them.
# Packages are signed with throwaway certificates that expire after seven days; none of them is a publisher identity.
# Usage:  plugins/Example/build-fixtures.ps1 [-Test]
# Run it from a folder whose global.json pins the SDK you want (the repository root has none).
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'release/plugin-fixtures'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null

function Build([string]$name, [string]$role) {
    $dir = Join-Path $out $name
    $properties = @()
    if ($role) { $properties += "-p:ExamplePluginRole=$role" }
    $log = dotnet publish (Join-Path $root 'plugins/Example/WindowsSource') -c Release -o $dir @properties
    if ($LASTEXITCODE) { $log | Write-Host; throw "publish failed: $name" }
    $package = Join-Path $out "$name.trplugin"
    $pin = & (Join-Path $dir 'WindowsSource.exe') --pack $package
    if ($LASTEXITCODE -or "$pin" -notmatch '^[0-9A-F]{64}$') { throw "pack failed: $name ($pin)" }
    Write-Host "$name  $package"
    Write-Host "        sha256 $pin"
    return $pin
}

$single = Build 'single' ''
$first = Build 'first' 'first'
$second = Build 'second' 'second'

if (-not $Test) { exit 0 }

$env:TUANRADIO_TEST_PLUGIN = Join-Path $out 'single.trplugin'
$env:TUANRADIO_TEST_SIGNER = $single
$env:TUANRADIO_DUAL_A = Join-Path $out 'first.trplugin'
$env:TUANRADIO_DUAL_PIN_A = $first
$env:TUANRADIO_DUAL_B = Join-Path $out 'second.trplugin'
$env:TUANRADIO_DUAL_PIN_B = $second
dotnet test (Join-Path $root 'AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/AIRadio.Desktop.Tests.csproj') -c Release `
    --filter 'FullyQualifiedName~WindowsPluginTests.SignedFixture|FullyQualifiedName~WindowsPluginTests.TwoProcesses'
exit $LASTEXITCODE
