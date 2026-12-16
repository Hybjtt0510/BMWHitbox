param(
    [string]$GameDir = '',
    [string]$RefDir = '',
    [switch]$SkipVerify
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Find-GameDir {
    param([string]$Requested)
    if ($Requested) {
        if (Test-Path (Join-Path $Requested 'b1\Binaries\Win64\CSharpLoader\CSharpModBase.dll')) {
            return (Resolve-Path $Requested).Path
        }
        throw "GameDir does not look like a Black Myth: Wukong install (CSharpLoader/CSharpModBase.dll missing): $Requested"
    }
    if ($env:B1_GAME_DIR -and (Test-Path (Join-Path $env:B1_GAME_DIR 'b1\Binaries\Win64\CSharpLoader\CSharpModBase.dll'))) {
        return (Resolve-Path $env:B1_GAME_DIR).Path
    }
    $candidates = New-Object System.Collections.ArrayList
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        if ($steam) {
            [void]$candidates.Add((Join-Path $steam 'steamapps\common\BlackMythWukong'))
            $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
            if (Test-Path $vdf) {
                $txt = Get-Content $vdf -Raw
                foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                    $p = $m.Groups[1].Value -replace '\\\\', '\'
                    [void]$candidates.Add((Join-Path $p 'steamapps\common\BlackMythWukong'))
                }
            }
        }
    } catch { }
    [void]$candidates.Add('C:\Program Files (x86)\Steam\steamapps\common\BlackMythWukong')
    [void]$candidates.Add('D:\Steam\steamapps\common\BlackMythWukong')
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c 'b1\Binaries\Win64\CSharpLoader\CSharpModBase.dll')) {
            return (Resolve-Path $c).Path
        }
    }
    throw 'Cannot find the game directory. Pass -GameDir "D:\Steam\steamapps\common\BlackMythWukong" (or set B1_GAME_DIR).'
}

function Find-VcVars {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($vs) {
            $p = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
            if (Test-Path $p) { return $p }
        }
    }
    foreach ($p in @(
        'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat',
        'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat',
        'C:\Program Files (x86)\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat',
        'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat'
    )) {
        if (Test-Path $p) { return $p }
    }
    throw 'vcvars64.bat not found. Install Visual Studio Build Tools with the C++ workload.'
}

$GameDir = Find-GameDir $GameDir
if (-not $RefDir) { $RefDir = Join-Path $root 'refs' }
$RefDir = (Resolve-Path $RefDir).Path
$vcvars = Find-VcVars
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }

$requiredRefs = @(
    'UnrealEngine.dll', 'UnrealEngine.Runtime.dll', 'b1.Native.dll', 'BtlSvr.Main.dll',
    'B1UI_GSE.Script.dll', 'b1.NativePlugins.dll', 'GSE.ProtobufDB.dll'
)
foreach ($name in $requiredRefs) {
    $p = Join-Path $RefDir $name
    if (-not (Test-Path $p)) { throw "Missing reference assembly: $p" }
}

$csharpLoaderDir = Join-Path $GameDir 'b1\Binaries\Win64\CSharpLoader'
$csharpModBase = Join-Path $csharpLoaderDir 'CSharpModBase.dll'
if (-not (Test-Path $csharpModBase)) { throw "Missing CSharpModBase.dll: $csharpModBase" }

$dist = Join-Path $root 'dist'
if (Test-Path $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
New-Item -ItemType Directory -Path $dist | Out-Null
$tmp = Join-Path $env:TEMP ('bmwhitbox_build_' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null

try {
    # Native QPC speed hook.
    $nativeSrc = Join-Path $root 'src\Speed\BMWSpeed.cpp'
    $nativeOut = Join-Path $dist 'BMWSpeed.dll'
    $cl = 'cd /d "' + $tmp + '" && call "' + $vcvars + '" >nul && cl /nologo /LD /O2 /MT /EHsc "' + $nativeSrc + '" /Fe:"' + $nativeOut + '"'
    cmd.exe /c $cl
    if ($LASTEXITCODE -ne 0) { throw "Native build failed: $LASTEXITCODE" }
    foreach ($junk in @('BMWSpeed.lib', 'BMWSpeed.exp', 'BMWSpeed.obj')) {
        $p = Join-Path $dist $junk
        if (Test-Path $p) { Remove-Item -LiteralPath $p -Force }
    }

    # Managed mod DLL.
    $shapeDir = Join-Path $root 'src\ShapeBridge'
    $shapeOut = Join-Path $tmp 'BMWShapeBridge.dll'
    $cscArgs = @('/nologo', '/target:library', '/optimize+', ('/out:' + $shapeOut),
        ('/r:' + $csharpModBase),
        ('/r:' + (Join-Path $RefDir 'UnrealEngine.dll')),
        ('/r:' + (Join-Path $RefDir 'UnrealEngine.Runtime.dll')),
        ('/r:' + (Join-Path $RefDir 'b1.Native.dll')),
        ('/r:' + (Join-Path $RefDir 'BtlSvr.Main.dll')),
        ('/r:' + (Join-Path $RefDir 'B1UI_GSE.Script.dll')),
        ('/r:' + (Join-Path $RefDir 'b1.NativePlugins.dll')),
        ('/r:' + (Join-Path $RefDir 'GSE.ProtobufDB.dll')),
        '/r:System.Drawing.dll',
        (Join-Path $shapeDir 'HitboxWidgetFactory.cs'),
        (Join-Path $shapeDir 'TrainerMenu.cs'),
        (Join-Path $shapeDir 'NativeSpeed.cs'),
        (Join-Path $shapeDir 'BMWShapeBridge.cs'))
    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) { throw "C# build failed: $LASTEXITCODE" }
    Copy-Item -LiteralPath $shapeOut -Destination (Join-Path $dist 'BMWShapeBridge.dll') -Force

    Copy-Item -LiteralPath (Join-Path $shapeDir 'main.lua') -Destination (Join-Path $dist 'main.lua') -Force
    foreach ($name in @('sfx_on.wav', 'sfx_off.wav')) {
        Copy-Item -LiteralPath (Join-Path $root ('assets\' + $name)) -Destination (Join-Path $dist $name) -Force
    }
    Copy-Item -LiteralPath (Join-Path $root 'assets\menu_bg.jpg') -Destination (Join-Path $dist 'menu_bg.jpg') -Force

    if (-not $SkipVerify) {
        $verifySrc = Join-Path $root 'src\VerifyBindings\VerifyBindings.cs'
        $verifyExe = Join-Path $tmp 'VerifyBindings.exe'
        & $csc /nologo /target:exe /optimize+ ('/out:' + $verifyExe) $verifySrc
        if ($LASTEXITCODE -ne 0) { throw "VerifyBindings build failed: $LASTEXITCODE" }
        & $verifyExe (Join-Path $dist 'BMWShapeBridge.dll') $RefDir $csharpLoaderDir
        if ($LASTEXITCODE -ne 0) { throw "VerifyBindings failed: $LASTEXITCODE" }
    }
}
finally {
    if (Test-Path $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "Built dist: $dist"
Get-ChildItem -LiteralPath $dist -File | Sort-Object Name | ForEach-Object {
    Write-Host ("  {0}  {1}" -f $_.Name, $_.Length)
}
