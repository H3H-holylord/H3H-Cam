param(
    [string]$Version = '',
    [string]$DepsTag = 'deps-v1',
    [string]$RepoSlug = 'H3H-holylord/H3H-Cam',
    [string]$DistDir = '',
    [string]$OutReleaseDir = '',
    [string]$OutDepsDir = '',
    [string]$AdbDir = '',
    [string]$FfmpegDir = '',
    [string]$ModelPath = '',
    [string]$DotNet = '',
    [switch]$SkipSetupBuild,
    [switch]$ReuseExistingDeps
)
$ErrorActionPreference = 'Stop'
$s8Root = $PSScriptRoot

# Автоматически определяем версию из windows/S8Cam.Receiver.csproj, если не задана явно
if (-not $Version) {
    [xml]$csproj = Get-Content -LiteralPath (Join-Path $s8Root 'windows\S8Cam.Receiver.csproj') -Raw
    $Version = ($csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
    if (-not $Version) { throw 'Не удалось прочитать <Version> из windows\S8Cam.Receiver.csproj' }
}
$Tag = "v$Version"

if (-not $DistDir) { $DistDir = Join-Path $s8Root 'dist' }
$DistDir = [IO.Path]::GetFullPath($DistDir)
if (-not $OutReleaseDir) { $OutReleaseDir = Join-Path $s8Root "publish\release-$Tag" }
$OutReleaseDir = [IO.Path]::GetFullPath($OutReleaseDir)
if (-not $OutDepsDir) { $OutDepsDir = Join-Path $s8Root "publish\$DepsTag" }
$OutDepsDir = [IO.Path]::GetFullPath($OutDepsDir)

New-Item -ItemType Directory -Force -Path $DistDir, $OutReleaseDir, $OutDepsDir | Out-Null

if (-not $DotNet) {
    $localDotnet = Join-Path $env:LOCALAPPDATA 'dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $localDotnet) {
        $DotNet = $localDotnet
        $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'dotnet'
        $env:PATH = "$($env:DOTNET_ROOT);$($env:PATH)"
    } else {
        $DotNet = 'dotnet'
    }
}

$dependencyManifest = Get-Content -LiteralPath (Join-Path $s8Root 'packaging\portable-dependencies.json') -Raw | ConvertFrom-Json

function Get-Sha256Lower([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $fs = [System.IO.File]::OpenRead($Path)
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($fs))).Replace('-', '').ToLowerInvariant() }
    finally { $fs.Dispose(); $sha.Dispose() }
}

function Assert-Dependency([string]$Path, [string]$ExpectedHash) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Зависимость не найдена: $Path" }
    $actual = Get-Sha256Lower $Path
    if ($actual -ne $ExpectedHash.ToLowerInvariant()) {
        throw "Несовпадение SHA256 для $Path (ожидалось $ExpectedHash, получено $actual)"
    }
}

function Get-AndroidTool([string]$ToolName) {
    $sdk = $env:ANDROID_HOME
    if (-not $sdk) { $sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
    $found = Get-ChildItem -Path (Join-Path $sdk 'build-tools') -Filter $ToolName -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { return $found.FullName }
    $cmd = Get-Command $ToolName -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

function Assert-ReleaseApk([string]$ApkPath, [string]$ExpectedVersion) {
    if (-not (Test-Path -LiteralPath $ApkPath)) { throw "Release APK не найден: $ApkPath" }
    $aapt = Get-AndroidTool 'aapt.exe'
    if (-not $aapt) { throw 'Для проверки APK требуется aapt.exe' }
    $badging = (& $aapt dump badging $ApkPath) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "Сбой проверки метаданных APK: $ApkPath" }
    if ($badging -match 'application-debuggable') { throw "RELEASE GUARD: APK собран как debuggable ($ApkPath)" }
    if (-not ($badging -match "package:\s+name='com\.h3h\.s8cam'")) { throw 'RELEASE GUARD: неверный package name APK' }
    $escapedVer = [Regex]::Escape($ExpectedVersion)
    if (-not ($badging -match "versionName='$escapedVer'")) { throw "RELEASE GUARD: versionName APK не равен $ExpectedVersion" }

    $apksigner = Get-AndroidTool 'apksigner.bat'
    if (-not $apksigner) { throw 'Для проверки подписи APK требуется apksigner.bat' }
    if (-not $env:JAVA_HOME) {
        $jbr = Join-Path $env:ProgramFiles 'Android\Android Studio\jbr'
        if (Test-Path -LiteralPath $jbr) { $env:JAVA_HOME = $jbr }
    }
    $certs = (& $apksigner verify --verbose --print-certs $ApkPath) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "Сбой проверки подписи APK: $ApkPath" }
    if ($certs -match 'CN=Android Debug') { throw 'RELEASE GUARD: APK подписан debug-ключом!' }
    Write-Host "✅ APK Release Guard пройден ($ExpectedVersion)" -ForegroundColor Green
}

