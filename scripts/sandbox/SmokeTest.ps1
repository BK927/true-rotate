<#
  Runs INSIDE Windows Sandbox (started by ..\Test-InSandbox.ps1); do not run on the host.

  Sandbox is a clean Windows with no .NET, VC++ or Windows App SDK runtimes installed,
  so it stands in for a customer PC. Registers the package, launches it the way the
  Start menu does, and checks it is still running and got as far as our own code.
  Then opens Settings from the tray icon (the path that failed certification once),
  checks the "Report by email" button is there, presses "Copy diagnostics" (with the
  user folder planted in the log, which the report must show as %USERPROFILE%),
  closes Settings and checks the app keeps running.
  Mouse input is injected inside the sandbox only. Writes result.json (+ logs and
  screenshots) to C:\trs\out.
#>
param(
    [int]$AliveSec = 20,
    [string]$Language,   # e.g. zh-Hans-CN: puts this first in the user's language list
    [string]$Culture,    # e.g. es-AR: the user's regional format (decimal comma etc.)
    [switch]$NoSettings  # skip the Settings window check
)

$ErrorActionPreference = 'Stop'
$in  = 'C:\trs\in'
$out = 'C:\trs\out'
$result = [ordered]@{ passed = $false; stage = 'start'; message = ''; os = [Environment]::OSVersion.VersionString }
$started = Get-Date
Start-Transcript (Join-Path $out 'smoke-transcript.log') | Out-Null

# Physical-pixel coordinates, so UI Automation rects and SetCursorPos agree.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TrInput {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    public static void DoubleClick(int x, int y) {
        SetCursorPos(x, y);
        for (int i = 0; i < 2; i++) { mouse_event(0x02, 0, 0, 0, UIntPtr.Zero); mouse_event(0x04, 0, 0, 0, UIntPtr.Zero); }
    }
}
'@
[TrInput]::SetProcessDPIAware() | Out-Null

function Save-Screenshot([string]$name = 'screen.png') {
    try {
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Left, $b.Top, 0, 0, $bmp.Size)
        $bmp.Save((Join-Path $out $name))
        $g.Dispose(); $bmp.Dispose()
    } catch { Write-Host "screenshot failed: $_" }
}

