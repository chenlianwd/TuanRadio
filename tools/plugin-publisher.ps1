#requires -Version 7.4
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates
# Run from the host checkout. No passwords are passed to build processes.
[CmdletBinding()]
param(
    [ValidateSet('Init','Check','Package','Backup','Restore')][string]$Action = 'Check',
    [string[]]$Repositories,
    [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$HostSigner,
    [string]$Vault = (Join-Path $HOME '.tuanradio/plugin-publisher'),
    [string]$BackupDirectory,
    [string]$PackageDirectory = (Join-Path $HOME '.tuanradio/plugin-packages'),
    [string]$Sdk = 'C:\Program Files (x86)\Android\android-sdk',
    [string]$Jdk = 'C:\Program Files (x86)\Android\openjdk\jdk-21.0.8',
    [string]$BuildTools = '37.0.0'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows) { throw 'Requires Windows user protection (DPAPI).' }
function Assert-OutsideCheckout([string]$Path) {
    $dir = [IO.DirectoryInfo]::new($Path)
    while ($dir) {
        if (Test-Path -LiteralPath (Join-Path $dir.FullName '.git')) { throw 'Keep keys outside all checkouts.' }
        if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Use a direct local directory.' }
        $dir = $dir.Parent
    }
}
function New-PrivateDirectory([string]$Path) {
    Assert-OutsideCheckout $Path
    if (Test-Path -LiteralPath $Path) { throw "Refusing to overwrite $Path" }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    $null = [IO.FileSystemAclExtensions]::CreateDirectory($acl, $Path)
}
function Open-PublisherCertificate([string]$Path, [securestring]$Password) {
    $flags = [X509KeyStorageFlags]::EphemeralKeySet -bor [X509KeyStorageFlags]::Exportable
    return [X509Certificate2]::new($Path, $Password, $flags)
}
function Remove-VerifiedBuildStage([string]$Path) {
    $dir = Get-Item -LiteralPath $Path -Force
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if (!$dir.PSIsContainer -or $dir.Parent.FullName -ne $temp -or $dir.Name -notmatch '^tr-build-[a-z0-9]{8}\.[a-z0-9]{3}$' -or
        ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected build directory.' }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
function Write-PublisherCertificate([string]$Platform) {
    $secret = [Convert]::ToHexString([RandomNumberGenerator]::GetBytes(32))
    $password = ConvertTo-SecureString $secret -AsPlainText -Force
    $rsa = [RSA]::Create(3072)
    try {
        $request = [CertificateRequest]::new("CN=TuanRadio Private Plugins $Platform", $rsa, 'SHA256', [RSASignaturePadding]::Pkcs1)
        $now = [DateTimeOffset]::UtcNow
        $cert = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddYears(30))
        try {
            $cert.FriendlyName = 'publisher'
            [IO.File]::WriteAllBytes("$Vault/$Platform.pfx", $cert.Export([X509ContentType]::Pfx, $password))
            ConvertFrom-SecureString $password | Set-Content -LiteralPath "$Vault/$Platform.dpapi" -Encoding ascii
            return $cert.GetCertHashString('SHA256')
        } finally { $cert.Dispose() }
    } finally { $rsa.Dispose(); $password.Dispose() }
}
$Vault = [IO.Path]::GetFullPath($Vault)
Assert-OutsideCheckout $Vault
$settings = "$Vault/publisher.json"
if ($Action -in 'Init','Restore') {
    if (!$HostSigner -or !$Repositories) { throw 'Init requires -Repositories and the verified Android -HostSigner.' }
    $roots = foreach ($repo in $Repositories) {
        $path = (Resolve-Path -LiteralPath $repo).Path
        if (!(Test-Path -LiteralPath "$path/build/package.ps1")) { throw "Missing package script in $path" }
        $path
    }
    if ($Action -eq 'Restore') {
        if (!$BackupDirectory) { throw 'Select the backup directory.' }
        $source = Get-Content -LiteralPath "$BackupDirectory/publisher.json" -Raw | ConvertFrom-Json
        if ($source.hostSigner -ne $HostSigner) { throw 'Unexpected host binding.' }
        $restorePassword = Read-Host 'Offline backup password' -AsSecureString
        # Check both identities before creating anything. Do not run paths supplied by a backup.
        foreach ($platform in 'windows','android') {
            $cert = Open-PublisherCertificate "$BackupDirectory/$platform.pfx" $restorePassword
            try {
                if (!$cert.HasPrivateKey -or $cert.GetCertHashString('SHA256') -cne $source.$platform) {
                    throw "Invalid $platform backup."
                }
            } finally { $cert.Dispose() }
        }
    }
    New-PrivateDirectory $Vault
    $pins = @{}
    foreach ($platform in 'windows','android') {
        if ($Action -eq 'Init') {
            $pins[$platform] = Write-PublisherCertificate $platform
        } else {
            $cert = Open-PublisherCertificate "$BackupDirectory/$platform.pfx" $restorePassword
            $newPassword = ConvertTo-SecureString ([Convert]::ToHexString([RandomNumberGenerator]::GetBytes(32))) -AsPlainText -Force
            try {
                [IO.File]::WriteAllBytes("$Vault/$platform.pfx", $cert.Export([X509ContentType]::Pfx, $newPassword))
                ConvertFrom-SecureString $newPassword | Set-Content -LiteralPath "$Vault/$platform.dpapi" -Encoding ascii
                $pins[$platform] = $cert.GetCertHashString('SHA256')
            } finally { $cert.Dispose(); $newPassword.Dispose() }
        }
    }
    [ordered]@{
        repositories = @($roots)
        hostSigner = $HostSigner.ToUpperInvariant()
        windows = $pins.windows
        android = $pins.android
    } | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding utf8
}
$cfg = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json
if ($cfg.hostSigner -notmatch '^[A-F0-9]{64}$') { throw 'Invalid host pin.' }
Write-Host "Android host fm.tuanradio.android SHA-256 $($cfg.hostSigner)"
if ($Action -eq 'Package') {
    $PackageDirectory = [IO.Path]::GetFullPath($PackageDirectory)
    Assert-OutsideCheckout $PackageDirectory
    $output = Join-Path $PackageDirectory (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
    $null = New-Item -ItemType Directory -Path $output
    $hashes = @()
}
if ($Action -eq 'Backup') {
    if (!$BackupDirectory) { throw 'Select an offline backup directory.' }
    $backupPassword = Read-Host 'New password for the offline backup (at least 16 characters)' -AsSecureString
    if ($backupPassword.Length -lt 16) { throw 'Backup password too short.' }
    $confirmation = Read-Host 'Confirm backup password' -AsSecureString
    if ([Net.NetworkCredential]::new('', $backupPassword).Password -cne [Net.NetworkCredential]::new('', $confirmation).Password) { throw 'Passwords do not match.' }
    New-PrivateDirectory $BackupDirectory
    Copy-Item -LiteralPath $settings -Destination $BackupDirectory
}
foreach ($platform in 'windows','android') {
    $pwdSecure = Get-Content -LiteralPath "$Vault/$platform.dpapi" | ConvertTo-SecureString
    $cert = Open-PublisherCertificate "$Vault/$platform.pfx" $pwdSecure
    try {
        if (!$cert.HasPrivateKey -or $cert.GetCertHashString('SHA256') -cne $cfg.$platform -or
            $cert.NotAfter -le (Get-Date).AddDays(30) -or $cert.NotBefore -gt (Get-Date)) { throw "Invalid $platform identity" }
        Write-Host "$platform SHA-256 $($cfg.$platform)  expires $($cert.NotAfter.ToString('yyyy-MM-dd'))"
        if ($Action -eq 'Backup') {
            $destination = Join-Path $BackupDirectory "$platform.pfx"
            [IO.File]::WriteAllBytes($destination, $cert.Export([X509ContentType]::Pfx, $backupPassword))
            $copy = Open-PublisherCertificate $destination $backupPassword
            try { if (!$copy.HasPrivateKey -or $copy.GetCertHashString('SHA256') -cne $cfg.$platform) { throw 'Backup verification failed.' } }
            finally { $copy.Dispose() }
        }
        if ($Action -ne 'Package') { continue }
        foreach ($repo in $cfg.repositories) {
            # Build outside the checkout so Android can use the installed workload SDK.
            $stage = [IO.Directory]::CreateTempSubdirectory('tr-build-').FullName
            foreach ($item in 'build','src','tests','protocol','Directory.Build.props') {
                $source = Join-Path $repo $item
                if (Test-Path $source -PathType Leaf) { Copy-Item -LiteralPath $source -Destination $stage; continue }
                $null = & robocopy $source "$stage/$item" /E /XD bin obj .git /XJ /R:1 /W:1
                if ($LASTEXITCODE -ge 8) { throw 'Failed to stage plugin source.' }
            }
            if ($platform -eq 'windows') {
                Copy-Item -LiteralPath "$repo/global.json" -Destination $stage
                & "$stage/build/package.ps1" -Platform windows -ExpectedSigner $cfg.windows -Certificate $cert
            } else {
                # SunPKCS12 assigns the sole private key in a Windows-exported PFX the alias 1.
                & "$stage/build/package.ps1" -Platform android -ExpectedSigner $cfg.android -KeyStore "$Vault/android.pfx" -KeyAlias '1' -Password $pwdSecure -HostPackage fm.tuanradio.android -HostSignerSha256 $cfg.hostSigner -Sdk $Sdk -Jdk $Jdk -BuildTools $BuildTools
            }
            if ($LASTEXITCODE) { throw "Failed to package $platform" }
            $meta = @(Get-ChildItem "$stage/artifacts" -Recurse -Filter package.json)
            if ($meta.Count -ne 1) { throw 'Expected one verified package.' }
            $info = Get-Content $meta[0].FullName -Raw | ConvertFrom-Json
            if ($info.signer -cne $cfg.$platform -or $info.platform -ne $platform -or
                $info.file -ne [IO.Path]::GetFileName($info.file) -or (Test-Path -LiteralPath "$output/$($info.file)")) {
                throw 'Unexpected package or duplicate file.'
            }
            $package = Join-Path $meta[0].DirectoryName $info.file
            if ($platform -eq 'android') {
                $tree = & "$Sdk/build-tools/$BuildTools/aapt.exe" dump xmltree $package AndroidManifest.xml
                if ($LASTEXITCODE -or ($tree -join "`n") -notmatch 'android:value[^=]*="fm\.tuanradio\.android"' -or
                    ($tree -join "`n") -notmatch ('android:value[^=]*="sha256:' + $cfg.hostSigner + '"')) {
                    throw 'APK host binding mismatch.'
                }
            }
            Copy-Item -LiteralPath $package -Destination $output
            Copy-Item -LiteralPath $meta[0].FullName -Destination "$output/$($info.file).json"
            if ((Get-FileHash -LiteralPath "$output/$($info.file)").Hash -ne $info.sha256) { throw 'Copy verification failed.' }
            $hashes += "$($info.sha256)  $($info.file)"
            Remove-VerifiedBuildStage $stage
        }
    } finally { $cert.Dispose(); $pwdSecure.Dispose() }
}
if ($Action -eq 'Package') {
    $hashes | Set-Content -LiteralPath "$output/SHA256SUMS.txt" -Encoding ascii
    Write-Host "Output $output"
}
