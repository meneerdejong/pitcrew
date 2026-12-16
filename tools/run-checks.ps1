# Builds and runs the app's self-checking tools with one command and says which fail. The tools here need no game, no wheel,
# no network and none of the player's own data. Left out on purpose: track-limits-test (can install game parts and download a
# file) and ai-provider-test, experiment-sim, proef-run (read the owner's own database). Windows PowerShell 5.1, from any folder:
#   powershell -ExecutionPolicy Bypass -File tools\run-checks.ps1
#   powershell -ExecutionPolicy Bypass -File tools\run-checks.ps1 -Only grip-test,modes-sim
# A tool that checks only when told to is listed as "tool:argument" (talkback-sim:--check).
param([string[]]$Only, [int]$TimeoutSeconds = 240)

# talkback-sim was not in this list until 11 November 2026, and its --engine check had been failing unseen since Speak
# got a fourth argument. csp-replay-test listens on 127.0.0.1:4581 for a moment, the port of PitCrew's app in Assetto
# Corsa: it fails ("receiver starts") while PitCrew itself is running with Assetto Corsa as the game.
$tools = 'modes-sim','replay-coaching-test','drift-sim','beamng-test','native-replay-reader-test','voice-rooms-test',
         'grip-test','limit-test','rally-reader-test','practice-sim','replay-presentation-test','ac-replay-test',
         'cloud-session-test','loc-test','layout-test','sync-safety-test','talkback-sim:--check','talkback-sim:--engine',
         'csp-replay-test','reference-sync-test','sipsorcery-fix-test','combined-lap-test','lost-laps-test','brake-trainer-test'
if ($Only) { $tools = $Only }

$root = Split-Path -Parent $PSCommandPath
$logs = Join-Path $env:TEMP 'pitcrew-run-checks'
New-Item -ItemType Directory -Force $logs | Out-Null
$results = @()
foreach ($entry in $tools) {
    $folder, $toolArgument = $entry -split ':', 2
    $tool = $entry -replace ':--', ' '
    $project = Get-ChildItem (Join-Path $root $folder) -Filter *.csproj -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    $log = Join-Path $logs "$($entry -replace '[:\s]', '_').log"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    if (-not $project) { $results += [pscustomobject]@{ Tool = $tool; Result = 'NO PROJECT'; Seconds = 0; Last = '' }; continue }
    $arguments = @('run', '--project', "`"$($project.FullName)`"", '-c', 'Debug')
    if ($toolArgument) { $arguments += @('--', $toolArgument) }
    $process = Start-Process dotnet -ArgumentList $arguments -NoNewWindow -PassThru `
        -WorkingDirectory (Split-Path -Parent $root) -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $handle = $process.Handle   # keeps the exit code readable after the process ended
    if ($process.WaitForExit($TimeoutSeconds * 1000)) { $result = if ($process.ExitCode -eq 0) { 'ok' } else { "FAIL ($($process.ExitCode))" } }
    else { Stop-Process -Id $process.Id -Force; $result = 'TIMEOUT' }
    $last = Get-Content $log -Tail 1 -ErrorAction SilentlyContinue
    $results += [pscustomobject]@{ Tool = $tool; Result = $result; Seconds = [int]$clock.Elapsed.TotalSeconds; Last = "$last" }
    Write-Host ('{0,-28} {1,-10} {2,4} s  {3}' -f $tool, $result, [int]$clock.Elapsed.TotalSeconds, ("$last" -replace '^(.{0,70}).*', '$1'))
}
$bad = @($results | Where-Object { $_.Result -ne 'ok' })
Write-Host ''
Write-Host "$($results.Count - $bad.Count) of $($results.Count) passed. Logs: $logs"
if ($bad.Count -gt 0) { exit 1 }
