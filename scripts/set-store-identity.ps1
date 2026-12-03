#Requires -Version 7.0
<#
.SYNOPSIS
    Updates Package.appxmanifest with the real Microsoft Store identity values from Partner Center.

.DESCRIPTION
    After reserving the app name in Microsoft Partner Center, copy the exact case-sensitive values from
    Product management -> Product identity and pass them to this script. It updates Package.appxmanifest
    in place while preserving comments, whitespace, and UTF-8 encoding.

    Store package version rules:
      - Must be 4 numeric parts (Major.Minor.Build.Revision) with each part 0..65535
      - Major must be >= 1
      - Revision (4th part) must be 0 (reserved by the Microsoft Store)

.PARAMETER IdentityName
    Exact value of Package/Identity/Name from Partner Center (Product identity).

.PARAMETER IdentityPublisher
    Exact value of Package/Identity/Publisher from Partner Center (for example, CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX).

.PARAMETER PublisherDisplayName
    Exact value of Package/Properties/PublisherDisplayName from Partner Center.

.PARAMETER DisplayName
    Optional reserved app display name. When specified, updates Properties/DisplayName,
    uap:VisualElements/@DisplayName, and desktop:StartupTask/@DisplayName.

.PARAMETER Version
    Optional 4-part Store version (Major.Minor.Build.0). Revision must be 0.

.PARAMETER ManifestPath
    Optional path to Package.appxmanifest (default: <repo>\Package.appxmanifest).

.EXAMPLE
    pwsh -File scripts/set-store-identity.ps1 `
      -IdentityName "12345YourPublisher.boombox" `
      -IdentityPublisher "CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX" `
      -PublisherDisplayName "Your Publisher Name" `
      -DisplayName "boombox" `
      -Version "1.0.0.0" -WhatIf
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$IdentityName,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$IdentityPublisher,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$PublisherDisplayName,

    [string]$DisplayName = '',

    [string]$Version = '',

    [string]$ManifestPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
    $ManifestPath = Join-Path $repoRoot 'Package.appxmanifest'
}

if (-not (Test-Path -LiteralPath $ManifestPath)) {
    throw "Manifest file not found: $ManifestPath"
}

$trimmedName = $IdentityName.Trim()
$trimmedPublisher = $IdentityPublisher.Trim()
$trimmedPublisherDisplay = $PublisherDisplayName.Trim()

if ($trimmedName -ne $IdentityName) {
    throw "IdentityName must not contain leading or trailing whitespace."
}
if ($trimmedPublisher -ne $IdentityPublisher) {
    throw "IdentityPublisher must not contain leading or trailing whitespace."
}
if ($trimmedPublisherDisplay -ne $PublisherDisplayName) {
    throw "PublisherDisplayName must not contain leading or trailing whitespace."
}
if ($trimmedPublisher -notmatch '^CN=.+') {
    throw "IdentityPublisher must be a valid distinguished name starting with 'CN=' (exact value from Partner Center)."
}

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    if ($Version -notmatch '^(?<major>\d+)\.(?<minor>\d+)\.(?<build>\d+)\.(?<rev>\d+)$') {
        throw "Version '$Version' must be a 4-part version number (Major.Minor.Build.0)."
    }
    $major = [int]$Matches.major
    $minor = [int]$Matches.minor
    $build = [int]$Matches.build
    $rev = [int]$Matches.rev
    if ($major -lt 1 -or $major -gt 65535 -or $minor -gt 65535 -or $build -gt 65535) {
        throw "Version '$Version' is out of range (Major must be 1..65535; Minor/Build must be 0..65535)."
    }
    if ($rev -ne 0) {
        throw "Version '$Version' has a non-zero revision ($rev). Microsoft Store requires the 4th segment to be 0."
    }
}

if (-not [string]::IsNullOrEmpty($DisplayName) -and $DisplayName.Trim() -ne $DisplayName) {
    throw "DisplayName must not contain leading or trailing whitespace."
}

Add-Type -AssemblyName System.Xml.Linq

$rawBytes = [System.IO.File]::ReadAllBytes($ManifestPath)
$hasUtf8Bom = ($rawBytes.Length -ge 3 -and $rawBytes[0] -eq 0xEF -and $rawBytes[1] -eq 0xBB -and $rawBytes[2] -eq 0xBF)
$encoding = [System.Text.UTF8Encoding]::new($hasUtf8Bom)
$originalText = $encoding.GetString($rawBytes).TrimStart([char]0xFEFF)
$newline = if ($originalText.Contains("`r`n")) { "`r`n" } else { "`n" }

$doc = [System.Xml.Linq.XDocument]::Parse($originalText, [System.Xml.Linq.LoadOptions]::PreserveWhitespace)
$root = $doc.Root
if (-not $root) {
    throw "Invalid XML in $ManifestPath"
}

