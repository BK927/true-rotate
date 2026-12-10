<#
.SYNOPSIS
  Launch test of a Store package on a clean Windows (Windows Sandbox).

.DESCRIPTION
  The dev machine has the .NET SDK and runtimes installed, so a package that silently
  depends on them still runs here. Windows Sandbox starts from a clean image, like a
  customer PC. This starts a sandbox, registers the package in it, launches the app,
  checks that it keeps running and reaches our own startup code, then opens Settings
  from the tray icon and uses "Copy diagnostics" (see sandbox\SmokeTest.ps1). The
  sandbox window appears while the test runs and is closed afterwards; all mouse
  input happens inside the sandbox, so the host can be used meanwhile.

  Requires the Windows Sandbox feature and its `wsb` CLI (Windows 11 24H2+).
  Exit code 0 = passed. Logs and a screenshot are kept in the printed work folder.

.EXAMPLE
  .\scripts\Test-InSandbox.ps1
  .\scripts\Test-InSandbox.ps1 -Language zh-Hans-CN
  .\scripts\Test-InSandbox.ps1 -Language ja-JP -Culture ja-JP
  .\scripts\Test-InSandbox.ps1 -Culture es-AR   # comma decimal separator
#>
param(
    # Defaults to AppPackages\TrueRotate_<manifest version>_x64.msixupload.
    [string]$Path,
    [string]$Language,
    # Regional format (numbers, dates), e.g. es-AR; -Language only changes the UI language.
    [string]$Culture,
    # Install and run this older package first, then update to -Path, like a Store
    # update does (the app's install folder changes between versions).
    [string]$UpgradeFrom,
    # Bind this tray icon GUID to another exe first (see sandbox\SmokeTest.ps1). The app's
    # own icon GUID is {9C2A2387-C8AA-F9DF-AACF-24B2B319E75A} (H.NotifyIcon, name "TrueRotate").
    [string]$ClaimIconGuid,
    # Start the app with Explorer (taskbar) stopped and bring it back after N seconds.
    [int]$NoTaskbarSec = 0,
    # Launch the app a second time; the running instance must open Settings.
    [switch]$SecondLaunch,
    [int]$AliveSec = 20,
    [int]$TimeoutSec = 600,
    # Only check that the app starts; skip opening Settings.
    [switch]$NoSettings,
    # Leave the sandbox running afterwards for manual poking (e.g. open Settings).
    [switch]$KeepOpen
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repo = Split-Path $PSScriptRoot -Parent
if (-not $Path) {
    [xml]$m = Get-Content (Join-Path $repo 'Package.appxmanifest') -Raw
    $Path = Join-Path $repo "AppPackages\TrueRotate_$($m.Package.Identity.Version)_x64.msixupload"
}
$Path = (Resolve-Path $Path).Path
if (-not (Get-Command wsb -ErrorAction SilentlyContinue)) { throw 'wsb (Windows Sandbox CLI) not found.' }

$work = Join-Path $env:TEMP ("TrueRotateSandbox\" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$inDir  = New-Item -ItemType Directory -Force (Join-Path $work 'in')
$outDir = New-Item -ItemType Directory -Force (Join-Path $work 'out')

# Hand the sandbox the bare .msix (unwrap a .msixupload) plus the in-sandbox script.
function Copy-Msix([string]$from, [string]$toDir) {
    if ($from -like '*.msixupload') {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($from)
        try {
            $entry = $zip.Entries | Where-Object { $_.FullName -like '*.msix' } | Select-Object -First 1
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $toDir $entry.Name))
        } finally { $zip.Dispose() }
    } else {
        Copy-Item $from $toDir
    }
}
Copy-Msix $Path $inDir
if ($UpgradeFrom) {
    $UpgradeFrom = (Resolve-Path $UpgradeFrom).Path
    Copy-Msix $UpgradeFrom (New-Item -ItemType Directory -Force (Join-Path $inDir 'old'))
    Write-Host "Upgrading from $UpgradeFrom"
}
$smoke = Join-Path $PSScriptRoot 'sandbox\SmokeTest.ps1'
# A syntax error there would only show up as a 10-minute timeout; catch it here.
$parseErrors = $null
[System.Management.Automation.Language.Parser]::ParseFile($smoke, [ref]$null, [ref]$parseErrors) | Out-Null
if ($parseErrors) { throw "SmokeTest.ps1 does not parse: $($parseErrors[0].Message) (line $($parseErrors[0].Extent.StartLineNumber))" }
Copy-Item $smoke $inDir

