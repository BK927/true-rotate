<#
.SYNOPSIS
  Builds the Store upload package (AppPackages\TrueRotate_<version>_x64.msixupload)
  and runs the static package checks on it.

.DESCRIPTION
  Must use Visual Studio's MSBuild: `dotnet build` fails the MSIX packaging task
  (cannot load System.Security.Permissions). The version comes from
  Package.appxmanifest (Identity/@Version) - bump it there only.

  Next step before submitting: .\scripts\Test-InSandbox.ps1
#>
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $vswhere -latest -prerelease -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'Visual Studio MSBuild not found (vswhere).' }

# The StoreUpload layout (bin\...\Upload) is not refreshed incrementally: its
# resources.pri stayed from an earlier build and shipped old XAML with new code.
Get-ChildItem (Join-Path $repo 'bin\x64\Release') -Directory -Recurse -Filter Upload -ErrorAction SilentlyContinue |
    Remove-Item -Recurse -Force

& $msbuild (Join-Path $repo 'TrueRotate.csproj') -nologo -v:minimal -restore `
    -p:Configuration=Release -p:Platform=x64 -p:TrPackaged=true `
    -p:GenerateAppxPackageOnBuild=true -p:AppxPackageDir=AppPackages\ `
    -p:UapAppxPackageBuildMode=StoreUpload -p:AppxBundle=Never -p:AppxPackageSigningEnabled=false
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed ($LASTEXITCODE)." }

& (Join-Path $PSScriptRoot 'Test-StorePackage.ps1')
exit $LASTEXITCODE
