#Requires -Version 7.0
<#
.SYNOPSIS
    Builds repeatable MSIX packages (and optional MSIX bundle) for boombox.

.DESCRIPTION
    Packages boombox.csproj via the WinApp CLI (`winapp package`) into `artifacts\`.
    Release builds use NativeAOT by default (configured in boombox.csproj) and bundle
    the Windows App SDK runtime (`--self-contained`, i.e. WindowsAppSDKSelfContained=true)
    so the resulting MSIX installs cleanly on a stock Windows 11 machine or Windows Sandbox
    without requiring a separately installed Microsoft.WindowsAppRuntime.2 framework package.
    Pass -FrameworkDependent to omit the bundled Windows App SDK runtime (for example, for
    Microsoft Store distribution where the Store provisions the framework package).

    Packages are unsigned by default. Provide -CertPath (or BOOMBOX_SIGN_CERT) to sign
    generated packages with `winapp sign` (optionally with -Timestamp / BOOMBOX_SIGN_TIMESTAMP).

    Cross-compiling NativeAOT for win-arm64 requires the Visual Studio MSVC ARM64 build tools
    component (`Microsoft.VisualStudio.Component.VC.Tools.ARM64`). If that component is missing,
    ARM64 is skipped with a clear message unless -Arm64R2RFallback or -NoAot is specified.

.PARAMETER Arch
    Target architectures to build: x64, arm64, or both (default: x64, arm64).

.PARAMETER Configuration
    MSBuild configuration (default: Release).

.PARAMETER OutputDir
    Output directory for packaged artifacts (default: <repo>\artifacts).

.PARAMETER Bundle
    Also create a multi-architecture .msixbundle in a single `winapp package` invocation
    when two or more architectures are built with the same compilation profile.

.PARAMETER FrameworkDependent
    Declare a framework dependency on Microsoft.WindowsAppRuntime.2 instead of bundling
    the Windows App SDK runtime (`--self-contained`). Produces a smaller MSIX (~13.8 MB vs
    ~37.2 MB for x64 NativeAOT), suitable for Microsoft Store or machines with the matching
    Windows App Runtime framework package already available.

.PARAMETER Store
    Build an unsigned, framework-dependent Microsoft Store submission artifact (`.msixupload`)
    under `artifacts\`. Automatically bundles x64 + arm64 into a single `.msixbundle` inside
    the `.msixupload` when MSVC ARM64 build tools are installed (otherwise falls back to x64-only
    `.msix` inside the `.msixupload` with a clear warning), and packs matching per-architecture
    `.appxsym` symbol archives for Partner Center crash analytics unless -NoSymbols is set.
    Requires Release configuration, enforces Store 4-part version rules (Major.Minor.Build.0),
    and warns if Package.appxmanifest still contains placeholder identity values.

.PARAMETER NoSymbols
    When used with -Store, omit `.appxsym` symbol archives from the generated `.msixupload`.

.PARAMETER NoAot
    Build self-contained, trimmed, ReadyToRun (CoreCLR) packages (-p:BoomboxAot=false)
    instead of NativeAOT. Does not require MSVC ARM64 tools for win-arm64.

.PARAMETER Arm64R2RFallback
    When MSVC ARM64 build tools are missing, build arm64 with ReadyToRun (-p:BoomboxAot=false)
    instead of skipping arm64.

.PARAMETER CertPath
    Optional path to a .pfx code-signing certificate. Falls back to $env:BOOMBOX_SIGN_CERT.
    The certificate Subject must match Identity.Publisher in Package.appxmanifest.

.PARAMETER CertPassword
    Password for -CertPath. Falls back to $env:BOOMBOX_SIGN_CERT_PASSWORD, or `password`
    (the `winapp cert generate` default) if unset.

.PARAMETER Timestamp
    Optional RFC 3161 timestamp server URL (for example, http://timestamp.digicert.com).
    Falls back to $env:BOOMBOX_SIGN_TIMESTAMP.

.EXAMPLE
    pwsh -File scripts/package.ps1
    Builds unsigned Release NativeAOT self-contained packages under artifacts\ (skips ARM64 if MSVC ARM64 tools are missing).

.EXAMPLE
    pwsh -File scripts/package.ps1 -Arch x64 -CertPath ..\tasks\pkg-cert\boombox-dev.pfx
    Builds and dev-signs the Release NativeAOT self-contained x64 MSIX package.

.EXAMPLE
    pwsh -File scripts/package.ps1 -FrameworkDependent -Arch x64
    Builds the smaller framework-dependent MSIX declaring Microsoft.WindowsAppRuntime.2.

.EXAMPLE
    pwsh -File scripts/package.ps1 -Arm64R2RFallback
    Builds x64 NativeAOT and arm64 ReadyToRun MSIX packages when MSVC ARM64 tools are unavailable.

.EXAMPLE
    pwsh -File scripts/package.ps1 -Bundle -CertPath release.pfx -CertPassword $env:CERT_PW -Timestamp http://timestamp.digicert.com
    Builds and signs x64/arm64 MSIX packages and an .msixbundle with RFC 3161 timestamping.

.EXAMPLE
    pwsh -File scripts/package.ps1 -Store
    Builds an unsigned, framework-dependent Microsoft Store .msixupload (x64+arm64 bundle + .appxsym when ARM64 MSVC tools exist, otherwise x64-only + .appxsym).
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string[]]$Arch = @('x64', 'arm64'),

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [string]$OutputDir = '',

    [switch]$Bundle,

    [switch]$FrameworkDependent,

    [switch]$Store,

    [switch]$NoSymbols,

    [switch]$NoAot,

    [switch]$Arm64R2RFallback,

    [string]$CertPath = $env:BOOMBOX_SIGN_CERT,

    [string]$CertPassword = $env:BOOMBOX_SIGN_CERT_PASSWORD,

    [string]$Timestamp = $env:BOOMBOX_SIGN_TIMESTAMP
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-MsvcArm64Tools {
    $vswhereCandidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe')
    )
    $vswhereCmd = Get-Command vswhere.exe -ErrorAction SilentlyContinue
    if ($vswhereCmd) {
        $vswhereCandidates += $vswhereCmd.Source
    }

    $vswhere = $vswhereCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $vswhere) {
        return $false
    }

    $installPath = & $vswhere -all -products * -requires Microsoft.VisualStudio.Component.VC.Tools.ARM64 -property installationPath 2>$null
    if ($LASTEXITCODE -ne 0) {
        return $false
    }

    return -not [string]::IsNullOrWhiteSpace(($installPath -join ''))
}

function Normalize-DistinguishedName([string]$Dn) {
    try {
        $parsed = [System.Security.Cryptography.X509Certificates.X500DistinguishedName]::new($Dn)
        return $parsed.Format($false).Trim()
    }
    catch {
        return $Dn.Trim()
    }
}

function Invoke-WinApp {
    param(
        [Parameter(Mandatory)]
        [string[]]$Arguments,

        [Parameter(Mandatory)]
        [string]$StepName
    )

    & winapp @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$StepName failed (winapp exit code $LASTEXITCODE)."
    }
}

function Verify-SignedArtifact {
    param(
        [Parameter(Mandatory)]
        [string]$ArtifactPath,

        [string]$ExpectedThumbprint
    )

    $sig = Get-AuthenticodeSignature -LiteralPath $ArtifactPath
    if (-not $sig.SignerCertificate) {
        throw "Signature verification failed for '$ArtifactPath': no signer certificate found (Status=$($sig.Status))."
    }
    if ($sig.Status -in @('NotSigned', 'HashMismatch', 'NotSupportedFileFormat')) {
        throw "Signature verification failed for '$ArtifactPath': Status=$($sig.Status) ($($sig.StatusMessage))."
    }
    if ($ExpectedThumbprint -and ($sig.SignerCertificate.Thumbprint -ne $ExpectedThumbprint)) {
        throw "Signature thumbprint mismatch for '$ArtifactPath': expected $ExpectedThumbprint, got $($sig.SignerCertificate.Thumbprint)."
    }

    return $sig
}

function Find-PublishPdb {
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$Configuration,
        [Parameter(Mandatory)][string]$TargetFramework,
        [Parameter(Mandatory)][string]$AssemblyName,
        [Parameter(Mandatory)][string]$Arch,
        [Parameter(Mandatory)][bool]$UseAot
    )

    $rid = "win-$Arch"
    $platformDir = if ($Arch -eq 'arm64') { 'ARM64' } else { $Arch }
    $candidates = if ($UseAot) {
        @(
            (Join-Path $RepoRoot "bin\$Configuration\$TargetFramework\$rid\publish\$AssemblyName.pdb"),
            (Join-Path $RepoRoot "bin\$platformDir\$Configuration\$TargetFramework\$rid\native\$AssemblyName.pdb")
        )
    }
    else {
        @(
            (Join-Path $RepoRoot "bin\$Configuration\$TargetFramework\$rid\publish-r2r\$AssemblyName.pdb"),
            (Join-Path $RepoRoot "bin\$platformDir\$Configuration\$TargetFramework\$rid\$AssemblyName.pdb")
        )
    }

    foreach ($path in $candidates) {
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path
            if ($item.Length -gt 0) {
                return $item.FullName
            }
        }
    }

    return $null
}

function New-AppxSymArchive {
    param(
        [Parameter(Mandatory)][string]$PdbPath,
        [Parameter(Mandatory)][string]$OutputPath
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    if (Test-Path -LiteralPath $OutputPath) {
        Remove-Item -LiteralPath $OutputPath -Force
    }

    $zip = [System.IO.Compression.ZipFile]::Open($OutputPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip,
            $PdbPath,
            (Split-Path -Leaf $PdbPath),
            [System.IO.Compression.CompressionLevel]::Optimal
        ) | Out-Null
    }
    finally {
        $zip.Dispose()
    }
}

function New-MsixUploadArchive {
    param(
        [Parameter(Mandatory)][pscustomobject[]]$Entries,
        [Parameter(Mandatory)][string]$OutputPath
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    if (Test-Path -LiteralPath $OutputPath) {
        Remove-Item -LiteralPath $OutputPath -Force
    }

    $zip = [System.IO.Compression.ZipFile]::Open($OutputPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $Entries) {
            # Inner .msix/.msixbundle/.appxsym files are already compressed; match MSBuild Store container (Store/NoCompression).
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip,
                $entry.Path,
                $entry.EntryName,
                [System.IO.Compression.CompressionLevel]::NoCompression
            ) | Out-Null
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Test-StorePackageIntegrity {
    param(
        [Parameter(Mandatory)][string]$PackagePath
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $ext = [System.IO.Path]::GetExtension($PackagePath).ToLowerInvariant()
    $outer = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        if ($outer.GetEntry('AppxSignature.p7x')) {
            throw "Store artifact '$PackagePath' unexpectedly contains AppxSignature.p7x (must be unsigned)."
        }

        $msixStreams = [System.Collections.Generic.List[object]]::new()
        if ($ext -eq '.msixbundle') {
            foreach ($entry in $outer.Entries) {
                if ($entry.FullName -like '*.msix') {
                    $ms = [System.IO.MemoryStream]::new()
                    $es = $entry.Open()
                    try { $es.CopyTo($ms) } finally { $es.Dispose() }
                    $ms.Position = 0
                    $msixStreams.Add([pscustomobject]@{ Name = $entry.FullName; Archive = [System.IO.Compression.ZipArchive]::new($ms, [System.IO.Compression.ZipArchiveMode]::Read); BackingStream = $ms })
                }
            }
        }
        else {
            $msixStreams.Add([pscustomobject]@{ Name = (Split-Path -Leaf $PackagePath); Archive = $outer; BackingStream = $null })
        }

        try {
            if ($msixStreams.Count -eq 0) {
                throw "No .msix entries found inside '$PackagePath'."
            }
            foreach ($pkg in $msixStreams) {
                $manifestEntry = $pkg.Archive.GetEntry('AppxManifest.xml')
                if (-not $manifestEntry) {
                    throw "AppxManifest.xml missing inside $($pkg.Name)."
                }
                $reader = [System.IO.StreamReader]::new($manifestEntry.Open())
                try {
                    [xml]$pkgManifest = $reader.ReadToEnd()
                }
                finally {
                    $reader.Dispose()
                }

                $deps = @($pkgManifest.Package.Dependencies.PackageDependency)
                $hasWinAppRuntime = $deps | Where-Object { $_.Name -like 'Microsoft.WindowsAppRuntime.*' }
                if (-not $hasWinAppRuntime) {
                    throw "Store package '$($pkg.Name)' is missing a Microsoft.WindowsAppRuntime.* framework dependency."
                }

                $langs = @($pkgManifest.Package.Resources.Resource | ForEach-Object { $_.Language } | Where-Object { $_ })
                if (-not ($langs -contains 'EN-US') -or -not ($langs -contains 'KO-KR')) {
                    Write-Warning "Store package '$($pkg.Name)' declared languages [$($langs -join ', ')]; expected both EN-US and KO-KR."
                }
            }
        }
        finally {
            foreach ($pkg in $msixStreams) {
                if ($pkg.BackingStream) {
                    $pkg.Archive.Dispose()
                    $pkg.BackingStream.Dispose()
                }
            }
        }
    }
    finally {
        $outer.Dispose()
    }
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$csprojPath = Join-Path $repoRoot 'boombox.csproj'
$manifestPath = Join-Path $repoRoot 'Package.appxmanifest'

if (-not (Test-Path -LiteralPath $csprojPath)) {
    throw "Project file not found: $csprojPath"
}
if (-not (Test-Path -LiteralPath $manifestPath)) {
    throw "Manifest file not found: $manifestPath"
}

if (-not (Get-Command winapp -ErrorAction SilentlyContinue)) {
    throw "WinApp CLI ('winapp') not found on PATH. Install it with: winget install Microsoft.winappcli --source winget"
}

[xml]$manifestXml = Get-Content -LiteralPath $manifestPath -Raw
$identityNode = $manifestXml.Package.Identity
$appDisplayName = [string]$manifestXml.Package.Properties.DisplayName
$packageIdentityName = [string]$identityNode.Name
$packageVersion = [string]$identityNode.Version
$manifestPublisher = [string]$identityNode.Publisher
$publisherDisplayName = [string]$manifestXml.Package.Properties.PublisherDisplayName

[xml]$csprojXml = Get-Content -LiteralPath $csprojPath -Raw
$tfmNode = $csprojXml.SelectSingleNode('/Project/PropertyGroup/TargetFramework')
$targetFramework = if ($tfmNode) { $tfmNode.InnerText.Trim() } else { '' }
$asmNode = $csprojXml.SelectSingleNode('/Project/PropertyGroup/AssemblyName')
$assemblyName = if ($asmNode -and -not [string]::IsNullOrWhiteSpace($asmNode.InnerText)) { $asmNode.InnerText.Trim() } else { 'boombox' }

if ([string]::IsNullOrWhiteSpace($packageVersion)) {
    throw "Identity.Version is missing in $manifestPath."
}
if ([string]::IsNullOrWhiteSpace($manifestPublisher)) {
    throw "Identity.Publisher is missing in $manifestPath."
}

$artifactBaseName = if ([string]::IsNullOrWhiteSpace($appDisplayName)) { 'boombox' } else { $appDisplayName.Trim() }
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot 'artifacts'
}

$explicitCert = $PSBoundParameters.ContainsKey('CertPath')
$explicitTimestamp = $PSBoundParameters.ContainsKey('Timestamp')

if ($Store) {
    if ($Configuration -eq 'Debug') {
        throw "-Store requires Release configuration (Microsoft Store rejects Debug builds)."
    }
    if ($explicitCert -or $explicitTimestamp) {
        throw "-Store produces an unsigned package because the Microsoft Store signs packages after certification. Omit -CertPath and -Timestamp."
    }
    if (-not [string]::IsNullOrWhiteSpace($CertPath) -or -not [string]::IsNullOrWhiteSpace($Timestamp)) {
        Write-Host "Note: ignoring BOOMBOX_SIGN_CERT / BOOMBOX_SIGN_TIMESTAMP in -Store mode (Microsoft Store signs uploaded packages)." -ForegroundColor DarkGray
        $CertPath = ''
        $Timestamp = ''
    }

    if ($packageVersion -notmatch '^(?<major>\d+)\.(?<minor>\d+)\.(?<build>\d+)\.(?<rev>\d+)$') {
        throw "Store requires a 4-part Identity.Version (Major.Minor.Build.0); found '$packageVersion'."
    }
    if ([int]$Matches.major -lt 1 -or [int]$Matches.rev -ne 0) {
        throw "Store requires Identity.Version Major >= 1 and 4th segment (Revision) = 0; found '$packageVersion'."
    }

    $FrameworkDependent = $true

    $isPlaceholderIdentity = (
        $packageIdentityName -eq 'A4ADD3DF-860A-474B-949D-83AEF474A06B' -or
        $manifestPublisher -eq 'CN=AppPublisher' -or
        $publisherDisplayName -eq 'AppPublisher'
    )
    if ($isPlaceholderIdentity) {
        Write-Warning @"
Package.appxmanifest still contains placeholder identity values (Name='$packageIdentityName', Publisher='$manifestPublisher', PublisherDisplayName='$publisherDisplayName').
This build is valid for local inspection/WACK preparation, but Partner Center will reject placeholder identities on upload.
Once Partner Center assigns your real identity, run:
  pwsh -File scripts/set-store-identity.ps1 -IdentityName "<Name>" -IdentityPublisher "CN=<GUID>" -PublisherDisplayName "<Publisher>" -DisplayName "<ReservedName>"
"@
    }
}
elseif ($NoSymbols) {
    Write-Warning "-NoSymbols only applies to -Store mode and will be ignored."
}

$selfContainedRuntime = -not $FrameworkDependent
$runtimeLabel = if ($selfContainedRuntime) { 'SelfContained' } else { 'FrameworkDep' }
$runtimeSuffix = if ($Store) { '_store' } elseif ($selfContainedRuntime) { '' } else { '_framework' }

$shouldSign = -not [string]::IsNullOrWhiteSpace($CertPath)
if (-not $shouldSign -and -not [string]::IsNullOrWhiteSpace($Timestamp)) {
    throw "-Timestamp was specified without -CertPath (or BOOMBOX_SIGN_CERT)."
}

$resolvedCertPath = $null
$effectiveCertPassword = $null
$certThumbprint = $null
$certSubject = $null

if ($shouldSign) {
    if (-not (Test-Path -LiteralPath $CertPath)) {
        throw "Signing certificate not found: $CertPath"
    }
    $resolvedCertPath = (Resolve-Path -LiteralPath $CertPath).Path
    $effectiveCertPassword = if ([string]::IsNullOrEmpty($CertPassword)) { 'password' } else { $CertPassword }

    $certInfoRaw = & winapp cert info $resolvedCertPath --password $effectiveCertPassword --json 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to read signing certificate '$resolvedCertPath'. Verify the file and password.`n$($certInfoRaw -join [Environment]::NewLine)"
    }

    $certInfo = ($certInfoRaw -join [Environment]::NewLine) | ConvertFrom-Json
    if (-not $certInfo.hasPrivateKey) {
        throw "Certificate '$resolvedCertPath' does not contain a private key. Provide a .pfx file."
    }

    $certSubject = [string]$certInfo.subject
    $certThumbprint = [string]$certInfo.thumbprint

    $normCertSubject = Normalize-DistinguishedName $certSubject
    $normManifestPublisher = Normalize-DistinguishedName $manifestPublisher
    if ($normCertSubject -ne $normManifestPublisher) {
        throw "Certificate subject '$certSubject' does not match Package.appxmanifest Identity.Publisher '$manifestPublisher'."
    }
}

