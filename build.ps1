# Builds CoopMod.dll against the game's own Mono assemblies, then patches + deploys into the game.
param([string]$Game = "D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong\SRHK_Data\Managed", [switch]$NoDeploy, [switch]$Launcher)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$out = Join-Path $root "out"; New-Item -ItemType Directory -Force $out | Out-Null
$csc = (Get-ChildItem "C:\Program Files\dotnet\sdk\*\Roslyn\bincore\csc.dll" | Select -Last 1).FullName
$dll = Join-Path $out "CoopMod.dll"
$refs = "mscorlib","System","System.Core","UnityEngine" | % { "/r:`"$Game\$_.dll`"" }
$srcs = Get-ChildItem (Join-Path $root "src") -Filter *.cs | % { $_.FullName }
& dotnet $csc /nologo /noconfig /nostdlib+ /target:library /optimize+ /langversion:7.3 /out:$dll @refs @srcs
if ($LASTEXITCODE) { throw "csc failed" }
if ($Launcher) {   # single exe (carries CoopMod.dll + the patcher) -> out\launcher\ShadowrunCoopLauncher.exe
    & dotnet publish (Join-Path $root "launcher") -c Release -o (Join-Path $out "launcher") -v q
    if ($LASTEXITCODE) { throw "launcher publish failed" }
}
if ($NoDeploy) { return }
& dotnet run --project (Join-Path $root "patcher") -c Release -- $Game $dll
if ($LASTEXITCODE) { throw "patcher failed" }
