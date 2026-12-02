param(
    [string]$ReceiverPath = (Join-Path $PSScriptRoot 'H3HCam Receiver.exe'),
    [switch]$Launch,
    [switch]$SafeMode,
    [string]$Serial = '',
    [switch]$CameraDumpOnly
)
$ErrorActionPreference = 'Stop'
$camData = if ($env:H3HCAM_DATA_DIR) { [IO.Path]::GetFullPath($env:H3HCAM_DATA_DIR) } else { Join-Path $env:LOCALAPPDATA 'H3HCam' }
$reportDir = Join-Path $camData 'diagnostics'
New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'

function Get-Sha256Hex([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $fs = [System.IO.File]::OpenRead($Path)
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($fs))).Replace('-', '') }
    finally { $fs.Dispose(); $sha.Dispose() }
}

function Find-AdbExe {
    $candidates = @(
        (Join-Path $PSScriptRoot 'tools\adb.exe'),
        (Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe')
    )
    $distTools = Get-ChildItem -Path (Join-Path $PSScriptRoot 'dist') -Filter 'adb.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($distTools) { $candidates += $distTools.FullName }
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c -PathType Leaf)) { return $c }
    }
    $winget = Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages') -Filter 'adb.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($winget) { return $winget.FullName }
    $cmd = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

function Collect-AndroidCameraDump([string]$TargetSerial) {
    $adb = Find-AdbExe
    if (-not $adb) {
        return [pscustomobject]@{ Ok = $false; Message = 'adb.exe not found; skipped Android Camera2/CamX dump.' }
    }

    $devLines = @(& $adb devices 2>&1 | ForEach-Object { $_.ToString() })
    $authorized = @($devLines | Where-Object { $_ -match '^\S+\s+device$' } | ForEach-Object { ($_ -split '\s+')[0] })
    if ($authorized.Count -eq 0) {
        return [pscustomobject]@{ Ok = $false; Message = 'No authorized Android device connected via ADB.' }
    }

    $chosen = if ($TargetSerial) {
        if ($authorized -contains $TargetSerial) { $TargetSerial }
        else { return [pscustomobject]@{ Ok = $false; Message = "Device '$TargetSerial' not found among authorized ADB devices ($($authorized -join ', '))." } }
    } else {
        $authorized[0]
    }

    # Безопасный срез системных свойств: только модель, SoC и свойства камер/CamX/CHI (без серийников, MAC, IMEI).
    $rawProps = @(& $adb -s $chosen shell getprop 2>&1 | ForEach-Object { $_.ToString() })
    $cameraProps = [ordered]@{}
    $allowPattern = '^(ro\.product\.(manufacturer|brand|model|device)$|ro\.board\.platform$|ro\.hardware$|ro\.soc\.|ro\.build\.version\.(release|sdk)$|ro\.mediatek\.platform$|ro\.vendor\.qti\.soc|.*(camera|camx|[\._]chi([\._]|$)))'
    $denyPattern = '(serial|imei|meid|macaddr|wifi|wlan|bluetooth|token|secret|password|account|email|persist\.sys\.timezone)'
    foreach ($line in $rawProps) {
        if ($line -match '^\[([^\]]+)\]:\s*\[(.*)\]$') {
            $k = $Matches[1].Trim()
            $v = $Matches[2].Trim()
            if ($k -imatch $allowPattern -and $k -inotmatch $denyPattern) {
                $cameraProps[$k] = $v
            }
        }
    }

    $dumpObj = $null
    $dumpNote = ''
    $callOut = (& $adb -s $chosen shell content call --uri content://com.h3h.s8cam.capabilities --method camera_dump 2>&1 | Out-String)
    if ($callOut -match 'data=([A-Za-z0-9+/=]+)') {
        $jsonText = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[1]))
        $dumpObj = $jsonText | ConvertFrom-Json
        $dumpNote = 'full camera_dump (Camera2 + CamX/CHI vendor keys + Camera1 + MediaCodec)'
    } else {
        $fallbackOut = (& $adb -s $chosen shell content call --uri content://com.h3h.s8cam.capabilities --method capabilities 2>&1 | Out-String)
        if ($fallbackOut -match 'data=([A-Za-z0-9+/=]+)') {
            $jsonText = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[1]))
            $dumpObj = [ordered]@{
                schemaVersion = 0
                note = 'Phone APK does not support camera_dump yet; collected legacy capabilities + camera getprop.'
                capabilities = ($jsonText | ConvertFrom-Json)
            }
            $dumpNote = 'fallback capabilities + camera getprop (update APK for full CamX/CHI vendor keys)'
        } else {
            $dumpObj = [ordered]@{
                schemaVersion = 0
                note = 'H3H Cam APK not installed or returned no data; collected camera getprop only.'
                rawResponse = ($callOut.Trim() -replace '\r?\n', ' ')
            }
            $dumpNote = 'camera getprop only (APK call unavailable)'
        }
    }

    $rawDumpsys = (& $adb -s $chosen shell dumpsys media.camera 2>&1 | Out-String)
    if ($rawDumpsys.Length -gt 60000) { $rawDumpsys = $rawDumpsys.Substring(0, 60000) + "`n... [truncated]" }

    $envelope = [ordered]@{
        collectedAt = (Get-Date -Format o)
        source = $dumpNote
        cameraProps = $cameraProps
        androidDump = $dumpObj
        dumpsysMediaCamera = $rawDumpsys.Trim()
    }

    $rawModel = if ($cameraProps.Contains('ro.product.model')) { $cameraProps['ro.product.model'] } else { 'android' }
    $safeModel = ($rawModel -replace '[^A-Za-z0-9._-]', '_').Trim('_')
    if (-not $safeModel) { $safeModel = 'android' }
    $dumpPath = Join-Path $reportDir ("camera-dump-$safeModel-$timestamp.json")
    $prettyJson = $envelope | ConvertTo-Json -Depth 16
    [IO.File]::WriteAllText($dumpPath, $prettyJson, [Text.UTF8Encoding]::new($false))

    return [pscustomobject]@{
        Ok = $true
        Path = $dumpPath
        Model = $rawModel
        Note = $dumpNote
        CameraProps = $cameraProps
        DumpObj = $dumpObj
    }
}

