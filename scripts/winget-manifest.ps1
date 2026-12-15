[CmdletBinding()]
param(
    [string]$Version = "",
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string]$Sha256,
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

if (-not $Version) {
    $csproj = Get-Content -LiteralPath (Join-Path $RepoRoot "JuiceBar.csproj") -Raw
    if ($csproj -match '<Version>\s*([^<\s]+)\s*</Version>') {
        $Version = $Matches[1]
    } else {
        throw "Could not read <Version> from JuiceBar.csproj"
    }
}

$ShaUpper = $Sha256.ToUpperInvariant()
$PackageId = "ExtraPotions.JuiceBar"
$Url = "https://github.com/ExtraPotions/Juice-Bar/releases/download/v$Version/JuiceBar.exe"
$ReleaseNotesUrl = "https://github.com/ExtraPotions/Juice-Bar/releases/tag/v$Version"
$Target = if ($OutDir) { $OutDir } else { Join-Path $RepoRoot "publish\winget\manifests\e\ExtraPotions\JuiceBar\$Version" }

New-Item -ItemType Directory -Path $Target -Force | Out-Null

$versionYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.1.9.0.schema.json

PackageIdentifier: $PackageId
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.9.0
"@

$localeYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.1.9.0.schema.json

PackageIdentifier: $PackageId
PackageVersion: $Version
PackageLocale: en-US
Publisher: ExtraPotions
PublisherUrl: https://github.com/ExtraPotions
PublisherSupportUrl: https://github.com/ExtraPotions/Juice-Bar/issues
Author: expDARE
PackageName: Juice Bar
PackageUrl: https://github.com/ExtraPotions/Juice-Bar
License: MIT
LicenseUrl: https://github.com/ExtraPotions/Juice-Bar/blob/main/LICENSE
ShortDescription: Live battery levels on the Windows 11 taskbar for Bluetooth, Keychron, Logitech, Sony, Xbox, and Fractal Scape devices.
Moniker: juicebar
Tags:
  - battery
  - bluetooth
  - taskbar
  - tray
  - windows-11
ReleaseNotesUrl: $ReleaseNotesUrl
ManifestType: defaultLocale
ManifestVersion: 1.9.0
"@

$installerYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.1.9.0.schema.json

PackageIdentifier: $PackageId
PackageVersion: $Version
InstallerType: portable
Commands:
  - juicebar
Installers:
  - Architecture: x64
    InstallerUrl: $Url
    InstallerSha256: $ShaUpper
ManifestType: installer
ManifestVersion: 1.9.0
"@

Set-Content -LiteralPath (Join-Path $Target "$PackageId.yaml") -Value $versionYaml -Encoding UTF8
Set-Content -LiteralPath (Join-Path $Target "$PackageId.locale.en-US.yaml") -Value $localeYaml -Encoding UTF8
Set-Content -LiteralPath (Join-Path $Target "$PackageId.installer.yaml") -Value $installerYaml -Encoding UTF8

Write-Host "Wrote Winget 1.9.0 manifests for $PackageId $Version to $Target"
