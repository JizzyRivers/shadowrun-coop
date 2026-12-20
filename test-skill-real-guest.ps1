# Two-instance sync test: host + guest both start the campaign; host walks player zero around; guest should replay + checksums match.
# usage: .\test-sync.ps1 [-Campaign dms|df|hk] [-Seconds 150]
param([ValidateSet("dms","df","hk")][string]$Campaign = "dms", [int]$Seconds = 140)
$ErrorActionPreference = "Stop"
$game = "D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong"; $data = "$game\SRHK_Data"
Remove-Item "$data\coop.log","$data\coop_shot_*.png" -ErrorAction SilentlyContinue
$common = @("-screen-fullscreen","0","-screen-width","800","-screen-height","450","-coop-launch",$Campaign)
$h = Start-Process "$game\SRHK.exe" -ArgumentList ($common + @("-coop-host","27055","-coop-name","Host","-coop-convo-guest","-coop-startscene","c03-s1_barrens","-coop-convo-pick","6bccb631306434381500672c","-coop-convo-stat","Skill_Etq_Security:1","-coop-convo-choose","4")) -WorkingDirectory $game -PassThru
# stagger: wait until the host is in the campaign scene so the two instances don't fight over CPU/disk while loading
$sw0 = [Diagnostics.Stopwatch]::StartNew()
while ($sw0.Elapsed.TotalSeconds -lt 240 -and -not $h.HasExited) {
    if ((Get-Content "$data\coop.log" -ErrorAction SilentlyContinue | Select-String "BlankScene").Count -gt 0) { break }
    Start-Sleep 2
}
"host in scene after $([int]$sw0.Elapsed.TotalSeconds)s; starting guest"
$g = Start-Process "$game\SRHK.exe" -ArgumentList ($common + @("-coop-join","127.0.0.1","27055","-coop-name","Guest","-coop-convo-guest","-coop-startscene","c03-s1_barrens","-coop-convo-pick","6bccb631306434381500672c","-coop-convo-stat","Skill_Etq_Security:1","-coop-convo-choose","4")) -WorkingDirectory $game -PassThru
"host pid $($h.Id)  guest pid $($g.Id); running $Seconds s"
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt $Seconds -and -not $h.HasExited -and -not $g.HasExited) { Start-Sleep 2 }
foreach ($p in $h,$g) { if ($p.HasExited) { "pid $($p.Id) EXITED early, code $($p.ExitCode)" } else { Stop-Process -Id $p.Id } }
"--- coop.log (sync-relevant)"
Get-Content "$data\coop.log" | Select-String "SKILLPROBE|CONVO|conversation|blocked|POP|INT|CVS|connected|seed|both peers|TEST|send |replay|SYNC|DESYNC|mine :|peer :|failed|missing|level loaded|confirm" | % { $_.Line }
"--- unity log: exceptions"
Select-String -Path "$data\output_log.txt" -Pattern "Exception" | Select -First 10 | % { $_.Line.Trim() }
