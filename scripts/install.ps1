param(
    [string]$GameDir = '',
    [switch]$DryRun,
    [switch]$SkipLoaderCheck
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'

function Find-GameDir {
    param([string]$Requested)
    if ($Requested) {
        if (Test-Path (Join-Path $Requested 'b1\Binaries\Win64')) { return (Resolve-Path $Requested).Path }
        throw "Not a Black Myth: Wukong install: $Requested"
    }
    if ($env:B1_GAME_DIR -and (Test-Path (Join-Path $env:B1_GAME_DIR 'b1\Binaries\Win64'))) {
        return (Resolve-Path $env:B1_GAME_DIR).Path
    }
    $candidates = New-Object System.Collections.ArrayList
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        if ($steam) {
            [void]$candidates.Add((Join-Path $steam 'steamapps\common\BlackMythWukong'))
            $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
            if (Test-Path $vdf) {
                foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                    [void]$candidates.Add((Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\BlackMythWukong'))
                }
            }
        }
    } catch { }
    [void]$candidates.Add('C:\Program Files (x86)\Steam\steamapps\common\BlackMythWukong')
    [void]$candidates.Add('D:\Steam\steamapps\common\BlackMythWukong')
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c 'b1\Binaries\Win64')) { return (Resolve-Path $c).Path }
    }
    throw 'Cannot find the game directory. Pass -GameDir "D:\Steam\steamapps\common\BlackMythWukong" (or set B1_GAME_DIR).'
}

if (Get-Process -Name 'b1-Win64-Shipping' -ErrorAction SilentlyContinue) {
    throw 'The game is running. Exit the game before installing.'
}

$GameDir = Find-GameDir $GameDir
$win64 = Join-Path $GameDir 'b1\Binaries\Win64'
$csharpRoot = Join-Path $win64 'CSharpLoader'
$ue4ssRoot = Join-Path $win64 'ue4ss'
$csharpMods = Join-Path $csharpRoot 'Mods'
$ue4ssMods = Join-Path $ue4ssRoot 'Mods'
if (-not (Test-Path $csharpMods)) { throw "CSharpLoader is not installed (missing $csharpMods)." }
if (-not (Test-Path $ue4ssMods)) { throw "UE4SS is not installed (missing $ue4ssMods)." }
$versionDll = Join-Path $win64 'version.dll'
if (-not (Test-Path $versionDll)) {
    throw "CSharpLoader is not installed (missing $versionDll). See README: choose channel A (official CSharpLoader 0.0.8) or channel B (ShowInfo v2.0-dev.7/dev.8 bundled CSharpLoader) first."
}

# v0.852: loader compatibility stays unchanged from v0.84/v0.85; HUD generation + projection/near-clip + capsule/projectile tracking bugfixes only.
#   A clean   = official upstream czastack/B1CSharpLoader v0.0.8 release, NO ShowInfo
#   B showinfo= CSharpLoader bundled in ShowInfo v2.0-dev.7 / v2.0-dev.8, ShowInfo may be present
# Unknown/mixed loaders are refused so a user cannot silently land on an untested, crash-prone mix.
$versionHash = (Get-FileHash -LiteralPath $versionDll -Algorithm SHA256).Hash.ToUpperInvariant()
$modBasePath = Join-Path $csharpRoot 'CSharpModBase.dll'
$modBaseHash = if (Test-Path $modBasePath) { (Get-FileHash -LiteralPath $modBasePath -Algorithm SHA256).Hash.ToUpperInvariant() } else { '' }
$showInfoDir = Join-Path $csharpMods 'ShowInfo'
$lane = ''
if ($versionHash -eq '7AF04FB8B356B6089F1CF9EB84654633B9BAA04A5F69C5F8F603A12227C6A4F5' -and $modBaseHash -eq 'F057030A3B3DC4EF4C8B38FA947FFA92B2E7652B8EFD07B7B94605C504A31732') {
    $lane = 'A-clean'
} elseif ($versionHash -eq '9E92C4AE488F439FB87FB4A813CF1A9FD967C555CB75422CB8CC85692EF97146' -and $modBaseHash -eq '969AAC96792620FB8476274D63BF8C027CAF2A6642737B3FA7A01F7878B038B5') {
    $lane = 'B-showinfo'
}
if ($SkipLoaderCheck) {
    Write-Warning 'SkipLoaderCheck specified: loader compatibility check skipped.'
} elseif ($lane -eq 'A-clean') {
    if (Test-Path $showInfoDir) {
        throw 'Detected official CSharpLoader 0.0.8 together with CSharpLoader\Mods\ShowInfo. This mixed setup was NOT tested. Move the whole ShowInfo folder out (or switch to channel B: ShowInfo v2.0-dev.7/dev.8 bundled CSharpLoader), then run install.ps1 again.'
    }
    Write-Host 'Loader check: channel A - official upstream CSharpLoader 0.0.8, no ShowInfo (tested with v0.84; v0.852 uses the same loader).'
} elseif ($lane -eq 'B-showinfo') {
    if (Test-Path $showInfoDir) {
        Write-Host 'Loader check: channel B - ShowInfo bundled CSharpLoader (v2.0-dev.7/dev.8 family) + ShowInfo present (tested with v0.84; v0.852 uses the same loader).'
    } else {
        Write-Host 'Loader check: channel B loader (ShowInfo dev7/dev8 bundled CSharpLoader); ShowInfo itself is not installed. Tested family; keep it without official 0.0.8 mixed in. v0.852 uses the same loader.'
    }
} else {
    throw ('Unrecognized/mixed CSharpLoader. Only channel A (official upstream 0.0.8, no ShowInfo) and channel B (ShowInfo v2.0-dev.7/dev.8 bundled CSharpLoader) were tested. version.dll SHA256=' + $versionHash + ' CSharpModBase.dll SHA256=' + $modBaseHash + '. Follow README to replace the loader; do not mix packages. (Advanced: -SkipLoaderCheck only if you accept an untested setup.)')
}

