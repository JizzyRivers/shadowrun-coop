# Two-instance sync test: host + guest both start the campaign; host walks player zero around; guest should replay + checksums match.
# usage: .\test-sync.ps1 [-Campaign dms|df|hk] [-Seconds 150]
param([ValidateSet("dms","df","hk")][string]$Campaign = "dms", [int]$Seconds = 170)
$ErrorActionPreference = "Stop"
$game = "D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong"; $data = "$game\SRHK_Data"
Remove-Item "$data\coop.log","$data\coop_shot_*.png" -ErrorAction SilentlyContinue
$common = @("-screen-fullscreen","0","-screen-width","800","-screen-height","450","-coop-launch",$Campaign)
$hLog="$data\log_host.txt"; $gLog="$data\log_guest.txt"
$h = Start-Process "$game\SRHK.exe" -ArgumentList ($common + @("-coop-host","27055","-coop-name","Host","-coop-gun",'"pi 1 fichetti security 500"',"-coop-combat","-coop-startscene","c06-s2_aptstopfloor")) -WorkingDirectory $game -PassThru
# stagger: wait until the host is in the campaign scene so the two instances don't fight over CPU/disk while loading
$sw0 = [Diagnostics.Stopwatch]::StartNew()
while ($sw0.Elapsed.TotalSeconds -lt 240 -and -not $h.HasExited) {
    if ((Get-Content "$data\coop.log" -ErrorAction SilentlyContinue | Select-String "BlankScene").Count -gt 0) { break }
    Start-Sleep 2
}
"host in scene after $([int]$sw0.Elapsed.TotalSeconds)s; starting guest"
$g = Start-Process "$game\SRHK.exe" -ArgumentList ($common + @("-coop-join","127.0.0.1","27055","-coop-name","Guest","-coop-startscene","c06-s2_aptstopfloor","-coop-gun",'"pi 1 fichetti security 500"',"-coop-combat")) -WorkingDirectory $game -PassThru
"host pid $($h.Id)  guest pid $($g.Id); running $Seconds s"
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt $Seconds -and -not $h.HasExited -and -not $g.HasExited) { Start-Sleep 2 }
foreach ($p in $h,$g) { if ($p.HasExited) { "pid $($p.Id) EXITED early, code $($p.ExitCode)" } else { Stop-Process -Id $p.Id } }
"--- coop.log (sync-relevant)"
Get-Content "$data\coop.log" | Select-String "COMBAT|scene|companion|blocked|connected|seed|both peers|TEST|send |replay|SYNC|DESYNC|mine :|peer :|failed|missing|level loaded|confirm" | % { $_.Line }
"--- unity log: exceptions"
Select-String -Path "$data\output_log.txt" -Pattern "Exception" | Select -First 10 | % { $_.Line.Trim() }
