# Patches an installed Shadowrun Hong Kong with the co-op mod (from a release zip or the repo).
# usage: .\install.ps1 [-Game "D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong"]
param([string]$Game = "D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong")
$ErrorActionPreference = "Stop"
$managed = Join-Path $Game "SRHK_Data\Managed"
if (-not (Test-Path "$managed\Assembly-CSharp.dll")) { throw "no Assembly-CSharp.dll in $managed - pass -Game <folder with SRHK.exe>" }
$dll = Join-Path $PSScriptRoot "CoopMod.dll"
$patcher = Join-Path $PSScriptRoot "patcher\Patcher.dll"
& dotnet $patcher $managed $dll
if ($LASTEXITCODE) { throw "patcher failed" }
"done. run SRHK.exe -coop-host 27055  /  SRHK.exe -coop-join <ip> 27055  (or F10 in game). originals are kept as .orig next to the patched files."