# Polls $probe (a scriptblock) until it returns something, or gives up after $sec.
function Wait-For([scriptblock]$probe, [int]$sec) {
    $deadline = (Get-Date).AddSeconds($sec)
    do {
        $r = & $probe
        if ($r) { return $r }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    return $null
}

function Test-Settings([System.Diagnostics.Process]$proc) {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $AE    = [System.Windows.Automation.AutomationElement]
    $Scope = [System.Windows.Automation.TreeScope]
    $root  = $AE::RootElement
    function Cond($prop, $value) { New-Object System.Windows.Automation.PropertyCondition($prop, $value) }

    # New tray icons start in the hidden overflow; promote ours onto the taskbar.
    $key = Wait-For {
        Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings' -ErrorAction SilentlyContinue |
            Where-Object { (Get-ItemProperty $_.PSPath).ExecutablePath -like '*\TrueRotate.exe' } |
            Select-Object -First 1
    } 15
    if (-not $key) { throw 'Tray icon never registered with the shell.' }
    Set-ItemProperty $key.PSPath -Name IsPromoted -Value 1 -Type DWord

    $taskbar = $root.FindFirst($Scope::Children, (Cond $AE::ClassNameProperty 'Shell_TrayWnd'))
    $icon = Wait-For {
        $taskbar.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.AndCondition(
            (Cond $AE::AutomationIdProperty 'NotifyItemIcon'), (Cond $AE::NameProperty 'TrueRotate'))))
    } 15
    if (-not $icon) { throw 'TrueRotate tray icon not found on the taskbar.' }

    $r = $icon.Current.BoundingRectangle
    [TrInput]::DoubleClick([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))

    $window = Wait-For {
        $root.FindFirst($Scope::Children, (New-Object System.Windows.Automation.AndCondition(
            (Cond $AE::ProcessIdProperty $proc.Id), (Cond $AE::ClassNameProperty 'WinUIDesktopWin32WindowClass'))))
    } 20
    $result.settingsOpened = [bool]$window
    if (-not $window) { throw 'Settings window did not open after double-clicking the tray icon.' }
    Start-Sleep -Seconds 2
    Save-Screenshot 'screen-settings.png'

    $copy = Wait-For { $window.FindFirst($Scope::Descendants, (Cond $AE::AutomationIdProperty 'BtnCopyDiag')) } 10
    if (-not $copy) { throw 'Copy diagnostics button not found.' }
    # Not invoked: it would open the sandbox's mail handler. Its presence is enough here.
    $result.emailButton = [bool]$window.FindFirst($Scope::Descendants, (Cond $AE::AutomationIdProperty 'BtnEmailReport'))

    # Plant the user folder in the log so we can see the report hide it.
    $appLog = Get-ChildItem "$env:LOCALAPPDATA\Packages\$pfn" -Recurse -Filter truerotate.log -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($appLog) { Add-Content $appLog.FullName "smoke-test path probe: $env:USERPROFILE\AppData\probe.txt" }

    $copy.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $report = Wait-For { $t = Get-Clipboard -Raw; if ($t -match 'TrueRotate diagnostics') { $t } } 10
    $result.diagnosticsCopied = [bool]$report
    if ($report) { Set-Content (Join-Path $out 'diagnostics.txt') $report -Encoding UTF8 }
    $result.profileRedacted = [bool]$appLog -and [bool]$report -and
        $report.Contains('%USERPROFILE%\AppData\probe.txt') -and
        ($report.IndexOf($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase) -lt 0)

    # Closing Settings must not end the app (it once did: WinUI's default shutdown mode).
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Start-Sleep -Seconds 3
    $result.aliveAfterSettingsClosed = -not $proc.HasExited
}