$cameraResult = $null
try { $cameraResult = Collect-AndroidCameraDump -TargetSerial $Serial }
catch { $cameraResult = [pscustomobject]@{ Ok = $false; Message = 'Android camera dump error: ' + $_.Exception.Message } }

if ($CameraDumpOnly) {
    if ($cameraResult.Ok) {
        Write-Host ("Camera2/CamX diagnostic dump saved: $($cameraResult.Path)") -ForegroundColor Green
        Write-Host ("Device: $($cameraResult.Model) | Mode: $($cameraResult.Note) | Camera props: $($cameraResult.CameraProps.Count)")
        if ($cameraResult.DumpObj -and $cameraResult.DumpObj.camera2) {
            Write-Host ("Camera2 entries: $(@($cameraResult.DumpObj.camera2).Count) | Encoders: $(@($cameraResult.DumpObj.encoders).Count)")
        }
        exit 0
    } else {
        Write-Error $cameraResult.Message
        exit 1
    }
}

$report = Join-Path $reportDir ("H3HCam-diagnostics-$timestamp.txt")
$lines = New-Object 'System.Collections.Generic.List[string]'
$lines.Add('H3H Cam local diagnostic report')
$lines.Add('Time: ' + (Get-Date -Format o))
$lines.Add('Windows: ' + [Environment]::OSVersion.VersionString)
$lines.Add('64-bit OS/process: ' + [Environment]::Is64BitOperatingSystem + '/' + [Environment]::Is64BitProcess)
$eventStart = (Get-Date).AddMinutes(-15)
try {
    $os = Get-CimInstance Win32_OperatingSystem
    $lines.Add('Windows edition/build: ' + $os.Caption + ' / ' + $os.Version + ' / ' + $os.BuildNumber)
    foreach ($gpu in Get-CimInstance Win32_VideoController) { $lines.Add('GPU/driver: ' + $gpu.Name + ' / ' + $gpu.DriverVersion) }
} catch { $lines.Add('System information unavailable: ' + $_.Exception.Message) }
if (Test-Path -LiteralPath $ReceiverPath) {
    $exe = Get-Item -LiteralPath $ReceiverPath
    $lines.Add('Receiver version: ' + $exe.VersionInfo.FileVersion)
    $lines.Add('Receiver SHA256: ' + (Get-Sha256Hex $exe.FullName))
    $lines.Add('libusb beside EXE: ' + (Test-Path -LiteralPath (Join-Path $exe.DirectoryName 'libusb-1.0.dll')))
    if ($Launch) {
        if (Get-Process -Name 'H3HCam Receiver' -ErrorAction SilentlyContinue) {
            $lines.Add('Launch skipped: another H3H Cam process is already running.')
        } else {
            try {
                $eventStart = (Get-Date).AddSeconds(-2)
                $launchOptions = @{FilePath=$exe.FullName; WorkingDirectory=$exe.DirectoryName; PassThru=$true}
                if ($SafeMode) { $launchOptions.ArgumentList = '--safe-mode' }
                $watch = [Diagnostics.Stopwatch]::StartNew()
                $child = Start-Process @launchOptions
                $null = $child.Handle
                $lines.Add('Started process ID: ' + $child.Id + '; safe mode: ' + [bool]$SafeMode)
                if ($child.WaitForExit(30000)) {
                    $code = $child.ExitCode
                    $hex = [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$code),0).ToString('X8')
                    $lines.Add('Exit after ' + $watch.Elapsed.TotalSeconds.ToString('F2') + ' seconds; code=' + $code + '; hex=0x' + $hex)
                } else { $lines.Add('Receiver is still running after 30 seconds; it was left open.') }
                $child.Dispose()
            } catch { $lines.Add('Launch failed: ' + $_.Exception.Message) }
        }
    }
} else { $lines.Add('Receiver EXE not found; collecting existing logs only.') }

