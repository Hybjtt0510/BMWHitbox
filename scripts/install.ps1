param(
    [string]$GameDir = '',
    [switch]$DryRun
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
if (-not (Test-Path (Join-Path $win64 'version.dll'))) {
    Write-Warning 'version.dll is not present in Win64. CSharpLoader may not load until its injector is installed.'
}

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