# Deduplicate requested architectures while preserving order.
$requestedArches = [System.Collections.Generic.List[string]]::new()
foreach ($a in $Arch) {
    $lower = $a.ToLowerInvariant()
    if (-not $requestedArches.Contains($lower)) {
        $requestedArches.Add($lower)
    }
}

$hasMsvcArm64 = $null
$buildPlan = [System.Collections.Generic.List[pscustomobject]]::new()
$skippedNotes = [System.Collections.Generic.List[string]]::new()

foreach ($targetArch in $requestedArches) {
    $useAot = ($Configuration -ne 'Debug') -and (-not $NoAot)

    if ($targetArch -eq 'arm64' -and $useAot) {
        if ($null -eq $hasMsvcArm64) {
            $hasMsvcArm64 = Test-MsvcArm64Tools
        }

        if (-not $hasMsvcArm64) {
            if ($Arm64R2RFallback) {
                if ($Store -and $requestedArches.Count -gt 1) {
                    throw "Cannot combine -Store and -Arm64R2RFallback across multiple architectures because Store bundling requires a uniform compilation profile. Install 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' for a NativeAOT x64+arm64 bundle, omit -Arm64R2RFallback to build an x64-only NativeAOT Store package, or pass -Store -NoAot for a ReadyToRun x64+arm64 bundle."
                }
                Write-Warning "MSVC ARM64 build tools (Microsoft.VisualStudio.Component.VC.Tools.ARM64) are not installed. Falling back to ReadyToRun (-p:BoomboxAot=false) for arm64."
                $useAot = $false
            }
            elseif ($requestedArches.Count -eq 1) {
                throw @"
Cannot cross-compile NativeAOT for win-arm64: Visual Studio component 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' is not installed.
Install 'MSVC v14x - VS C++ ARM64/ARM64EC build tools' in Visual Studio Installer, or pass -Arm64R2RFallback / -NoAot to build the ReadyToRun fallback (-p:BoomboxAot=false).
"@
            }
            else {
                $note = "arm64 skipped: Visual Studio component 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' is not installed (needed to link NativeAOT win-arm64). Install it or pass -Arm64R2RFallback / -NoAot for ReadyToRun."
                Write-Warning $note
                $skippedNotes.Add($note)
                continue
            }
        }
    }

    $profileLabel = if ($Configuration -eq 'Debug') {
        'Debug'
    }
    elseif ($useAot) {
        'NativeAOT'
    }
    else {
        'ReadyToRun'
    }

    $profileSuffix = if ($Configuration -eq 'Debug') {
        '_debug'
    }
    elseif (-not $useAot) {
        '_r2r'
    }
    else {
        ''
    }

    $fileName = "${artifactBaseName}_${packageVersion}_${targetArch}${profileSuffix}${runtimeSuffix}.msix"
    $buildPlan.Add([pscustomobject]@{
        Arch       = $targetArch
        UseAot     = $useAot
        Profile    = $profileLabel
        OutputPath = Join-Path $OutputDir $fileName
    })
}

