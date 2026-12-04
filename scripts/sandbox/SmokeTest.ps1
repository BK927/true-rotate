<#
  Runs INSIDE Windows Sandbox (started by ..\Test-InSandbox.ps1); do not run on the host.

  Sandbox is a clean Windows with no .NET, VC++ or Windows App SDK runtimes installed,
  so it stands in for a customer PC. Registers the package, launches it the way the
  Start menu does, and checks it is still running and got as far as our own code.
  Writes result.json (+ logs and a screenshot) to C:\trs\out.
#>
param(
    [int]$AliveSec = 20,
    [string]$Language    # e.g. zh-Hans-CN: puts this first in the user's language list
)

$ErrorActionPreference = 'Stop'
$in  = 'C:\trs\in'
$out = 'C:\trs\out'
$result = [ordered]@{ passed = $false; stage = 'start'; message = ''; os = [Environment]::OSVersion.VersionString }
$started = Get-Date
Start-Transcript (Join-Path $out 'smoke-transcript.log') | Out-Null

function Save-Screenshot {
    try {
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Left, $b.Top, 0, 0, $bmp.Size)
        $bmp.Save((Join-Path $out 'screen.png'))
        $g.Dispose(); $bmp.Dispose()
    } catch { Write-Host "screenshot failed: $_" }
}

try {
    $result.dotnetRuntimeOnMachine = Test-Path "$env:ProgramFiles\dotnet\shared\Microsoft.NETCore.App"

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
        $result.language = $Language
    }

    $result.stage = 'launch'
    Start-Process "shell:AppsFolder\$pfn!TrueRotate"
    Start-Sleep -Seconds $AliveSec
    Save-Screenshot

    $result.stage = 'verify'
    $proc = Get-Process -Name TrueRotate -ErrorAction SilentlyContinue
    $result.processAlive = [bool]$proc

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

    $result.passed = $result.processAlive -and $result.appCodeRan -and $result.errorEvents -eq 0 -and $result.loggedErrors -eq 0
    $result.stage = 'done'
    if (-not $result.passed) {
        $result.message = "alive=$($result.processAlive) appCodeRan=$($result.appCodeRan) errorEvents=$($result.errorEvents) loggedErrors=$($result.loggedErrors)"
    }
}
catch {
    $result.message = "$($_.Exception.GetType().Name): $($_.Exception.Message)"
    Save-Screenshot
}
finally {
    Stop-Transcript | Out-Null
    $result | ConvertTo-Json | Set-Content (Join-Path $out 'result.json') -Encoding UTF8
}
