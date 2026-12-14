# Multi-player stability and network load test: starts one host and several joining games on this PC (up to 8 players),
# all played by the test bot (--bot), lets them run for a few minutes, then collects a summary from their logs: sync,
# errors, and each game's network load (from its "net:" stats lines, every 10 s while the game runs).
#
#   .\multi-test.ps1 [-Clients 3] [-Minutes 5] [-ModDir "<TABMP folder>"] [-GameDir "<game folder>"]
#                    [-Interval 3] [-Moves] [-Map 5] [-Days 100] [-Infected 2] [-Seed 0] [-Port 27077]
#                    [-Window 640x360] [-NoQuickStart] [-MapScale 1] [-Extra "--some-switch ..."]
#
# -Map is the game's theme code (5 = The Deep Forest, the map every account has; the others must be unlocked on the
# host's account). -Moves: the bots only move soldiers (--bot-moves), every -Interval seconds. The network load test
# with 8 players:
#   .\multi-test.ps1 -Clients 7 -Minutes 1 -Interval 0.5 -Moves -Window 480x270
#
# Players unlike each other: -Lag, -Jitter, -Fps and -TickCost give each joining game its own link (ms added each way,
# plus up to the jitter at random: --net-lag/--net-jitter), frame cap (--fps-cap) and extra tick cost (--tick-cost: a
# CPU-bound PC), as comma lists in client order (a list shorter than the clients repeats); -HostFps caps the host.
# -Realistic is a preset of 7 different players, from a 144 Hz PC next door to a 20 fps laptop across an ocean (see
# $RealisticLag below):
#   .\multi-test.ps1 -Clients 7 -Minutes 2 -Interval 0.5 -Moves -Window 480x270 -Realistic
#
# -ModDir is the TABMP folder (the one with the launcher exe); default: the current folder. -GameDir picks the game
# for every instance (default: the mod folder's own TABMP_gamedir.txt). Each instance gets its own log
# (logs\TABMP_host_woven_H.log, logs\TABMP_join_woven_C1.log, ...). The summary is printed and written to
# logs\multi-test-<time>.txt. Every game closes itself after -Minutes (the host 15 s after the others).
#
# -Reconnect S: S seconds after the first joining game (C1) began playing, it is closed (as a crash would) and started
# again; the summary says whether it came back into the game (the host resyncs it).
#
# Deadlines (a run never hangs): every game must be playing (ticking) within -LoadMinutes of the start; a game whose
# log stops (no stats line for -FrozenSeconds) is frozen; a lost game (GAME OVER) or an unloadable save ends the run
# at once; and the whole run ends -Minutes + 5 minutes after the start at the latest. A run ended by any of these
# takes a picture of every game window first (logs\shot-<time>-<why>-<game>.png) and adds each game's last log lines
# to the summary.
#
# Several copies of the game on one PC are heavy: 1 host + 3 joining games need a fast CPU and about 8 GB of free
# memory. Fewer clients, a smaller -Window or a longer -Interval make it lighter.

param(
    [int]$Clients = 3,
    [double]$Minutes = 5,
    [string]$ModDir = (Get-Location).Path,
    [string]$GameDir = "",
    [double]$Interval = 3,
    [switch]$Moves,
    [int]$Map = 5,
    [int]$Days = 100,
    [int]$Infected = 2,
    [long]$Seed = 0,
    [int]$Port = 27077,
    [string]$Window = "640x360",
    [switch]$NoQuickStart,
    [string]$Save = "",
    [double]$MapScale = 1,
    [string]$Extra = "",
    [string]$Lag = "",
    [string]$Jitter = "",
    [string]$Fps = "",
    [string]$TickCost = "",
    [int]$HostFps = 0,
    [switch]$Realistic,
    [double]$LoadMinutes = 5,
    [int]$FrozenSeconds = 60,
    [int]$Reconnect = 0
)

