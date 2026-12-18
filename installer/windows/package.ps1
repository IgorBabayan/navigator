# Packages a published Windows build into the portable ZIP and the Inno Setup installer.
# Usage: ./installer/windows/package.ps1 -Version 1.2.3 -Rid win-x64 -PublishDir publish/win-x64 -OutputDir dist
#        ./installer/windows/package.ps1 -Version 1.2.3 -Rid win-x64 -PublishDir publish/win-x64-aot -OutputDir dist -Variant aot
# -Variant aot packages the native (Native AOT) build: the files are named Navigator-<version>-<rid>-aot-setup.exe /
# -aot-portable.zip, which is how the updater and the release tool tell them apart.
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'win-arm64')] [string] $Rid,
    [Parameter(Mandatory)] [string] $PublishDir,
    [Parameter(Mandatory)] [string] $OutputDir,
    [string] $Variant = ''
)
$ErrorActionPreference = 'Stop'
if ($Variant -notin @('', 'aot')) { throw "Unknown package variant '$Variant' (expected nothing or 'aot')" }
$arch = $Rid.Substring(4)
$suffix = if ($Variant) { "-$Variant" } else { '' }
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$publish = (Resolve-Path $PublishDir).Path
$output = (Resolve-Path $OutputDir).Path

if (-not (Test-Path (Join-Path $publish 'Navigator.exe'))) { throw "Navigator.exe missing in $publish" }

# Portable ZIP: the marker tells the updater this copy may replace itself in place.
$staging = Join-Path ([IO.Path]::GetTempPath()) "navigator-portable-$Rid$suffix"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
Copy-Item $publish $staging -Recurse
New-Item -ItemType File -Path (Join-Path $staging '.navigator-portable') | Out-Null
$zip = Join-Path $output "Navigator-$Version-$Rid$suffix-portable.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zip -CompressionLevel Optimal

# Installer
if (-not (Get-Command ISCC.exe -ErrorAction SilentlyContinue)) {
    choco install innosetup --no-progress -y | Out-Null
    $env:Path += ";${env:ProgramFiles(x86)}\Inno Setup 6"
}
$defines = @("/DAppVersion=$Version", "/DPublishDir=$publish", "/DOutputDir=$output", "/DArch=$arch")
if ($Variant) { $defines += "/DVariant=$Variant" }
& ISCC.exe @defines (Join-Path $PSScriptRoot 'Navigator.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)" }

Get-ChildItem $output | Format-Table Name, Length