$nsDefault = $root.GetDefaultNamespace()
$nsUap = [System.Xml.Linq.XNamespace]'http://schemas.microsoft.com/appx/manifest/uap/windows10'
$nsDesktop = [System.Xml.Linq.XNamespace]'http://schemas.microsoft.com/appx/manifest/desktop/windows10'

$identityEl = $root.Element($nsDefault + 'Identity')
$propertiesEl = $root.Element($nsDefault + 'Properties')
if (-not $identityEl -or -not $propertiesEl) {
    throw "Package.appxmanifest is missing <Identity> or <Properties>."
}

$changes = [System.Collections.Generic.List[string]]::new()

function Update-Attr([System.Xml.Linq.XElement]$Element, [string]$AttrName, [string]$NewValue, [string]$Label) {
    $attr = $Element.Attribute($AttrName)
    if (-not $attr) {
        throw "Attribute '$AttrName' not found on <$($Element.Name.LocalName)>."
    }
    if ($attr.Value -ne $NewValue) {
        $changes.Add("${Label}: '$($attr.Value)' -> '$NewValue'")
        $attr.Value = $NewValue
    }
}

function Update-ElementText([System.Xml.Linq.XElement]$Parent, [System.Xml.Linq.XName]$ChildName, [string]$NewValue, [string]$Label) {
    $el = $Parent.Element($ChildName)
    if (-not $el) {
        throw "Element '<$($ChildName.LocalName)>' not found under <$($Parent.Name.LocalName)>."
    }
    if ($el.Value -ne $NewValue) {
        $changes.Add("${Label}: '$($el.Value)' -> '$NewValue'")
        $el.Value = $NewValue
    }
}

Update-Attr -Element $identityEl -AttrName 'Name' -NewValue $trimmedName -Label 'Identity.Name'
Update-Attr -Element $identityEl -AttrName 'Publisher' -NewValue $trimmedPublisher -Label 'Identity.Publisher'
Update-ElementText -Parent $propertiesEl -ChildName ($nsDefault + 'PublisherDisplayName') -NewValue $trimmedPublisherDisplay -Label 'Properties.PublisherDisplayName'

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    Update-Attr -Element $identityEl -AttrName 'Version' -NewValue $Version -Label 'Identity.Version'
}

if (-not [string]::IsNullOrEmpty($DisplayName)) {
    Update-ElementText -Parent $propertiesEl -ChildName ($nsDefault + 'DisplayName') -NewValue $DisplayName -Label 'Properties.DisplayName'

    $appsEl = $root.Element($nsDefault + 'Applications')
    if ($appsEl) {
        foreach ($appEl in $appsEl.Elements($nsDefault + 'Application')) {
            $visualEl = $appEl.Element($nsUap + 'VisualElements')
            if ($visualEl) {
                Update-Attr -Element $visualEl -AttrName 'DisplayName' -NewValue $DisplayName -Label 'VisualElements.DisplayName'
            }
            $extContainer = $appEl.Element($nsDefault + 'Extensions')
            if ($extContainer) {
                foreach ($ext in $extContainer.Elements($nsDesktop + 'Extension')) {
                    $startupTask = $ext.Element($nsDesktop + 'StartupTask')
                    if ($startupTask) {
                        Update-Attr -Element $startupTask -AttrName 'DisplayName' -NewValue $DisplayName -Label 'StartupTask.DisplayName'
                    }
                }
            }
        }
    }
}

if ($changes.Count -eq 0) {
    Write-Host "No changes needed in $ManifestPath." -ForegroundColor Green
    exit 0
}

$declLine = if ($doc.Declaration) { $doc.Declaration.ToString() } else { '<?xml version="1.0" encoding="utf-8"?>' }
$bodyText = $doc.ToString([System.Xml.Linq.SaveOptions]::DisableFormatting) -replace '^(\r?\n)+', ''
$serialized = $declLine + $newline + $newline + $bodyText
# Normalize line endings to match the original file.
$serialized = ($serialized -replace "`r`n|`n", $newline)

if ($PSCmdlet.ShouldProcess($ManifestPath, "Update Store identity ($($changes -join '; '))")) {
    [System.IO.File]::WriteAllText($ManifestPath, $serialized, $encoding)
    Write-Host "Updated ${ManifestPath}:" -ForegroundColor Green
    foreach ($c in $changes) {
        Write-Host "  - $c"
    }
    Write-Host ""
    Write-Host "Next step: build the unsigned Microsoft Store upload package:" -ForegroundColor Cyan
    Write-Host "  pwsh -File scripts/package.ps1 -Store"
}
