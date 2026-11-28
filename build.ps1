param(
    [string]$GameDir = $env:CS1_GAME_DIR,
    [switch]$Deploy
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = "D:\SteamLibrary\steamapps\common\Cities_Skylines"
}

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "Cannot find C# compiler at $csc"
}

$managed = Join-Path $GameDir "Cities_Data\Managed"
if (-not (Test-Path $managed)) {
    throw "Cannot find Cities: Skylines Managed directory at $managed. Pass -GameDir or set CS1_GAME_DIR."
}

$outDir = Join-Path $PSScriptRoot "build"
if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir | Out-Null
}
$outDll = Join-Path $outDir "StrategyBuilderExtMod.dll"

$sources = @(
    "ZonePlanner.cs",
    "BuildingPlacer.cs",
    "BuilderActions.cs",
    "BridgeRegistrar.cs",
    "ModInfo.cs"
) | ForEach-Object { Join-Path $PSScriptRoot $_ }

$fx20 = "C:\Windows\Microsoft.NET\Framework64\v2.0.50727"
$sysCoreCandidates = @(
    "C:\Windows\assembly\GAC_MSIL\System.Core\3.5.0.0__b77a5c561934e089\System.Core.dll",
    "$managed\System.Core.dll"
)
$sysCore = $sysCoreCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

$argsList = @(
    "/nologo",
    "/noconfig",
    "/nostdlib+",
    "/nowin32manifest",
    "/target:library",
    "/optimize+",
    "/langversion:3",
    "/out:$outDll",
    "/r:$fx20\mscorlib.dll",
    "/r:$fx20\System.dll",
    "/r:$sysCore",
    "/r:$managed\ICities.dll",
    "/r:$managed\UnityEngine.dll",
    "/r:$managed\ColossalManaged.dll",
    "/r:$managed\Assembly-CSharp.dll"
) + $sources

Write-Host "Compiling StrategyBuilderExtMod.dll against $managed ..."
& $csc @argsList
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}

Write-Host "Build succeeded: $outDll"

if ($Deploy) {
    $modDir = Join-Path $env:LOCALAPPDATA "Colossal Order\Cities_Skylines\Addons\Mods\StrategyBuilderExtMod"
    if (-not (Test-Path $modDir)) {
        New-Item -ItemType Directory -Path $modDir | Out-Null
    }
    Copy-Item -Path $outDll -Destination (Join-Path $modDir "StrategyBuilderExtMod.dll") -Force
    Write-Host "Deployed to: $modDir\StrategyBuilderExtMod.dll"
}