try {
    $result.dotnetRuntimeOnMachine = Test-Path "$env:ProgramFiles\dotnet\shared\Microsoft.NETCore.App"

    # Optional update scenario: run an older version first from another folder, the way
    # a Store update leaves the previous version's install path behind.
    $oldMsix = Get-ChildItem (Join-Path $in 'old') -Filter *.msix -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($oldMsix) {
        $result.stage = 'previous-version'
        $oldDir = 'C:\trs\pkg-old'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($oldMsix.FullName, $oldDir)
        Add-AppxPackage -Register (Join-Path $oldDir 'AppxManifest.xml')
        $oldPkg = Get-AppxPackage -Name 'BK927.TrueRotate'
        $result.previousVersion = $oldPkg.Version
        Start-Process "shell:AppsFolder\$($oldPkg.PackageFamilyName)!TrueRotate"
        Start-Sleep -Seconds 10   # long enough to put its tray icon up
        $result.previousAlive = [bool](Get-Process -Name TrueRotate -ErrorAction SilentlyContinue)
        # The Store closes the running app before updating it.
        Get-Process -Name TrueRotate -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Seconds 2
    }

    $result.stage = 'register'
    $msix = Get-ChildItem $in -Filter *.msix | Select-Object -First 1
    $pkgDir = 'C:\trs\pkg'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($msix.FullName, $pkgDir)
    # Loose-file registration (the host enabled developer mode); no signing needed.
    Add-AppxPackage -Register (Join-Path $pkgDir 'AppxManifest.xml')
    $pkg = Get-AppxPackage -Name 'BK927.TrueRotate'
    $result.version = $pkg.Version
    $pfn = $pkg.PackageFamilyName

    if ($Language) {
        $result.stage = 'language'
        # Get-WinUserLanguageList emits the whole List as one object, so keep it in a
        # variable (which enumerates) rather than piping the cmdlet output.
        $current = Get-WinUserLanguageList
        $list = New-Object 'System.Collections.Generic.List[Microsoft.InternationalSettings.Commands.WinUserLanguage]'
        $list.Add((New-Object Microsoft.InternationalSettings.Commands.WinUserLanguage $Language))
        foreach ($l in $current) { if ($l.LanguageTag -ne $list[0].LanguageTag) { $list.Add($l) } }
        Set-WinUserLanguageList -LanguageList $list -Force 3>$null
        $after = Get-WinUserLanguageList
        $result.languageList = ($after | ForEach-Object { $_.LanguageTag }) -join ','
    }

    if ($Culture) {
        $result.stage = 'culture'
        Set-Culture $Culture
        # Get-Culture reports this already-running PowerShell's culture; the setting
        # that the app (started below) picks up is the user's locale in the registry.
        $result.culture = (Get-ItemProperty 'HKCU:\Control Panel\International').LocaleName
    }

    $result.stage = 'launch'
    Start-Process "shell:AppsFolder\$pfn!TrueRotate"
    Start-Sleep -Seconds $AliveSec
    Save-Screenshot
    $proc = Get-Process -Name TrueRotate -ErrorAction SilentlyContinue | Select-Object -First 1

    if ($proc -and -not $NoSettings) {
        $result.stage = 'settings'
        Test-Settings $proc
    }

    $result.stage = 'verify'
    $result.processAlive = [bool](Get-Process -Name TrueRotate -ErrorAction SilentlyContinue)

    # Packaged writes to %LocalAppData% are redirected into the package's LocalCache.
    $log = Get-ChildItem "$env:LOCALAPPDATA\Packages\$pfn" -Recurse -Filter truerotate.log -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($log) { Copy-Item $log.FullName (Join-Path $out 'truerotate.log') }
    $logText = if ($log) { Get-Content $log.FullName -Raw } else { '' }
    $result.appCodeRan = $logText -match 'Started TrueRotate'
    $result.loggedErrors = ([regex]::Matches($logText, '\[ERROR\]')).Count

    $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2; StartTime = $started } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'TrueRotate' })
    $events | Format-List TimeCreated, ProviderName, Id, Message | Out-String -Width 300 |
        Set-Content (Join-Path $out 'events.txt')
    $result.errorEvents = $events.Count

    $settingsOk = $NoSettings -or ($result.settingsOpened -and $result.diagnosticsCopied -and $result.aliveAfterSettingsClosed -and
                                   $result.emailButton -and $result.profileRedacted)
    $result.passed = $result.processAlive -and $result.appCodeRan -and $settingsOk -and
                     $result.errorEvents -eq 0 -and $result.loggedErrors -eq 0
    $result.stage = 'done'
    if (-not $result.passed) {
        $result.message = "alive=$($result.processAlive) appCodeRan=$($result.appCodeRan) settings=$settingsOk errorEvents=$($result.errorEvents) loggedErrors=$($result.loggedErrors)"
    }
}
catch {
    $result.message = "$($_.Exception.GetType().Name): $($_.Exception.Message)"
    Save-Screenshot 'screen-failure.png'
    # Keep the evidence even when a stage throws before 'verify' collects it.
    try {
        $result.processAlive = [bool](Get-Process -Name TrueRotate -ErrorAction SilentlyContinue)
        if ($pfn) {
            Get-ChildItem "$env:LOCALAPPDATA\Packages\$pfn" -Recurse -Filter truerotate.log -ErrorAction SilentlyContinue |
                Select-Object -First 1 | ForEach-Object { Copy-Item $_.FullName (Join-Path $out 'truerotate.log') }
        }
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2; StartTime = $started } -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match 'TrueRotate' } |
            Format-List TimeCreated, ProviderName, Id, Message | Out-String -Width 300 |
            Set-Content (Join-Path $out 'events.txt')
    } catch { }
}
finally {
    Stop-Transcript | Out-Null
    $result | ConvertTo-Json | Set-Content (Join-Path $out 'result.json') -Encoding UTF8
}