if ($buildPlan.Count -eq 0) {
    throw "No architectures remain to package."
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

Write-Host "Packaging $artifactBaseName $packageVersion ($Configuration)$(if ($Store) { ' [Microsoft Store]' } else { '' })" -ForegroundColor Cyan
Write-Host "  Identity:  $packageIdentityName ($manifestPublisher)"
Write-Host "  Output:    $OutputDir"
Write-Host "  WinAppSDK: $(if ($selfContainedRuntime) { 'Self-contained (--self-contained, no framework dependency)' } else { 'Framework-dependent (Microsoft.WindowsAppRuntime.2)' })"
Write-Host "  Signing:   $(if ($Store) { 'Unsigned (Microsoft Store signs after certification)' } elseif ($shouldSign) { "$resolvedCertPath ($certSubject, thumbprint $certThumbprint)" } else { 'Unsigned (default)' })"
if ($Store) {
    Write-Host "  Symbols:   $(if ($NoSymbols) { 'Omitted (-NoSymbols)' } else { 'Included (.appxsym inside .msixupload)' })"
}
if ($Timestamp) {
    Write-Host "  Timestamp: $Timestamp"
}
Write-Host ""

$results = [System.Collections.Generic.List[pscustomobject]]::new()

Push-Location $repoRoot
try {
    if ($Store) {
        $storeArches = @($buildPlan | Select-Object -ExpandProperty Arch)
        $storeUseAot = [bool]$buildPlan[0].UseAot
        $storeProfile = $buildPlan[0].Profile
        $storeProfileSuffix = if (-not $storeUseAot) { '_r2r' } else { '' }
        $isStoreBundle = ($storeArches.Count -ge 2)

        $innerExt = if ($isStoreBundle) { '.msixbundle' } else { '.msix' }
        $innerBase = "${artifactBaseName}_${packageVersion}_$($storeArches -join '_')${storeProfileSuffix}"
        $innerArtifactPath = Join-Path $OutputDir "${innerBase}_store${innerExt}"
        $uploadPath = Join-Path $OutputDir "${innerBase}_store.msixupload"

        foreach ($p in @($innerArtifactPath, $uploadPath)) {
            if (Test-Path -LiteralPath $p) {
                Remove-Item -LiteralPath $p -Force
            }
        }

        $storePkgArgs = [System.Collections.Generic.List[string]]::new()
        $storePkgArgs.Add('package')
        $storePkgArgs.Add($csprojPath)
        $storePkgArgs.Add('-c')
        $storePkgArgs.Add($Configuration)
        foreach ($sa in $storeArches) {
            $storePkgArgs.Add('--arch')
            $storePkgArgs.Add($sa)
        }
        $storePkgArgs.Add('--no-sign')
        $storePkgArgs.Add('--output')
        $storePkgArgs.Add($innerArtifactPath)
        if (-not $storeUseAot) {
            $storePkgArgs.Add('-p')
            $storePkgArgs.Add('BoomboxAot=false')
        }

        $innerKind = if ($isStoreBundle) { 'MSIX bundle' } else { 'MSIX package' }
        Write-Host "==> Building Store $innerKind ($($storeArches -join '+'), $storeProfile, $runtimeLabel, unsigned)..." -ForegroundColor Yellow
        Invoke-WinApp -Arguments $storePkgArgs.ToArray() -StepName "Store $innerKind ($($storeArches -join '+'))"

        if (-not (Test-Path -LiteralPath $innerArtifactPath)) {
            throw "Expected Store artifact was not created: $innerArtifactPath"
        }

        Test-StorePackageIntegrity -PackagePath $innerArtifactPath

        $innerInfo = Get-Item -LiteralPath $innerArtifactPath
        $results.Add([pscustomobject]@{
            Arch      = ($storeArches -join '+')
            Profile   = if ($isStoreBundle) { "$storeProfile Store bundle" } else { "$storeProfile Store package" }
            Runtime   = $runtimeLabel
            Signed    = 'Unsigned (Store-signed)'
            SizeMB    = [math]::Round($innerInfo.Length / 1MB, 2)
            SizeBytes = $innerInfo.Length
            Path      = $innerInfo.FullName
        })

        $tempSymDir = Join-Path ([System.IO.Path]::GetTempPath()) ("boombox-appxsym-" + [guid]::NewGuid().ToString('N'))
        $uploadEntries = [System.Collections.Generic.List[pscustomobject]]::new()
        $uploadEntries.Add([pscustomobject]@{
            Path      = $innerArtifactPath
            EntryName = "${innerBase}${innerExt}"
        })
        $symSummary = 'no symbols'

        try {
            if (-not $NoSymbols) {
                New-Item -ItemType Directory -Force -Path $tempSymDir | Out-Null
                $symCount = 0
                foreach ($sa in $storeArches) {
                    $pdbPath = Find-PublishPdb -RepoRoot $repoRoot -Configuration $Configuration -TargetFramework $targetFramework -AssemblyName $assemblyName -Arch $sa -UseAot $storeUseAot
                    if (-not $pdbPath) {
                        Write-Warning "Could not locate $assemblyName.pdb for $sa ($storeProfile); omitting $sa .appxsym from .msixupload."
                        continue
                    }
                    $symFileName = "${artifactBaseName}_${packageVersion}_${sa}${storeProfileSuffix}.appxsym"
                    $symPath = Join-Path $tempSymDir $symFileName
                    Write-Host "==> Packing symbols ($symFileName from $pdbPath)..." -ForegroundColor Yellow
                    New-AppxSymArchive -PdbPath $pdbPath -OutputPath $symPath
                    $uploadEntries.Add([pscustomobject]@{
                        Path      = $symPath
                        EntryName = $symFileName
                    })
                    $symCount++
                }
                $symSummary = if ($symCount -gt 0) { "+ $symCount .appxsym" } else { 'no symbols found' }
            }

            Write-Host "==> Assembling Store upload container $(Split-Path -Leaf $uploadPath) ($innerKind $symSummary)..." -ForegroundColor Yellow
            New-MsixUploadArchive -Entries $uploadEntries.ToArray() -OutputPath $uploadPath
        }
        finally {
            if (Test-Path -LiteralPath $tempSymDir) {
                Remove-Item -LiteralPath $tempSymDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        if (-not (Test-Path -LiteralPath $uploadPath)) {
            throw "Expected Store upload file was not created: $uploadPath"
        }

        $uploadInfo = Get-Item -LiteralPath $uploadPath
        $results.Add([pscustomobject]@{
            Arch      = ($storeArches -join '+')
            Profile   = "Store upload ($symSummary)"
            Runtime   = $runtimeLabel
            Signed    = 'Unsigned (Store-signed)'
            SizeMB    = [math]::Round($uploadInfo.Length / 1MB, 2)
            SizeBytes = $uploadInfo.Length
            Path      = $uploadInfo.FullName
        })
    }
    else {
    foreach ($item in $buildPlan) {
        if (Test-Path -LiteralPath $item.OutputPath) {
            Remove-Item -LiteralPath $item.OutputPath -Force
        }

        $pkgArgs = [System.Collections.Generic.List[string]]::new()
        $pkgArgs.Add('package')
        $pkgArgs.Add($csprojPath)
        $pkgArgs.Add('-c')
        $pkgArgs.Add($Configuration)
        $pkgArgs.Add('--arch')
        $pkgArgs.Add($item.Arch)
        $pkgArgs.Add('--no-sign')
        $pkgArgs.Add('--output')
        $pkgArgs.Add($item.OutputPath)

        if ($Configuration -ne 'Debug' -and -not $item.UseAot) {
            $pkgArgs.Add('-p')
            $pkgArgs.Add('BoomboxAot=false')
        }
        if ($selfContainedRuntime) {
            $pkgArgs.Add('--self-contained')
        }

        Write-Host "==> Building $($item.Arch) ($($item.Profile), $runtimeLabel)..." -ForegroundColor Yellow
        Invoke-WinApp -Arguments $pkgArgs.ToArray() -StepName "MSIX package ($($item.Arch) / $($item.Profile))"

        if (-not (Test-Path -LiteralPath $item.OutputPath)) {
            throw "Expected MSIX artifact was not created: $($item.OutputPath)"
        }

        $sigStatus = 'Unsigned'
        if ($shouldSign) {
            $signArgs = [System.Collections.Generic.List[string]]::new()
            $signArgs.Add('sign')
            $signArgs.Add($item.OutputPath)
            $signArgs.Add($resolvedCertPath)
            $signArgs.Add('--password')
            $signArgs.Add($effectiveCertPassword)
            if (-not [string]::IsNullOrWhiteSpace($Timestamp)) {
                $signArgs.Add('--timestamp')
                $signArgs.Add($Timestamp)
            }

            Write-Host "==> Signing $(Split-Path -Leaf $item.OutputPath)..." -ForegroundColor Yellow
            Invoke-WinApp -Arguments $signArgs.ToArray() -StepName "MSIX signing ($($item.Arch))"
            $sig = Verify-SignedArtifact -ArtifactPath $item.OutputPath -ExpectedThumbprint $certThumbprint
            $sigStatus = if ($sig.Status -eq 'Valid') { 'Signed (Trusted)' } else { "Signed ($($sig.Status))" }
        }

        $fileInfo = Get-Item -LiteralPath $item.OutputPath
        $results.Add([pscustomobject]@{
            Arch      = $item.Arch
            Profile   = $item.Profile
            Runtime   = $runtimeLabel
            Signed    = $sigStatus
            SizeMB    = [math]::Round($fileInfo.Length / 1MB, 2)
            SizeBytes = $fileInfo.Length
            Path      = $fileInfo.FullName
        })
    }

    if ($Bundle) {
        $distinctProfiles = @($buildPlan | Select-Object -ExpandProperty Profile -Unique)
        if ($buildPlan.Count -lt 2) {
            $note = "msixbundle skipped: fewer than 2 architectures were built ($($buildPlan.Arch -join ', '))."
            Write-Warning $note
            $skippedNotes.Add($note)
        }
        elseif ($distinctProfiles.Count -gt 1) {
            $note = "msixbundle skipped: architectures use mixed compilation profiles ($($distinctProfiles -join ', ')). Pass -NoAot to bundle ReadyToRun, or install MSVC ARM64 tools to bundle NativeAOT."
            Write-Warning $note
            $skippedNotes.Add($note)
        }
        else {
            $bundleArches = @($buildPlan | Select-Object -ExpandProperty Arch)
            $bundleProfile = $distinctProfiles[0]
            $bundleSuffix = if ($Configuration -eq 'Debug') { '_debug' } elseif ($bundleProfile -eq 'ReadyToRun') { '_r2r' } else { '' }
            $bundleFileName = "${artifactBaseName}_${packageVersion}_$($bundleArches -join '_')${bundleSuffix}${runtimeSuffix}.msixbundle"
            $bundlePath = Join-Path $OutputDir $bundleFileName

            if (Test-Path -LiteralPath $bundlePath) {
                Remove-Item -LiteralPath $bundlePath -Force
            }

            $bundleArgs = [System.Collections.Generic.List[string]]::new()
            $bundleArgs.Add('package')
            $bundleArgs.Add($csprojPath)
            $bundleArgs.Add('-c')
            $bundleArgs.Add($Configuration)
            foreach ($ba in $bundleArches) {
                $bundleArgs.Add('--arch')
                $bundleArgs.Add($ba)
            }
            $bundleArgs.Add('--no-sign')
            $bundleArgs.Add('--output')
            $bundleArgs.Add($bundlePath)

            if ($Configuration -ne 'Debug' -and $bundleProfile -eq 'ReadyToRun') {
                $bundleArgs.Add('-p')
                $bundleArgs.Add('BoomboxAot=false')
            }
            if ($selfContainedRuntime) {
                $bundleArgs.Add('--self-contained')
            }

            Write-Host "==> Building MSIX bundle ($($bundleArches -join '+'), $bundleProfile, $runtimeLabel)..." -ForegroundColor Yellow
            Invoke-WinApp -Arguments $bundleArgs.ToArray() -StepName "MSIX bundle ($($bundleArches -join '+'))"

            if (-not (Test-Path -LiteralPath $bundlePath)) {
                throw "Expected MSIX bundle artifact was not created: $bundlePath"
            }

            $sigStatus = 'Unsigned'
            if ($shouldSign) {
                $signArgs = [System.Collections.Generic.List[string]]::new()
                $signArgs.Add('sign')
                $signArgs.Add($bundlePath)
                $signArgs.Add($resolvedCertPath)
                $signArgs.Add('--password')
                $signArgs.Add($effectiveCertPassword)
                if (-not [string]::IsNullOrWhiteSpace($Timestamp)) {
                    $signArgs.Add('--timestamp')
                    $signArgs.Add($Timestamp)
                }

                Write-Host "==> Signing $(Split-Path -Leaf $bundlePath)..." -ForegroundColor Yellow
                Invoke-WinApp -Arguments $signArgs.ToArray() -StepName "MSIX bundle signing"
                $sig = Verify-SignedArtifact -ArtifactPath $bundlePath -ExpectedThumbprint $certThumbprint
                $sigStatus = if ($sig.Status -eq 'Valid') { 'Signed (Trusted)' } else { "Signed ($($sig.Status))" }
            }

            $bundleInfo = Get-Item -LiteralPath $bundlePath
            $results.Add([pscustomobject]@{
                Arch      = ($bundleArches -join '+')
                Profile   = "$bundleProfile bundle"
                Runtime   = $runtimeLabel
                Signed    = $sigStatus
                SizeMB    = [math]::Round($bundleInfo.Length / 1MB, 2)
                SizeBytes = $bundleInfo.Length
                Path      = $bundleInfo.FullName
            })
        }
    }
    }
}
finally {
    Pop-Location
}

Write-Host ""
Write-Host "Packaged artifacts:" -ForegroundColor Green
foreach ($r in $results) {
    Write-Host ("  [{0} | {1} | {2} | {3}] {4:N2} MB ({5:N0} bytes) -> {6}" -f $r.Arch, $r.Profile, $r.Runtime, $r.Signed, $r.SizeMB, $r.SizeBytes, $r.Path)
}

if ($skippedNotes.Count -gt 0) {
    Write-Host "Skipped:" -ForegroundColor Yellow
    foreach ($s in $skippedNotes) {
        Write-Host "  - $s"
    }
}
