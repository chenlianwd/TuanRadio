<#
.SYNOPSIS
    Initialize a persistent Android signing keystore for unified local + CI APK builds.
.DESCRIPTION
    Generates a PKCS12 RSA-4096 keystore outside the repository (default: %USERPROFILE%\.tuanradio\tuanradio-android.jks),
    writes the gitignored AIRadio.Android\signing.local.props file so local Release builds use the exact same certificate,
    and exports the 4 GitHub Actions Secret values to a user-only file (%USERPROFILE%\.tuanradio\github-secrets.txt).
#>
[CmdletBinding()]
param(
    [string]$KeystorePath = (Join-Path $env:USERPROFILE ".tuanradio\tuanradio-android.jks"),
    [string]$Alias = "tuanradio",
    [string]$SecretsOutputPath = (Join-Path $env:USERPROFILE ".tuanradio\github-secrets.txt"),
    [switch]$Force
)

$ErrorActionPreference = "Stop"

function Find-Keytool {
    $cmd = Get-Command keytool -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @()
    if ($env:JAVA_HOME) {
        $candidates += Join-Path $env:JAVA_HOME "bin\keytool.exe"
    }
    foreach ($root in @(
        "C:\Program Files (x86)\Android\openjdk",
        "C:\Program Files\Android",
        "C:\Program Files\Microsoft",
        "C:\Program Files\Eclipse Adoptium",
        "C:\Program Files\Java"
    )) {
        if (Test-Path $root) {
            $found = Get-ChildItem $root -Recurse -Filter "keytool.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($found) { $candidates += $found.FullName }
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    throw "keytool.exe not found. Please install JDK 21 or set JAVA_HOME."
}

function New-RandomPassword([int]$Length = 32) {
    $chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789"
    $bytes = New-Object byte[] $Length
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    }
    finally {
        $rng.Dispose()
    }
    $sb = New-Object System.Text.StringBuilder $Length
    foreach ($b in $bytes) {
        [void]$sb.Append($chars[$b % $chars.Length])
    }
    return $sb.ToString()
}

function Restrict-FileToCurrentUser([string]$Path) {
    $user = "$env:USERDOMAIN\$env:USERNAME"
    & icacls $Path /inheritance:r /grant:r "${user}:(R,W)" | Out-Null
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $repoRoot "AIRadio.Android\signing.local.props"
$keystoreDir = Split-Path -Parent $KeystorePath
$secretsDir = Split-Path -Parent $SecretsOutputPath

if (-not (Test-Path $keystoreDir)) {
    New-Item -ItemType Directory -Path $keystoreDir -Force | Out-Null
}
if (-not (Test-Path $secretsDir)) {
    New-Item -ItemType Directory -Path $secretsDir -Force | Out-Null
}

$keytool = Find-Keytool

if ((Test-Path $KeystorePath) -and (-not $Force)) {
    throw "Keystore already exists at '$KeystorePath'. Refusing to overwrite existing signing identity (pass -Force only if you intentionally want a new certificate)."
}

if ((Test-Path $KeystorePath) -and $Force) {
    Remove-Item -Path $KeystorePath -Force
}

$password = New-RandomPassword -Length 32

Write-Host "Generating persistent Android release keystore..."
& $keytool -genkeypair -v `
    -storetype PKCS12 `
    -keystore $KeystorePath `
    -alias $Alias `
    -keyalg RSA `
    -keysize 4096 `
    -validity 10000 `
    -storepass $password `
    -keypass $password `
    -dname "CN=TuanRadio, OU=Mobile, O=TuanRadio, L=Shanghai, ST=Shanghai, C=CN" | Out-Null

if ($LASTEXITCODE -ne 0) {
    throw "keytool failed with exit code $LASTEXITCODE"
}

Restrict-FileToCurrentUser -Path $KeystorePath

# Write gitignored MSBuild signing properties for local Release builds
$xmlEscapedPath = [System.Security.SecurityElement]::Escape($KeystorePath)
$xmlEscapedAlias = [System.Security.SecurityElement]::Escape($Alias)
$xmlEscapedPass = [System.Security.SecurityElement]::Escape($password)

$propsContent = @"
<Project>
  <!-- Local persistent Android signing config (gitignored; do not commit). -->
  <PropertyGroup Condition="'`$(Configuration)' == 'Release'">
    <AndroidKeyStore>True</AndroidKeyStore>
    <AndroidSigningKeyStore>$xmlEscapedPath</AndroidSigningKeyStore>
    <AndroidSigningStorePass>$xmlEscapedPass</AndroidSigningStorePass>
    <AndroidSigningKeyAlias>$xmlEscapedAlias</AndroidSigningKeyAlias>
    <AndroidSigningKeyPass>$xmlEscapedPass</AndroidSigningKeyPass>
  </PropertyGroup>
</Project>
"@

[System.IO.File]::WriteAllText($propsPath, $propsContent, [System.Text.UTF8Encoding]::new($false))
Restrict-FileToCurrentUser -Path $propsPath

# Export GitHub Actions secrets reference file (outside repo, user-only ACL)
$base64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($KeystorePath))
$fingerprint = (& $keytool -list -v -keystore $KeystorePath -storepass $password -alias $Alias | Select-String "SHA256:").ToString().Trim()

$secretsContent = @"
# TuanRadio Android Unified Signing Secrets (GitHub Settings -> Secrets and variables -> Actions)
# Keep this file private and back up '$KeystorePath' safely.
# Certificate $fingerprint

ANDROID_KEY_ALIAS=$Alias
ANDROID_KEYSTORE_PASSWORD=$password
ANDROID_KEY_PASSWORD=$password
ANDROID_KEYSTORE_BASE64=$base64
"@

[System.IO.File]::WriteAllText($SecretsOutputPath, $secretsContent, [System.Text.UTF8Encoding]::new($false))
Restrict-FileToCurrentUser -Path $SecretsOutputPath

Write-Host "Done!"
Write-Host "  Keystore:           $KeystorePath"
Write-Host "  Local build props:  $propsPath (gitignored)"
Write-Host "  GitHub secrets:     $SecretsOutputPath (user-only ACL)"
Write-Host "  Certificate:        $fingerprint"
