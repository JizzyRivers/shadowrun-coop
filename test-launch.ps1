# Launch-tests an imported campaign in Hong Kong: starts the game, auto-starts the campaign via the mod, collects logs + screenshots.
# usage: .\test-launch.ps1 -Campaign dms|df|hk [-Seconds 120] [-DefaultChar]
param([Parameter(Mandatory)][ValidateSet("dms","df","hk")][string]$Campaign, [int]$Seconds = 120, [switch]$DefaultChar)
$ErrorActionPreference = "Stop"
$game = "D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong"; $data = "$game\SRHK_Data"
Remove-Item "$data\coop.log","$data\coop_shot_*.png" -ErrorAction SilentlyContinue
$args_ = @("-screen-fullscreen","0","-screen-width","1280","-screen-height","720","-coop-launch",$Campaign); if ($DefaultChar) { $args_ += "-coop-defaultchar" }
$p = Start-Process "$game\SRHK.exe" -ArgumentList $args_ -WorkingDirectory $game -PassThru
"pid $($p.Id); waiting $Seconds s"
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt $Seconds -and -not $p.HasExited) { Start-Sleep 2 }
if ($p.HasExited) { "GAME EXITED early, code $($p.ExitCode)" } else { Stop-Process -Id $p.Id; "stopped game pid $($p.Id)" }
"--- coop.log"; Get-Content "$data\coop.log" -ErrorAction SilentlyContinue
"--- unity log: errors/exceptions"; Select-String -Path "$data\output_log.txt" -Pattern "Exception|ERROR|\[ERROR\]|Failed|Cannot|Unable|NullReference|Missing" | Select -First 40 | % { $_.Line.Trim() }
"--- screenshots"; Get-ChildItem "$data\coop_shot_*.png" -ErrorAction SilentlyContinue | % { $_.FullName }