if ($lane -eq 'A-clean' -and (Test-Path (Join-Path $csharpMods 'ShowInfo'))) { throw 'Unsupported mixed setup: official 0.0.8 + ShowInfo.' }
if ($lane -eq 'A-clean' -and (Test-Path (Join-Path $csharpMods 'BossRushV4'))) { throw 'Unsupported extra C# mod detected (BossRushV4). BMWHitbox was tested alone or with ShowInfo dev7/dev8 only.' }
if ($lane -eq 'B-showinfo' -and (Test-Path (Join-Path $csharpMods 'BossRushV4'))) { throw 'Unsupported extra C# mod detected (BossRushV4). The 1stAnniv/山月 integrated packages are NOT supported; use pure ShowInfo v2.0-dev.7/dev.8.' }

$files = @('BMWShapeBridge.dll', 'BMWSpeed.dll', 'main.lua', 'sfx_on.wav', 'sfx_off.wav', 'menu_bg.jpg')
foreach ($f in $files) {
    if (-not (Test-Path (Join-Path $dist $f))) { throw "Missing dist\$f. Build the release or extract the release archive first." }
}

$modDir = Join-Path $csharpMods 'BMWShapeBridge'
$luaDir = Join-Path $ue4ssMods 'BMWNativeObserver\Scripts'
$modsTxt = Join-Path $ue4ssMods 'mods.txt'
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'

if ($DryRun) {
    Write-Host "Game: $GameDir"
    Write-Host "Would install to: $modDir"
    Write-Host "Would install to: $luaDir"
    Write-Host "Would ensure mods.txt entry: BMWNativeObserver : 1"
    return
}

New-Item -ItemType Directory -Force -Path $modDir | Out-Null
New-Item -ItemType Directory -Force -Path $luaDir | Out-Null
foreach ($f in @('BMWShapeBridge.dll', 'BMWSpeed.dll', 'sfx_on.wav', 'sfx_off.wav', 'menu_bg.jpg')) {
    $dst = Join-Path $modDir $f
    if (Test-Path $dst) { Copy-Item -LiteralPath $dst -Destination ($dst + '.bak_' + $stamp) -Force }
    Copy-Item -LiteralPath (Join-Path $dist $f) -Destination $dst -Force
}
$luaDst = Join-Path $luaDir 'main.lua'
if (Test-Path $luaDst) { Copy-Item -LiteralPath $luaDst -Destination ($luaDst + '.bak_' + $stamp) -Force }
Copy-Item -LiteralPath (Join-Path $dist 'main.lua') -Destination $luaDst -Force

# UE4SS only loads a script mod when its name is enabled in mods.txt.
if (Test-Path $modsTxt) {
    $txt = Get-Content -LiteralPath $modsTxt -Raw
    $line = [regex]::Match($txt, '(?im)^\s*BMWNativeObserver\s*:\s*(\d+)\s*$')
    if ($line.Success) {
        if ($line.Groups[1].Value -ne '1') {
            Copy-Item -LiteralPath $modsTxt -Destination ($modsTxt + '.bak_' + $stamp) -Force
            $txt = [regex]::Replace($txt, '(?im)^\s*BMWNativeObserver\s*:\s*\d+\s*$', 'BMWNativeObserver : 1')
            Set-Content -LiteralPath $modsTxt -Value $txt -Encoding ASCII -NoNewline
            Write-Host 'Enabled BMWNativeObserver in mods.txt'
        }
    } else {
        Copy-Item -LiteralPath $modsTxt -Destination ($modsTxt + '.bak_' + $stamp) -Force
        $sep = if ($txt.EndsWith("`n")) { '' } else { "`r`n" }
        $newTxt = $txt + $sep + 'BMWNativeObserver : 1' + "`r`n"
        Set-Content -LiteralPath $modsTxt -Value $newTxt -Encoding ASCII -NoNewline
        Write-Host 'Added BMWNativeObserver : 1 to mods.txt'
    }
} else {
    Write-Warning "mods.txt not found: $modsTxt. Add 'BMWNativeObserver : 1' manually."
}

Write-Host "Installed to: $modDir"
Write-Host "Installed to: $luaDir"
Write-Host 'Start the game, press Ctrl+Num1 to enable detection, then Num2 for 闪身判定框 / Num3 for 攻击判定框.'