function New-CleanZipFromDirectory([string]$SourceDir, [string]$ZipPath) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
    $srcFull = [IO.Path]::GetFullPath($SourceDir).TrimEnd('\')
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = Get-ChildItem -LiteralPath $srcFull -File -Recurse | Sort-Object FullName
        foreach ($f in $files) {
            $rel = $f.FullName.Substring($srcFull.Length + 1).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip,
                $f.FullName,
                $rel,
                [System.IO.Compression.CompressionLevel]::Optimal
            ) | Out-Null
        }
    } finally {
        $zip.Dispose()
    }
}

function New-VerifyEntries([string]$RootDir, [string[]]$RelPaths) {
    $list = [System.Collections.Generic.List[object]]::new()
    foreach ($rel in $RelPaths) {
        $full = Join-Path $RootDir ($rel.Replace('/', '\'))
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            throw "Файл для verifyFiles не найден в staging: $rel ($full)"
        }
        $list.Add([ordered]@{
            path   = $rel.Replace('\', '/')
            sha256 = (Get-Sha256Lower $full)
        })
    }
    return ,$list
}

Write-Host "=== Модульная сборка релиза H3H Cam $Version (deps: $DepsTag) ===" -ForegroundColor Cyan

# 1. Проверяем/собираем Android APK
$apkDistPath = Join-Path $DistDir "H3H-Cam-$Version.apk"
if (-not (Test-Path -LiteralPath $apkDistPath)) {
    Write-Host "Сборка Android Release APK..." -ForegroundColor Yellow
    & (Join-Path $s8Root 'Build.ps1') -Target Android
}
Assert-ReleaseApk $apkDistPath $Version

# 2. Ищем и проверяем внешние утилиты (ADB, FFmpeg, FFplay, AI-модель)
Write-Host "Проверка внешних зависимостей (ADB, FFmpeg, FFplay, u2netp.onnx)..." -ForegroundColor Gray
$adbPath = if ($AdbDir) { Join-Path $AdbDir 'adb.exe' } else { $null }
if (-not $adbPath) { $adbPath = (Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Filter 'adb.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1).FullName }
if (-not $adbPath) { $adbPath = (Get-ChildItem "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName }
if (-not $adbPath) { $adbPath = (Get-Command adb.exe -ErrorAction SilentlyContinue).Source }

$ffmpegPath = if ($FfmpegDir) { Join-Path $FfmpegDir 'bin\ffmpeg.exe' } else { (Get-Command ffmpeg.exe -ErrorAction SilentlyContinue).Source }
if (-not $ffmpegPath) { $ffmpegPath = (Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Filter 'ffmpeg.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1).FullName }

$ffplayPath = if ($FfmpegDir) { Join-Path $FfmpegDir 'bin\ffplay.exe' } else { (Get-Command ffplay.exe -ErrorAction SilentlyContinue).Source }
if (-not $ffplayPath) { $ffplayPath = (Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Filter 'ffplay.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1).FullName }

if (-not $adbPath -or -not (Test-Path -LiteralPath $adbPath)) { throw 'Не найден adb.exe!' }
if (-not $ffmpegPath -or -not (Test-Path -LiteralPath $ffmpegPath)) { throw 'Не найден ffmpeg.exe!' }
if (-not $ffplayPath -or -not (Test-Path -LiteralPath $ffplayPath)) { throw 'Не найден ffplay.exe!' }

$adbDirResolved = Split-Path $adbPath -Parent
$ffmpegRoot = Split-Path (Split-Path $ffmpegPath -Parent) -Parent
foreach ($entry in $dependencyManifest.adb.files.PSObject.Properties) {
    Assert-Dependency (Join-Path $adbDirResolved $entry.Name) $entry.Value
}
Assert-Dependency $ffmpegPath $dependencyManifest.ffmpeg.files.'ffmpeg.exe'
Assert-Dependency $ffplayPath $dependencyManifest.ffmpeg.files.'ffplay.exe'
if (-not $ModelPath) { $ModelPath = Join-Path $s8Root 'windows\models\u2netp.onnx' }
Assert-Dependency $ModelPath $dependencyManifest.model.sha256

# 3. Публикуем Windows-клиент в модульном виде (PublishSingleFile=false)
$modularPublishDir = Join-Path $DistDir 'modular-publish'
if (Test-Path -LiteralPath $modularPublishDir) { Remove-Item -LiteralPath $modularPublishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $modularPublishDir | Out-Null

Write-Host "Модульная публикация Windows Receiver (PublishSingleFile=false)..." -ForegroundColor Cyan
& $DotNet publish (Join-Path $s8Root 'windows\S8Cam.Receiver.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -o $modularPublishDir
if ($LASTEXITCODE -ne 0) { throw 'Сбой модульной публикации Windows Receiver' }

$coreExe = Join-Path $modularPublishDir 'H3HCam Receiver.exe'
$coreDll = Join-Path $modularPublishDir 'H3HCam Receiver.dll'
if (-not (Test-Path -LiteralPath $coreExe) -or -not (Test-Path -LiteralPath $coreDll)) {
    throw 'В modular-publish отсутствуют H3HCam Receiver.exe или H3HCam Receiver.dll'
}
$exeVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($coreExe).FileVersion
if ($exeVer -ne "$Version.0") {
    throw "RELEASE GUARD: FileVersion у модульного EXE ($exeVer) не равен $Version.0"
}
Write-Host "✅ Modular Receiver Guard пройден (Version: $exeVer)" -ForegroundColor Green

# 4. Готовим staging-директории по модулям
$stageRoot = Join-Path $DistDir 'modular-stage'
if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
$coreStage    = Join-Path $stageRoot 'core'
$runtimeStage = Join-Path $stageRoot 'runtime'
$ffmpegStage  = Join-Path $stageRoot 'ffmpeg'
$ffplayStage  = Join-Path $stageRoot 'ffplay'
$toolsStage   = Join-Path $stageRoot 'tools'
$aiStage      = Join-Path $stageRoot 'ai'
New-Item -ItemType Directory -Force -Path $coreStage, $runtimeStage, $ffmpegStage, $ffplayStage, $toolsStage, $aiStage | Out-Null

# 4.1 Модуль Core (обновляется в каждом релизе, ~1.3 МБ)
$corePublishFiles = @(
    'H3HCam Receiver.exe',
    'H3HCam Receiver.dll',
    'H3HCam Receiver.deps.json',
    'H3HCam Receiver.runtimeconfig.json',
    'app.ico',
    'app.png'
)
foreach ($f in $corePublishFiles) {
    $src = Join-Path $modularPublishDir $f
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $coreStage $f) -Force }
}
Copy-Item -LiteralPath (Join-Path $s8Root 'docs') -Destination (Join-Path $coreStage 'docs') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $s8Root 'Collect-Diagnostics.ps1') -Destination $coreStage -Force
foreach ($name in @('INSTRUCTION-RU.md', 'LICENSE', 'THIRD_PARTY.md', 'README.md', 'README.en.md')) {
    $p = Join-Path $s8Root $name
    if (Test-Path -LiteralPath $p) { Copy-Item -LiteralPath $p -Destination $coreStage -Force }
}
if (Test-Path -LiteralPath (Join-Path $s8Root 'packaging\PORTABLE-README.txt')) {
    Copy-Item -LiteralPath (Join-Path $s8Root 'packaging\PORTABLE-README.txt') -Destination (Join-Path $coreStage 'README.txt') -Force
}
if (Test-Path -LiteralPath (Join-Path $s8Root 'packaging\PORTABLE-README.en.txt')) {
    Copy-Item -LiteralPath (Join-Path $s8Root 'packaging\PORTABLE-README.en.txt') -Destination (Join-Path $coreStage 'README-English.txt') -Force
}
Copy-Item -LiteralPath (Join-Path $s8Root 'packaging\portable-dependencies.json') -Destination (Join-Path $coreStage 'COMPONENTS.json') -Force
Copy-Item -LiteralPath (Join-Path $s8Root 'licenses') -Destination (Join-Path $coreStage 'licenses') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $ffmpegRoot 'LICENSE') -Destination (Join-Path $coreStage 'licenses\FFmpeg-GPL-3.0.txt') -Force
Copy-Item -LiteralPath (Join-Path $ffmpegRoot 'README.txt') -Destination (Join-Path $coreStage 'licenses\FFmpeg-Build-9.0.1.txt') -Force
Copy-Item -LiteralPath (Join-Path $adbDirResolved 'NOTICE.txt') -Destination (Join-Path $coreStage 'licenses\Android-Platform-Tools-NOTICE.txt') -Force
Copy-Item -LiteralPath (Join-Path $adbDirResolved 'source.properties') -Destination (Join-Path $coreStage 'licenses\Android-Platform-Tools-Version.txt') -Force
foreach ($installerName in @('Установить на телефон.cmd', 'Install-on-phone.cmd')) {
    $txt = [IO.File]::ReadAllText((Join-Path $s8Root ('packaging\' + $installerName))) -replace '\r?\n', "`r`n"
    [IO.File]::WriteAllText((Join-Path $coreStage $installerName), $txt, [Text.UTF8Encoding]::new($false))
}

# 4.2 Модуль Runtime (.NET 8 + WPF + DirectML + ONNX Runtime + NuGet DLL без отладочного мусора)
$coreSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($f in $corePublishFiles) { [void]$coreSet.Add($f) }
[void]$coreSet.Add('libusb-1.0.dll')

$excludedRuntimeNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($ex in @('DirectML.Debug.dll', 'onnxruntime.lib', 'createdump.exe')) { [void]$excludedRuntimeNames.Add($ex) }

$pubFull = [IO.Path]::GetFullPath($modularPublishDir).TrimEnd('\')
Get-ChildItem -LiteralPath $pubFull -File -Recurse | ForEach-Object {
    $rel = $_.FullName.Substring($pubFull.Length + 1).Replace('\', '/')
    if ($rel.StartsWith('tools/', [StringComparison]::OrdinalIgnoreCase) -or
        $rel.StartsWith('models/', [StringComparison]::OrdinalIgnoreCase)) { return }
    if ($coreSet.Contains($rel)) { return }
    if ($_.Extension -ieq '.pdb' -or $excludedRuntimeNames.Contains($_.Name)) { return }
    $dst = Join-Path $runtimeStage ($rel.Replace('/', '\'))
    New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
    Copy-Item -LiteralPath $_.FullName -Destination $dst -Force
}

# 4.3 Модуль FFmpeg
New-Item -ItemType Directory -Force -Path (Join-Path $ffmpegStage 'tools') | Out-Null
Copy-Item -LiteralPath $ffmpegPath -Destination (Join-Path $ffmpegStage 'tools\ffmpeg.exe') -Force

# 4.4 Модуль FFplay (опциональный)
New-Item -ItemType Directory -Force -Path (Join-Path $ffplayStage 'tools') | Out-Null
Copy-Item -LiteralPath $ffplayPath -Destination (Join-Path $ffplayStage 'tools\ffplay.exe') -Force

# 4.5 Модуль Tools (ADB + VirtualCam + libusb)
New-Item -ItemType Directory -Force -Path (Join-Path $toolsStage 'tools\virtualcam') | Out-Null
Copy-Item -LiteralPath $adbPath -Destination (Join-Path $toolsStage 'tools\adb.exe') -Force
foreach ($dll in @('AdbWinApi.dll', 'AdbWinUsbApi.dll', 'libwinpthread-1.dll')) {
    Copy-Item -LiteralPath (Join-Path $adbDirResolved $dll) -Destination (Join-Path $toolsStage "tools\$dll") -Force
}
foreach ($camMod in @('obs-virtualcam-module64.dll', 'obs-virtualcam-module32.dll')) {
    Copy-Item -LiteralPath (Join-Path $s8Root "windows\native\virtualcam\$camMod") -Destination (Join-Path $toolsStage "tools\virtualcam\$camMod") -Force
}
Copy-Item -LiteralPath (Join-Path $s8Root 'windows\native\win-x64\libusb-1.0.dll') -Destination (Join-Path $toolsStage 'libusb-1.0.dll') -Force

# 4.6 Модуль AI (u2netp.onnx, опциональный)
New-Item -ItemType Directory -Force -Path (Join-Path $aiStage 'models') | Out-Null
Copy-Item -LiteralPath $ModelPath -Destination (Join-Path $aiStage 'models\u2netp.onnx') -Force

# 5. Упаковка архивов
$coreZipName    = "H3H-Cam-$Version-Core.zip"
$apkFileName    = "H3H-Cam-$Version.apk"
$runtimeZipName = 'deps-runtime-win-x64.zip'
$ffmpegZipName  = 'deps-ffmpeg.zip'
$ffplayZipName  = 'deps-ffplay.zip'
$toolsZipName   = 'deps-tools-adb-vcam.zip'
$aiZipName      = 'deps-ai-u2netp.zip'

$coreZipPath    = Join-Path $OutReleaseDir $coreZipName
$apkOutPath     = Join-Path $OutReleaseDir $apkFileName
$runtimeZipPath = Join-Path $OutDepsDir $runtimeZipName
$ffmpegZipPath  = Join-Path $OutDepsDir $ffmpegZipName
$ffplayZipPath  = Join-Path $OutDepsDir $ffplayZipName
$toolsZipPath   = Join-Path $OutDepsDir $toolsZipName
$aiZipPath      = Join-Path $OutDepsDir $aiZipName

Write-Host "Упаковка $coreZipName..." -ForegroundColor Yellow
New-CleanZipFromDirectory $coreStage $coreZipPath
Copy-Item -LiteralPath $apkDistPath -Destination $apkOutPath -Force

$depTasks = @(
    @{ Name = $runtimeZipName; Stage = $runtimeStage; Zip = $runtimeZipPath },
    @{ Name = $ffmpegZipName;  Stage = $ffmpegStage;  Zip = $ffmpegZipPath },
    @{ Name = $ffplayZipName;  Stage = $ffplayStage;  Zip = $ffplayZipPath },
    @{ Name = $toolsZipName;   Stage = $toolsStage;   Zip = $toolsZipPath },
    @{ Name = $aiZipName;      Stage = $aiStage;      Zip = $aiZipPath }
)
foreach ($t in $depTasks) {
    if ($ReuseExistingDeps -and (Test-Path -LiteralPath $t.Zip)) {
        Write-Host "Переиспользование существующего $($t.Name)" -ForegroundColor DarkGray
    } else {
        Write-Host "Упаковка $($t.Name)..." -ForegroundColor Yellow
        New-CleanZipFromDirectory $t.Stage $t.Zip
    }
}

# 6. Сборка умного установщика H3H-Cam-Setup.exe (если проект уже создан)
$setupProj = Join-Path $s8Root 'installer\H3HCam.Setup.csproj'
$setupExeName = 'H3H-Cam-Setup.exe'
$setupOutPath = Join-Path $OutReleaseDir $setupExeName
$setupMeta = $null
if (-not $SkipSetupBuild -and (Test-Path -LiteralPath $setupProj)) {
    Write-Host "Сборка умного установщика H3H-Cam-Setup.exe (net48)..." -ForegroundColor Cyan
    $setupBuildOut = Join-Path $DistDir 'setup-build'
    if (Test-Path -LiteralPath $setupBuildOut) { Remove-Item -LiteralPath $setupBuildOut -Recurse -Force }
    & $DotNet build $setupProj -c Release -p:Version=$Version -o $setupBuildOut
    if ($LASTEXITCODE -ne 0) { throw 'Сбой сборки H3H-Cam-Setup.exe' }
    $builtSetup = Join-Path $setupBuildOut $setupExeName
    if (-not (Test-Path -LiteralPath $builtSetup)) { throw "Не найден собранный $builtSetup" }
    Copy-Item -LiteralPath $builtSetup -Destination $setupOutPath -Force
    Copy-Item -LiteralPath $builtSetup -Destination (Join-Path $DistDir $setupExeName) -Force
    $setupInfo = Get-Item -LiteralPath $setupOutPath
    $setupMeta = [ordered]@{
        fileName = $setupExeName
        url      = "https://github.com/$RepoSlug/releases/download/$Tag/$setupExeName"
        size     = [long]$setupInfo.Length
        sha256   = (Get-Sha256Lower $setupOutPath)
    }
    Write-Host ("✅ Установщик готов: {0} ({1:N1} КБ)" -f $setupOutPath, ($setupInfo.Length / 1KB)) -ForegroundColor Green
}

# 7. Формирование единого манифеста update-manifest.json
$releaseBaseUrl = "https://github.com/$RepoSlug/releases/download/$Tag"
$depsBaseUrl    = "https://github.com/$RepoSlug/releases/download/$DepsTag"

$manifest = [ordered]@{
    schemaVersion = 1
    version       = $Version
    tag           = $Tag
    depsTag       = $DepsTag
    generatedUtc  = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    setupExe      = $setupMeta
    modules       = @(
        [ordered]@{
            id              = 'core'
            nameRu          = 'Ядро H3H Cam (Windows)'
            nameEn          = 'H3H Cam Core (Windows)'
            descRu          = 'Основное приложение, интерфейс, инструкции и скрипты диагностики'
            descEn          = 'Main application, UI, documentation and diagnostic scripts'
            required        = $true
            defaultSelected = $true
            isRawFile       = $false
            version         = $Version
            fileName        = $coreZipName
            url             = "$releaseBaseUrl/$coreZipName"
            size            = [long](Get-Item -LiteralPath $coreZipPath).Length
            sha256          = (Get-Sha256Lower $coreZipPath)
            verifyFiles     = (New-VerifyEntries $coreStage @(
                'H3HCam Receiver.exe',
                'H3HCam Receiver.dll',
                'H3HCam Receiver.deps.json',
                'H3HCam Receiver.runtimeconfig.json'
            ))
        },
        [ordered]@{
            id              = 'runtime'
            nameRu          = 'Среда .NET 8 + WPF + AI DirectML'
            nameEn          = '.NET 8 + WPF + AI DirectML Runtime'
            descRu          = 'Базовые библиотеки запуска и GPU-ускорения (скачивается один раз)'
            descEn          = 'Base runtime and GPU acceleration libraries (downloaded once)'
            required        = $true
            defaultSelected = $true
            isRawFile       = $false
            version         = $DepsTag
            fileName        = $runtimeZipName
            url             = "$depsBaseUrl/$runtimeZipName"
            size            = [long](Get-Item -LiteralPath $runtimeZipPath).Length
            sha256          = (Get-Sha256Lower $runtimeZipPath)
            verifyFiles     = (New-VerifyEntries $runtimeStage @(
                'coreclr.dll',
                'System.Private.CoreLib.dll',
                'PresentationFramework.dll',
                'wpfgfx_cor3.dll',
                'DirectML.dll',
                'onnxruntime.dll',
                'QRCoder.dll',
                'LibUsbDotNet.dll'
            ))
        },
        [ordered]@{
            id              = 'ffmpeg'
            nameRu          = 'Видеодвижок FFmpeg'
            nameEn          = 'FFmpeg Video Engine'
            descRu          = 'Декодирование H.264/HEVC, запись видео и встроенное превью (один раз)'
            descEn          = 'H.264/HEVC decoding, recording and built-in preview (downloaded once)'
            required        = $true
            defaultSelected = $true
            isRawFile       = $false
            version         = $DepsTag
            fileName        = $ffmpegZipName
            url             = "$depsBaseUrl/$ffmpegZipName"
            size            = [long](Get-Item -LiteralPath $ffmpegZipPath).Length
            sha256          = (Get-Sha256Lower $ffmpegZipPath)
            verifyFiles     = (New-VerifyEntries $ffmpegStage @('tools/ffmpeg.exe'))
        },
        [ordered]@{
            id              = 'tools'
            nameRu          = 'ADB, Виртуальная камера и USB-драйвер'
            nameEn          = 'ADB, Virtual Camera & USB Driver'
            descRu          = 'Модули подключения по USB/ADB и виртуальная веб-камера OBS (один раз)'
            descEn          = 'USB/ADB bridge and OBS Virtual Camera modules (downloaded once)'
            required        = $true
            defaultSelected = $true
            isRawFile       = $false
            version         = $DepsTag
            fileName        = $toolsZipName
            url             = "$depsBaseUrl/$toolsZipName"
            size            = [long](Get-Item -LiteralPath $toolsZipPath).Length
            sha256          = (Get-Sha256Lower $toolsZipPath)
            verifyFiles     = (New-VerifyEntries $toolsStage @(
                'tools/adb.exe',
                'tools/AdbWinApi.dll',
                'tools/virtualcam/obs-virtualcam-module64.dll',
                'libusb-1.0.dll'
            ))
        },
        [ordered]@{
            id              = 'apk'
            nameRu          = "Android-приложение H3H Cam $Version (APK)"
            nameEn          = "H3H Cam $Version Android App (APK)"
            descRu          = 'Файл для установки на телефон по USB (ADB) или QR-коду по Wi-Fi'
            descEn          = 'Android installer for USB (ADB) or Wi-Fi QR transfer'
            required        = $false
            defaultSelected = $true
            isRawFile       = $true
            targetPath      = $apkFileName
            cleanupPattern  = 'H3H-Cam-*.apk'
            version         = $Version
            fileName        = $apkFileName
            url             = "$releaseBaseUrl/$apkFileName"
            size            = [long](Get-Item -LiteralPath $apkOutPath).Length
            sha256          = (Get-Sha256Lower $apkOutPath)
            verifyFiles     = @(
                [ordered]@{
                    path   = $apkFileName
                    sha256 = (Get-Sha256Lower $apkOutPath)
                }
            )
        },
        [ordered]@{
            id              = 'ai'
            nameRu          = 'AI-модель размытия и замены фона (u2netp)'
            nameEn          = 'AI Background Blur & Replacement Model (u2netp)'
            descRu          = 'Нейросеть DirectML для портретного боке и прозрачного фона (~4 МБ)'
            descEn          = 'DirectML neural model for portrait bokeh and transparent background (~4 MB)'
            required        = $false
            defaultSelected = $true
            isRawFile       = $false
            version         = $DepsTag
            fileName        = $aiZipName
            url             = "$depsBaseUrl/$aiZipName"
            size            = [long](Get-Item -LiteralPath $aiZipPath).Length
            sha256          = (Get-Sha256Lower $aiZipPath)
            verifyFiles     = (New-VerifyEntries $aiStage @('models/u2netp.onnx'))
        },
        [ordered]@{
            id              = 'ffplay'
            nameRu          = 'Внешний плеер FFplay (опционально)'
            nameEn          = 'External FFplay Window (Optional)'
            descRu          = 'Нужен только для отдельного окна предпросмотра FFplay (~83 МБ)'
            descEn          = 'Only required for the standalone external FFplay preview window (~83 MB)'
            required        = $false
            defaultSelected = $false
            isRawFile       = $false
            version         = $DepsTag
            fileName        = $ffplayZipName
            url             = "$depsBaseUrl/$ffplayZipName"
            size            = [long](Get-Item -LiteralPath $ffplayZipPath).Length
            sha256          = (Get-Sha256Lower $ffplayZipPath)
            verifyFiles     = (New-VerifyEntries $ffplayStage @('tools/ffplay.exe'))
        }
    )
}

$manifestPath = Join-Path $OutReleaseDir 'update-manifest.json'
$manifestJson = $manifest | ConvertTo-Json -Depth 10
[IO.File]::WriteAllText($manifestPath, $manifestJson + "`r`n", [Text.UTF8Encoding]::new($false))

# 8. Генерация SHA256SUMS.txt для релиза и базовых зависимостей
$releaseSumLines = @()
Get-ChildItem -LiteralPath $OutReleaseDir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name | ForEach-Object {
    $releaseSumLines += ('{0}  {1}' -f (Get-Sha256Lower $_.FullName), $_.Name)
}
[IO.File]::WriteAllLines((Join-Path $OutReleaseDir 'SHA256SUMS.txt'), [string[]]$releaseSumLines, [Text.UTF8Encoding]::new($false))

$depsSumLines = @()
Get-ChildItem -LiteralPath $OutDepsDir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name | ForEach-Object {
    $depsSumLines += ('{0}  {1}' -f (Get-Sha256Lower $_.FullName), $_.Name)
}
[IO.File]::WriteAllLines((Join-Path $OutDepsDir 'SHA256SUMS.txt'), [string[]]$depsSumLines, [Text.UTF8Encoding]::new($false))

Write-Host "`n=== Итоги модульной сборки H3H Cam $Version ===" -ForegroundColor Green
Write-Host "Релиз $Tag ($OutReleaseDir):" -ForegroundColor Cyan
Get-ChildItem -LiteralPath $OutReleaseDir -File | Sort-Object Name | ForEach-Object {
    Write-Host ("  - {0,-32} {1,8:N2} МБ" -f $_.Name, ($_.Length / 1MB))
}
Write-Host "Базовые зависимости $DepsTag ($OutDepsDir):" -ForegroundColor Cyan
Get-ChildItem -LiteralPath $OutDepsDir -File | Sort-Object Name | ForEach-Object {
    Write-Host ("  - {0,-32} {1,8:N2} МБ" -f $_.Name, ($_.Length / 1MB))
}