$config = "<Configuration><Networking>Disable</Networking><MappedFolders>" +
    "<MappedFolder><HostFolder>$inDir</HostFolder><SandboxFolder>C:\trs\in</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>" +
    "<MappedFolder><HostFolder>$outDir</HostFolder><SandboxFolder>C:\trs\out</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>" +
    "</MappedFolders></Configuration>"

Write-Host "Testing $Path"
Write-Host "Work folder: $work"
Write-Host 'Starting Windows Sandbox...'
# Only one sandbox can run at a time; right after a previous run it may still be
# shutting down (CO_E_APPSINGLEUSE), so retry for a while.
for ($attempt = 1; $attempt -le 12; $attempt++) {
    $startOut = (wsb start --config $config --raw 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Seconds 10
}
if ($LASTEXITCODE -ne 0) { throw "wsb start failed: $startOut" }
$id = try { ($startOut | ConvertFrom-Json).Id } catch { $null }
if (-not $id -and $startOut -match '[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}') { $id = $Matches[0] }
if (-not $id) { throw "Could not read the sandbox id from: $startOut" }

try {
    # `wsb start` is headless; connecting opens the window and signs the user in.
    # The app must run in that user session, not as SYSTEM.
    # Start-Process, not a pipeline: the client window inherits our stdout and would
    # keep the pipe (and this script) open until the window closes.
    Start-Process wsb -ArgumentList 'connect', '--id', $id -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(180)
    do {
        Start-Sleep -Seconds 3
        wsb exec --id $id -r ExistingLogin -c 'cmd.exe /c exit 0' *> $null
    } until ($LASTEXITCODE -eq 0 -or (Get-Date) -gt $deadline)
    if ($LASTEXITCODE -ne 0) { throw 'Sandbox user session did not come up.' }

    # Loose-file package registration needs developer mode.
    wsb exec --id $id -r System -c 'reg.exe add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock /v AllowDevelopmentWithoutDevLicense /t REG_DWORD /d 1 /f' | Out-Null

    $cmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\trs\in\SmokeTest.ps1 -AliveSec $AliveSec"
    if ($Language) { $cmd += " -Language $Language" }
    if ($Culture) { $cmd += " -Culture $Culture" }
    if ($ClaimIconGuid) { $cmd += " -ClaimIconGuid $ClaimIconGuid" }
    if ($NoTaskbarSec -gt 0) { $cmd += " -NoTaskbarSec $NoTaskbarSec" }
    if ($SecondLaunch) { $cmd += ' -SecondLaunch' }
    if ($NoSettings) { $cmd += ' -NoSettings' }
    Write-Host 'Installing and launching the app in the sandbox...'
    wsb exec --id $id -r ExistingLogin -c $cmd | Out-Null

    $resultFile = Join-Path $outDir 'result.json'
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while (-not (Test-Path $resultFile) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }
    if (-not (Test-Path $resultFile)) { throw "No result from the sandbox within $TimeoutSec s." }
    Start-Sleep -Seconds 1   # let the writer finish
    $result = Get-Content $resultFile -Raw | ConvertFrom-Json
}
finally {
    if ($KeepOpen) { Write-Host "Sandbox left running (id $id). Close its window when done." }
    else { wsb stop --id $id | Out-Null }
}

$result | Format-List | Out-String | Write-Host
if ($result.passed) { Write-Host 'Sandbox launch test PASSED.' -ForegroundColor Green; exit 0 }
Write-Host "Sandbox launch test FAILED at '$($result.stage)': $($result.message)" -ForegroundColor Red
Write-Host "See $outDir (screen.png, events.txt, truerotate.log, smoke-transcript.log)."
exit 1