$lines.Add('--- Android Camera2 / CamX / CHI Diagnostics ---')
if ($cameraResult.Ok) {
    $lines.Add("Device model: $($cameraResult.Model)")
    $lines.Add("Dump mode: $($cameraResult.Note)")
    $lines.Add("JSON dump file: $($cameraResult.Path)")
    foreach ($k in @('ro.soc.manufacturer', 'ro.soc.model', 'ro.board.platform', 'ro.hardware', 'vendor.camera.aux.packagelist', 'persist.vendor.camera.privapp.list', 'camera.aux.packagelist')) {
        if ($cameraResult.CameraProps.Contains($k)) {
            $lines.Add("  $k = $($cameraResult.CameraProps[$k])")
        }
    }
} else {
    $lines.Add($cameraResult.Message)
}

$lines.Add('--- Recent matching Windows Application events ---')
try {
    $events = @(Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$eventStart} -MaxEvents 400 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in @('Application Error','.NET Runtime','Windows Error Reporting') -and $_.Message -match 'H3HCam|H3H Cam' } |
        Select-Object -First 12)
    if ($events.Count -eq 0) { $lines.Add('No matching recent events found.') }
    foreach ($event in $events) { $lines.Add($event.TimeCreated.ToString('o') + ' / ' + $event.ProviderName + ' / ' + $event.Id); $lines.Add($event.Message) }
} catch { $lines.Add('Event log unavailable: ' + $_.Exception.Message) }
$lines.Add('--- Last 200 lines of the newest application log ---')
try {
    $latest = Get-ChildItem -LiteralPath (Join-Path $camData 'logs') -Filter 'h3hcam-*.log' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($latest) { foreach ($line in Get-Content -LiteralPath $latest.FullName -Tail 200) { $lines.Add($line) } }
    else { $lines.Add('No application log found.') }
} catch { $lines.Add('Application log unavailable: ' + $_.Exception.Message) }
$lines.Add('Report is local. Review paths/device identifiers before posting it publicly. Nothing was uploaded.')
[IO.File]::WriteAllLines($report,$lines,[Text.UTF8Encoding]::new($true))
Write-Host ('Diagnostic report saved: ' + $report)
if ($cameraResult.Ok) { Write-Host ('Camera2/CamX JSON dump saved: ' + $cameraResult.Path) }