# -Realistic: one-way lag (ms), jitter (ms), frame cap and extra tick cost (ms) per joining game, C1..C7; the host at
# 60 fps. C5 is the CPU-bound PC: a 25 ms tick on a 25 fps link.
$RealisticLag = "15,40,60,90,120,150,30"
$RealisticJitter = "5,10,15,20,30,40,10"
$RealisticFps = "144,60,45,30,25,60,20"
$RealisticTickCost = "0,0,0,0,25,0,0"
if ($Realistic) {
    if ($Lag -eq "") { $Lag = $RealisticLag }
    if ($Jitter -eq "") { $Jitter = $RealisticJitter }
    if ($Fps -eq "") { $Fps = $RealisticFps }
    if ($TickCost -eq "") { $TickCost = $RealisticTickCost }
    if ($HostFps -eq 0) { $HostFps = 60 }
}

# The i-th (1-based) value of a comma list, repeating a shorter list; 0 for an empty one.
function Pick([string]$list, [int]$i) {
    $v = @($list.Split(",", [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { [int]$_.Trim() })
    if ($v.Count -eq 0) { return 0 }
    return $v[($i - 1) % $v.Count]
}

# Each game's simulated link and frame cap, by instance name.
$profiles = @{ "H" = [pscustomobject]@{ Lag = 0; Jitter = 0; Fps = $HostFps; TickCost = 0 } }
for ($i = 1; $i -le $Clients; $i++) { $profiles["C$i"] = [pscustomobject]@{ Lag = (Pick $Lag $i); Jitter = (Pick $Jitter $i); Fps = (Pick $Fps $i); TickCost = (Pick $TickCost $i) } }
function ProfileText([string]$name) {
    $p = $profiles[$name]
    $link = if ($p.Lag -gt 0 -or $p.Jitter -gt 0) { "lag $($p.Lag)+$($p.Jitter) ms each way" } else { "no added lag" }
    $cap = if ($p.Fps -gt 0) { "$($p.Fps) fps cap" } else { "no fps cap" }
    $cost = if ($p.TickCost -gt 0) { ", tick +$($p.TickCost) ms" } else { "" }
    return "$link, $cap$cost"
}

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "test-common.ps1")
$exe = Join-Path $ModDir "They Are Billions Unofficial Multiplayer Mod.exe"
if (-not (Test-Path $exe)) { throw "The launcher isn't in $ModDir (use -ModDir)." }
if ($Clients -lt 1 -or $Clients -gt 7) { throw "-Clients must be 1 to 7 (8 players at most)." }
$players = $Clients + 1
$logs = Join-Path $ModDir "logs"
$started = Get-Date

# Windows in a grid, left to right, top to bottom.
$w, $h = $Window.Split("x") | ForEach-Object { [int]$_ }
Add-Type -AssemblyName System.Windows.Forms
$area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$cols = [Math]::Max(1, [Math]::Floor($area.Width / ($w + 8)))
function Pos([int]$i) {
    $x = $area.X + ($i % $cols) * ($w + 8)
    $y = $area.Y + [Math]::Floor($i / $cols) * ($h + 32)
    return "$x,$y"
}

function Start-Instance([string]$name, [string[]]$roleArgs, [int]$index) {
    $a = @($roleArgs) + @("--bot", "--bot-minutes", "$Minutes", "--bot-interval", ([string]$Interval).Replace(",", "."),
        "--window", $Window, "--window-pos", (Pos $index), "--instance", $name, "--auto")
    if ($Moves) { $a += "--bot-moves" }
    $p = $profiles[$name]
    if ($p.Lag -gt 0) { $a += @("--net-lag", "$($p.Lag)") }
    if ($p.Jitter -gt 0) { $a += @("--net-jitter", "$($p.Jitter)") }
    if ($p.Fps -gt 0) { $a += @("--fps-cap", "$($p.Fps)") }
    if ($p.TickCost -gt 0) { $a += @("--tick-cost", "$($p.TickCost)") }
    if ($GameDir -ne "") { $a += @("--game-dir", "`"$GameDir`"") }
    if ($Extra -ne "") { $a += $Extra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    Write-Host "Starting $name : $($a -join ' ')"
    return Start-Process -FilePath $exe -ArgumentList $a -WorkingDirectory $ModDir -PassThru
}

if ($Save -ne "") {
    # -Save: the host loads this save (a big late game, for the CPU comparisons) instead of making a new map
    $hostArgs = @("--host", "$Port", "--players", "$players", "--load-save", "`"$Save`"")
} else {
    $hostArgs = @("--host", "$Port", "--players", "$players", "--new-game", "--map", "$Map", "--days", "$Days", "--infected", "$Infected")
    if ($Seed -ne 0) { $hostArgs += @("--seed", "$Seed") }
    if ($MapScale -ne 1) { $hostArgs += @("--map-scale", ([string]$MapScale).Replace(",", ".")) }
    if (-not $NoQuickStart) { $hostArgs += "--quick-start" }
}

# -Save: the game deletes a survival save when the game is lost (a colony overrun in a test), so the save's files are
# kept aside for the run and put back after it: every run starts from the same save.
$saveBackup = $null
if ($Save -ne "") {
    $saveBackup = Join-Path $logs "save-backup"
    Backup-Save $Save $saveBackup
}

$procs = @()
$procs += Start-Instance "H" $hostArgs 0
Start-Sleep -Seconds 8
for ($i = 1; $i -le $Clients; $i++) {
    $procs += Start-Instance "C$i" @("--join", "localhost:$Port") $i
    Start-Sleep -Seconds 3
}

$shots = @()

# Each game's log (by instance name).
$names = @("H") + (1..$Clients | ForEach-Object { "C$_" })
function LogOf([string]$n) {
    $role = if ($n -eq "H") { "host" } else { "join" }
    $f = Get-ChildItem $logs -Filter "TABMP_${role}_*_$n.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($null -eq $f -or $f.LastWriteTime -lt $started) { return $null }
    return $f
}

# The games close themselves after -Minutes once the game has begun; the deadlines above end a run that can't.
$limit = $started.AddMinutes($Minutes + 5)
$loadLimit = $started.AddMinutes($LoadMinutes)
$stopWhy = $null
$stopNote = $null
Write-Host "Waiting for the games to finish (at most until $($limit.ToString('HH:mm:ss')); every game playing by $($loadLimit.ToString('HH:mm:ss')))..."
$playing = @{}
$playingSince = @{}
$reconnectNote = $null
while (($procs | Where-Object { -not $_.HasExited }).Count -gt 0) {
    Start-Sleep -Seconds 5
    $now = Get-Date
    if ($now -ge $limit) { $stopWhy = "deadline"; $stopNote = "the run passed its deadline ($Minutes + 5 minutes)"; break }
    # -Reconnect: C1 is closed once and started again
    if ($Reconnect -gt 0 -and -not $reconnectNote -and $playingSince["C1"] -and ($now - $playingSince["C1"]).TotalSeconds -ge $Reconnect) {
        Write-Host "Reconnect test: closing C1 (PID $($procs[1].Id)) and starting it again"
        Stop-Process -Id $procs[1].Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 5
        $procs[1] = Start-Instance "C1" @("--join", "localhost:$Port") 1
        $reconnectNote = "RECONNECT: C1 closed at $($now.ToString('HH:mm:ss')) and started again"
        $reconnectAt = Get-Date
        $playing["C1"] = $false
        continue
    }
    foreach ($n in $names) {
        $f = LogOf $n
        if ($null -eq $f) { continue }
        $text = Read-Shared $f.FullName
        if ($null -eq $text) { continue }
        if (-not $playing[$n] -and $text -match "stats: logic [1-9][\d.]* ticks/s.*paused=False") { $playing[$n] = $true; if (-not $playingSince[$n]) { $playingSince[$n] = $now } }
        if ($text.Contains("GAME OVER after tick")) { $stopWhy = "game-over"; $stopNote = "the game was lost ($n's log: GAME OVER)" }
        $proc = $procs[[array]::IndexOf($names, $n)]
        $last = Get-LastStamp $text
        if ($last -and -not $proc.HasExited -and ($now - $last).TotalSeconds -gt $FrozenSeconds) {
            $stopWhy = "frozen"; $stopNote = "$n's log stopped $([int]($now - $last).TotalSeconds) s ago (frozen)"
        }
    }
    $zx = Get-ChildItem $logs -Filter "ZXLog_host_*_H.txt" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($zx) {
        $zt = Read-Shared $zx.FullName
        if ($zt -and $zx.LastWriteTime -ge $started -and $zt.Contains("Gamesave Invalid")) { $stopWhy = "save-invalid"; $stopNote = "the host couldn't load the save (Gamesave Invalid)" }
    }
    if (-not $stopWhy -and $now -ge $loadLimit) {
        $notYet = @($names | Where-Object { -not $playing[$_] })
        if ($notYet.Count -gt 0) { $stopWhy = "load-deadline"; $stopNote = "not playing $LoadMinutes minutes after the start: $($notYet -join ', ')" }
    }
    if ($stopWhy) {
        if ($stopWhy -eq "game-over") { Start-Sleep -Seconds 5 }
        break
    }
}
if ($stopWhy) {
    Write-Host "STOPPED: $stopNote"
    $shots = @(Save-Shots $procs $names $stopWhy $logs)
}
$left = $procs | Where-Object { -not $_.HasExited }
foreach ($p in $left) { Write-Host "Closing PID $($p.Id) (still running)"; Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
$saveNote = $null
if ($saveBackup) {
    Start-Sleep -Seconds 1
    $saveNote = Restore-Save $Save $saveBackup
}

# Summary from each instance's log.
$lines = @("TABMP multi-player test, $($started.ToString('yyyy-MM-dd HH:mm:ss')): 1 host + $Clients joining, $Minutes min, bot every ~$Interval s$(if ($Moves) { ' (moves only)' }), map x$MapScale")
$netRows = @()
$problems = 0
if ($stopWhy) {
    $lines += "STOPPED: $stopNote"
    foreach ($s in $shots) { $lines += "  picture: $s" }
    $problems++
}
if ($reconnectNote) {
    # back in the game: C1's new log played again (ticks while unpaused), and the host's log saw it come back
    $c1 = LogOf "C1"
    $c1Text = if ($c1) { Read-Shared $c1.FullName } else { $null }
    $back = $c1Text -and ($c1Text -match "stats: logic [1-9][\d.]* ticks/s.*paused=False")
    $hostLog = LogOf "H"
    $hostText = if ($hostLog) { Read-Shared $hostLog.FullName } else { "" }
    $resyncs = ([regex]::Matches($hostText, "RESYNC #")).Count
    $lines += $reconnectNote + "; " + $(if ($back) { "it came back into the game and played" } else { "it did NOT play again" }) + " (host resyncs: $resyncs)"
    if (-not $back) { $problems++ }
}
foreach ($n in $names) {
    $role = if ($n -eq "H") { "host" } else { "join" }
    $log = Get-ChildItem $logs -Filter "TABMP_${role}_*_$n.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($null -eq $log -or $log.LastWriteTime -lt $started) { $lines += "  ${n}: NO LOG"; $problems++; continue }
    $t = Get-Content $log.FullName
    $desync = ($t | Select-String "\[WRN\].*DESYNC").Count
    $resync = ($t | Select-String "RESYNC #").Count
    $repair = ($t | Select-String "REPAIR:").Count
    $errors = ($t | Select-String "\[ERR\]").Count
    $lost = ($t | Select-String "connection .* lost|disconnected").Count
    $bot = ($t | Select-String "Bot: done").Line
    $ends = $t | Select-String "session ended" | ForEach-Object { $_.Line }
    $matched = ($ends | Where-Object { $_ -match "ALL MATCHED" }).Count
    $lines += ("  {0} ({8}): sessions {1} (all matched {2}), desyncs {3}, repairs {4}, resyncs {5}, errors {6}, connection drops {7}" -f $n, $ends.Count, $matched, $desync, $repair, $resync, $errors, $lost, (ProfileText $n))
    $over = ($t | Select-String "GAME OVER after tick" | Select-Object -First 1).Line
    if ($over) { $lines += "      " + ($over -replace "^.*\] ", "") }
    # how fast the game ran: the median of the stats lines while unpaused and ticking
    $speed = @($t | Select-String "stats: logic ([\d.]+) ticks/s, ([\d.]+) fps,.*tick ([\d.]+) ms avg.*paused=False" | ForEach-Object { $g = $_.Matches[0].Groups; , [double[]]@([double]::Parse($g[1].Value, [Globalization.CultureInfo]::InvariantCulture), [double]::Parse($g[2].Value, [Globalization.CultureInfo]::InvariantCulture), [double]::Parse($g[3].Value, [Globalization.CultureInfo]::InvariantCulture)) } | Where-Object { $_[0] -gt 0 })
    if ($speed.Count -gt 0) {
        $tk = @($speed | ForEach-Object { $_[0] } | Sort-Object); $fp = @($speed | ForEach-Object { $_[1] } | Sort-Object); $tm = @($speed | ForEach-Object { $_[2] } | Sort-Object)
        $lines += ("      speed (median of {0} samples): {1:F1} ticks/s (30 = full speed), {2:F0} fps, tick {3:F1} ms avg" -f $speed.Count, $tk[[int][Math]::Floor($tk.Count / 2)], $fp[[int][Math]::Floor($fp.Count / 2)], $tm[[int][Math]::Floor($tm.Count / 2)])
    }
    # the process's CPU (0.26.0 stats lines: "cpu X of N" logical processors), while unpaused and ticking
    $cpu = @($t | Select-String "stats: logic ([\d.]+) ticks/s.*paused=False.*, cpu ([\d.]+) of" | ForEach-Object { $g = $_.Matches[0].Groups; , [double[]]@([double]::Parse($g[1].Value, [Globalization.CultureInfo]::InvariantCulture), [double]::Parse($g[2].Value, [Globalization.CultureInfo]::InvariantCulture)) } | Where-Object { $_[0] -gt 0 } | ForEach-Object { $_[1] } | Sort-Object)
    if ($cpu.Count -gt 0) {
        $lines += ("      cpu (median of {0} samples): {1:F2} logical processors busy" -f $cpu.Count, $cpu[[int][Math]::Floor($cpu.Count / 2)])
    }
    # 0.26.0: the hint sync's own lines (host: what it sent; joining: what it applied, its corrections), the last ones
    foreach ($what in @("\] hints: (host|joining)", "\] hints: corrections by type", "\] hints: own units taken away")) {
        $hint = ($t | Select-String $what | Select-Object -Last 1).Line
        if ($hint) { $lines += "      " + ($hint -replace "^.*\] hints: ", "hints: ") }
    }
    $end = $ends | Where-Object { $_ -match "frames waiting" } | Select-Object -Last 1
    if ($end -and $end -match "(frames waiting for the other player \d+); (input delay automatic: now [^;]+)?") { $lines += "      " + (@($Matches[1], $Matches[2] | Where-Object { $_ }) -join "; ") }
    if ($bot) { $lines += "      " + ($bot -replace "^.*Bot: ", "bot: ") } else { $lines += "      bot: didn't finish (closed by the script, or never began)"; $problems++ }
    # Network load: the stats lines taken while ticks ran (they have the per-tick part), the median of each value: the
    # last line of a game holds the end-of-game log exchange (hundreds of KB/s for a few seconds), which a mean takes in.
    # one row of 11 numbers per line (the leading comma keeps each row whole in the pipeline)
    $net = @($t | Select-String "net: (\d+) connection\(s\); sent ([\d.]+) msg/s in ([\d.]+) writes/s, ([\d.]+) KB/s; received ([\d.]+) msg/s, ([\d.]+) KB/s; per tick: sent ([\d.]+) msg / (\d+) B in ([\d.]+) writes, received ([\d.]+) msg / (\d+) B" |
        ForEach-Object { $g = $_.Matches[0].Groups; , [double[]](1..11 | ForEach-Object { [double]::Parse($g[$_].Value, [Globalization.CultureInfo]::InvariantCulture) }) })
    if ($net.Count -gt 0) {
        function Median($i) { $v = @($net | ForEach-Object { $_[$i - 1] } | Sort-Object); if ($v.Count % 2) { $v[[int][Math]::Floor($v.Count / 2)] } else { ($v[$v.Count / 2 - 1] + $v[$v.Count / 2]) / 2 } }
        $row = [pscustomobject]@{ Name = $n; Samples = $net.Count; Conns = [int](Median 1); MsgOut = Median 2; WritesOut = Median 3; KBOut = Median 4; MsgIn = Median 5; KBIn = Median 6; MsgOutTick = Median 7; BOutTick = Median 8; WritesTick = Median 9; MsgInTick = Median 10; BInTick = Median 11 }
        $netRows += $row
        $lines += ("      net (median of {0} samples, {1} connection(s)): sent {2:F1} msg/s in {3:F1} writes/s, {4:F2} KB/s; received {5:F1} msg/s, {6:F2} KB/s; per tick sent {7:F1} msg / {8:F0} B in {9:F1} writes, received {10:F1} msg / {11:F0} B" -f $row.Samples, $row.Conns, $row.MsgOut, $row.WritesOut, $row.KBOut, $row.MsgIn, $row.KBIn, $row.MsgOutTick, $row.BOutTick, $row.WritesTick, $row.MsgInTick, $row.BInTick)
    } else { $lines += "      net: no samples while the game ran" }
    foreach ($e in ($t | Select-String "\[ERR\]" | Select-Object -First 3)) { $lines += "      " + $e.Line }
    if ($stopWhy) {
        # what each game was doing when the run was stopped
        $lines += "      last log lines:"
        foreach ($l in ($t | Where-Object { $_ -notmatch "\] (net|stats\+|tick parts): " } | Select-Object -Last 12)) { $lines += "        " + $l }
    }
    $problems += $desync + $errors
}
$clientRows = @($netRows | Where-Object { $_.Name -ne "H" })
$hostRow = $netRows | Where-Object { $_.Name -eq "H" }
if ($hostRow) { $lines += ("NETWORK host: sent {0:F2} KB/s ({1:F1} writes/s), received {2:F2} KB/s; per tick {3:F1} msg / {4:F0} B out to {5} players" -f $hostRow.KBOut, $hostRow.WritesOut, $hostRow.KBIn, $hostRow.MsgOutTick, $hostRow.BOutTick, $Clients) }
if ($clientRows.Count -gt 0) {
    $lines += ("NETWORK each joining game (average of {0}): sent {1:F2} KB/s ({2:F1} writes/s), received {3:F2} KB/s; per tick sent {4:F1} msg / {5:F0} B, received {6:F1} msg / {7:F0} B" -f $clientRows.Count,
        ($clientRows | Measure-Object KBOut -Average).Average, ($clientRows | Measure-Object WritesOut -Average).Average, ($clientRows | Measure-Object KBIn -Average).Average,
        ($clientRows | Measure-Object MsgOutTick -Average).Average, ($clientRows | Measure-Object BOutTick -Average).Average, ($clientRows | Measure-Object MsgInTick -Average).Average, ($clientRows | Measure-Object BInTick -Average).Average)
}
if ($saveNote) { $lines += $saveNote }
$lines += if ($problems -eq 0) { "RESULT: OK" } else { "RESULT: $problems problem(s) - see the logs above" }
$out = Join-Path $logs ("multi-test-" + $started.ToString("yyyyMMdd-HHmmss") + ".txt")
$lines | Set-Content -Path $out -Encoding UTF8
$lines | ForEach-Object { Write-Host $_ }
Write-Host "Summary written to $out"
