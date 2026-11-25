# Builds the AudioBalance installer: publish a release build, then wrap it in an MSI.
#
#   powershell -ExecutionPolicy Bypass -File installer\build.ps1
#
# Needs the .NET 8 SDK and the WiX tool (one-off: dotnet tool install --global wix --version 5.0.2).
# The result is installer\out\AudioBalance-<version>.msi.
#
# SELF-CONTAINED. The publish step includes the .NET runtime, so the installer works on a
# machine that has never had .NET on it. That makes it large (the runtime is most of the
# size) and means it needs nothing else to be installed first, which is the right way
# round for something meant to be handed to another person.

param(
    # See the BuildSalt comment in AudioBalance.App.csproj. Leave empty normally.
    [string]$Salt = '',
    # Publish only, without building the installer - to try the result before packaging it.
    [switch]$PublishOnly
)

$ErrorActionPreference = 'Stop'
$root    = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\AudioBalance.App\AudioBalance.App.csproj'
$publish = Join-Path $root 'publish'
$out     = Join-Path $PSScriptRoot 'out'

# One source of truth for the version: Directory.Build.props, which every project reads.
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> found in Directory.Build.props.' }

Write-Host "Publishing AudioBalance $version..."
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish --nologo -v quiet "-p:BuildSalt=$Salt"
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

# Debug symbols are for development; the script is how boost and levelling get set up.
Get-ChildItem $publish -Filter *.pdb -Recurse | Remove-Item -Force
Copy-Item (Join-Path $PSScriptRoot 'Setup-BoostAndLevelling.ps1') $publish

if ($PublishOnly) { "Published to $publish"; return }

$wix = Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe'
if (-not (Test-Path $wix)) { throw 'WiX is not installed. Run: dotnet tool install --global wix --version 5.0.2' }

New-Item -ItemType Directory -Force -Path $out | Out-Null
$msi = Join-Path $out "AudioBalance-$version.msi"

Write-Host 'Building the installer...'
& $wix build (Join-Path $PSScriptRoot 'AudioBalance.wxs') -arch x64 `
    -d "Version=$version" -d "PublishDir=$publish" -o $msi
if ($LASTEXITCODE -ne 0) { throw 'WiX build failed.' }

$files = Get-ChildItem $publish -Recurse -File
"{0}  ({1:N1} MB, {2} files, {3:N1} MB installed)" -f $msi, ((Get-Item $msi).Length / 1MB), $files.Count, (($files | Measure-Object Length -Sum).Sum / 1MB)
