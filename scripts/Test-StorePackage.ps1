<#
.SYNOPSIS
  Static checks on a built Store package (.msixupload or .msix) before submission.

.DESCRIPTION
  Catches packaging mistakes that never show up on a dev machine, because the dev
  machine has the SDKs and runtimes installed. In particular: 1.0.0-1.0.2 shipped
  framework-dependent on .NET 10, so the app failed to launch on any PC without
  that runtime ("You must install or update .NET").

  Exit code 0 = all checks passed, 1 = at least one check failed.

.EXAMPLE
  .\scripts\Test-StorePackage.ps1
  .\scripts\Test-StorePackage.ps1 -Path AppPackages\TrueRotate_1.0.3.0_x64.msixupload
#>
param(
    # Defaults to AppPackages\TrueRotate_<manifest version>_x64.msixupload.
    [string]$Path
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$repo = Split-Path $PSScriptRoot -Parent
[xml]$srcManifest = Get-Content (Join-Path $repo 'Package.appxmanifest') -Raw
$srcIdentity = $srcManifest.Package.Identity
if (-not $Path) {
    $Path = Join-Path $repo "AppPackages\TrueRotate_$($srcIdentity.Version)_x64.msixupload"
}
$Path = (Resolve-Path $Path).Path

$failures = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { Write-Host "  PASS  $name" -ForegroundColor Green }
    else     { Write-Host "  FAIL  $name  $detail" -ForegroundColor Red; $script:failures++ }
}

function Read-Entry([System.IO.Compression.ZipArchive]$zip, [string]$name) {
    $e = $zip.GetEntry($name)
    if (-not $e) { return $null }
    $r = New-Object System.IO.StreamReader($e.Open())
    try { return $r.ReadToEnd() } finally { $r.Dispose() }
}

Write-Host "Checking $Path"

# A .msixupload wraps the .msix (plus symbols); open the inner package.
$outer = [System.IO.Compression.ZipFile]::OpenRead($Path)
$buffer = $null
try {
    if ($Path -like '*.msixupload') {
        $inner = @($outer.Entries | Where-Object { $_.FullName -like '*.msix' })
        Check 'msixupload contains exactly one .msix' ($inner.Count -eq 1) "found $($inner.Count)"
        if ($inner.Count -ne 1) { exit 1 }
        $buffer = New-Object System.IO.MemoryStream
        $s = $inner[0].Open(); try { $s.CopyTo($buffer) } finally { $s.Dispose() }
        $buffer.Position = 0
        $pkg = New-Object System.IO.Compression.ZipArchive($buffer, [System.IO.Compression.ZipArchiveMode]::Read)
    } else {
        $pkg = $outer
    }

    $files = @{}
    foreach ($e in $pkg.Entries) { $files[[Uri]::UnescapeDataString($e.FullName)] = $true }

    # Identity must match the source manifest and the name reserved in Partner Center.
    [xml]$manifest = Read-Entry $pkg 'AppxManifest.xml'
    $id = $manifest.Package.Identity
    Check 'Identity name is BK927.TrueRotate' ($id.Name -eq 'BK927.TrueRotate') "got '$($id.Name)'"
    Check 'Identity publisher matches Package.appxmanifest' ($id.Publisher -eq $srcIdentity.Publisher) "got '$($id.Publisher)'"
    Check "Version matches Package.appxmanifest ($($srcIdentity.Version))" ($id.Version -eq $srcIdentity.Version) "got '$($id.Version)'"

    foreach ($f in 'TrueRotate.exe', 'TrueRotate.dll', 'resources.pri') {
        Check "contains $f" $files.ContainsKey($f)
    }

    # A stale resources.pri ships old XAML and strings next to new code: Settings then fails
    # with "XAML parsing failed" (happened while building 1.0.4.0). Every string key in the
    # source must be in the packaged index; MRT stores the key names as ASCII.
    $priEntry = $pkg.GetEntry('resources.pri')
    if ($priEntry) {
        $ms = New-Object System.IO.MemoryStream
        $s = $priEntry.Open(); try { $s.CopyTo($ms) } finally { $s.Dispose() }
        $priText = [System.Text.Encoding]::GetEncoding(28591).GetString($ms.ToArray())
        [xml]$resw = Get-Content (Join-Path $repo 'Strings\en-US\Resources.resw') -Raw -Encoding UTF8
        $missing = @($resw.root.data | ForEach-Object { $_.name.Split('.')[0] } | Sort-Object -Unique |
            Where-Object { -not $priText.Contains($_) })
        Check 'resources.pri has every string key (not stale)' ($missing.Count -eq 0) "missing: $($missing -join ', ')"
    }

    # The Store cannot install the .NET runtime for us: it must be inside the package.
    foreach ($f in 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll') {
        Check ".NET runtime bundled: $f" $files.ContainsKey($f)
    }
    $rc = Read-Entry $pkg 'TrueRotate.runtimeconfig.json'
    Check 'runtimeconfig.json present' ($null -ne $rc)
    if ($rc) {
        $opts = ($rc | ConvertFrom-Json).runtimeOptions
        $needs = @($opts.framework) + @($opts.frameworks) | Where-Object { $_ } | ForEach-Object { "$($_.name) $($_.version)" }
        Check 'runtimeconfig is self-contained (no shared framework required)' (-not $needs) "requires: $($needs -join ', ')"
    }

    # Windows App SDK is also bundled (WindowsAppSDKSelfContained).
    foreach ($f in 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.UI.Xaml.dll') {
        Check "Windows App SDK bundled: $f" $files.ContainsKey($f)
    }

    # Regression guard: this toolkit's XAML crashed Settings on a clean machine (cert failure, 1.0.0).
    $toolkit = @($files.Keys | Where-Object { $_ -like 'CommunityToolkit*' })
    Check 'no CommunityToolkit assemblies' ($toolkit.Count -eq 0) ($toolkit -join ', ')

    $deps = @($manifest.Package.Dependencies.PackageDependency | Where-Object { $_ } | ForEach-Object { $_.Name })
    Write-Host "  INFO  package dependencies: $(if ($deps) { $deps -join ', ' } else { 'none' })"
    Write-Host ("  INFO  package size: {0:N1} MB" -f ((Get-Item $Path).Length / 1MB))
}
finally {
    if ($pkg -and $pkg -ne $outer) { $pkg.Dispose() }
    if ($buffer) { $buffer.Dispose() }
    $outer.Dispose()
}

if ($failures) { Write-Host "$failures check(s) failed." -ForegroundColor Red; exit 1 }
Write-Host 'All package checks passed.' -ForegroundColor Green
exit 0
