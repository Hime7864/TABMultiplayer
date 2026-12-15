# Multi-player stability and network load test: starts one host and several joining games on this PC (up to 8 players),
# all played by the test bot (--bot), lets them run for a few minutes, then collects a summary from their logs: sync,
# errors, and each game's network load (from its "net:" stats lines, every 10 s while the game runs).
#
#   .\multi-test.ps1 [-Clients 3] [-Minutes 5] [-ModDir "<TABMP folder>"] [-GameDir "<game folder>"]
#                    [-Interval 3] [-Moves] [-Map 5] [-Days 100] [-Infected 2] [-Seed 0] [-Port 27077]
#                    [-Window 640x360] [-NoQuickStart] [-MapScale 1] [-TickRate 30] [-Extra "--some-switch ..."]
#
# -Map is the game's theme code (5 = The Deep Forest, the map every account has; the others must be unlocked on the
# host's account). -TickRate: the host's tick rate (--tick-rate, 12 to 120; every game runs the host's). -Moves: the
# bots only move soldiers (--bot-moves), every -Interval seconds. The network load test with 8 players:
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
# logs\multi-test-<time>.txt. Every game closes itself after -Minutes (a party host gets 15 s extra).
#
# -ClientExtra: switches for just the joining games, e.g. "--no-async-physics --no-client-sim" to compare modes.
# -RepairAt N: force a single desync in C1 after tick N. Require a verified two-player repair and continued
# checksum agreement, not a full reload. Ordinary runs reject repairs, desyncs and unexpected resyncs.
#
# -Reconnect S: S seconds after the first joining game (C1) began playing, it is closed (as a crash would) and started
# again; the summary says whether it came back into the game (the host resyncs it).
#
# Deadlines (a run never hangs): every game must be playing (ticking) within -LoadMinutes of the start; a silent log
# or a main-thread freeze longer than -FrozenSeconds fails the run, even if frames resume. A lost game (GAME OVER)
# or an unloadable save ends the run at once; the whole run ends after -Minutes + 5 minutes at most. A run ended by these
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
    [int]$TickRate = 30,
    [string]$Extra = "",
    [string]$ClientExtra = "",
    [int]$RepairAt = -1,
    [string]$Lag = "",
    [string]$Jitter = "",
    [string]$Fps = "",
    [string]$TickCost = "",
    [int]$HostFps = 0,
    [switch]$Realistic,
    # Capture each game window once during play, e.g. to compare renderers without including this in performance runs.
    [switch]$CapturePlay,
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
if ($RepairAt -ge 0 -and ($Clients -ne 1 -or $Reconnect -gt 0)) { throw "-RepairAt requires one client and no reconnect." }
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

function Start-Instance([string]$name, [string[]]$roleArgs, [int]$index, [double]$runMinutes = $Minutes) {
    $a = @($roleArgs) + @("--bot", "--bot-minutes", ([string]$runMinutes).Replace(",", "."), "--bot-interval", ([string]$Interval).Replace(",", "."),
        "--window", $Window, "--window-pos", (Pos $index), "--instance", $name, "--auto")
    if ($Moves) { $a += "--bot-moves" }
    $p = $profiles[$name]
    if ($p.Lag -gt 0) { $a += @("--net-lag", "$($p.Lag)") }
    if ($p.Jitter -gt 0) { $a += @("--net-jitter", "$($p.Jitter)") }
    if ($p.Fps -gt 0) { $a += @("--fps-cap", "$($p.Fps)") }
    if ($p.TickCost -gt 0) { $a += @("--tick-cost", "$($p.TickCost)") }
    if ($GameDir -ne "") { $a += @("--game-dir", "`"$GameDir`"") }
    if ($Extra -ne "") { $a += $Extra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    if ($index -gt 0 -and $ClientExtra) { $a += $ClientExtra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    if ($index -eq 1 -and $RepairAt -ge 0) { $a += @("--test-desync", "$RepairAt") }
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
if ($TickRate -ne 30) { $hostArgs += @("--tick-rate", "$TickRate") }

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

# The diagnostics thread keeps writing stats even when the game thread stops drawing frames. The watchdog
# reports how long it had already been stuck when noticed, and the full duration if it subsequently recovers.
$freezeLine = '(?m)^\d\d:\d\d:\d\d\.\d{3} \[WRN\] \[T\d+\] Freeze(?: over)?: the main thread .+'
function Get-LongFreeze([string[]]$warnings, [datetime]$until) {
    $since = $null
    foreach ($line in $warnings) {
        if ($line -match "has run no frame for (\d+) s") {
            $since = (Get-LastStamp $line).AddSeconds(-[int]$Matches[1])
        } elseif ($line -match "was stuck for (\d+(?:[.,]\d+)?) s") {
            $since = $null
            $seconds = [double]$Matches[1].Replace(",", ".")
            if ($seconds -gt $FrozenSeconds) { return $seconds }
        }
    }
    if ($since -and ($until - $since).TotalSeconds -gt $FrozenSeconds) { return ($until - $since).TotalSeconds }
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
        $before = LogOf "C1"
        if ($procs[1].HasExited -or !$before) { $stopWhy = "reconnect"; $stopNote = "C1 exited before the restart"; break }
        $procs[1].Kill()
        if (!$procs[1].WaitForExit(5000)) { $stopWhy = "reconnect"; $stopNote = "C1 did not exit"; break }
        Move-Item -LiteralPath $before.FullName -Destination ($before.FullName + "." + $started.Ticks + ".before")
        # The other bots resume their clocks; allow for the partial 10s stats interval before we first saw C1.
        $remaining = [Math]::Max(0.25, $Minutes - (($now - $playingSince["C1"]).TotalSeconds + 8) / 60.0)
        $procs[1] = Start-Instance "C1" @("--join", "localhost:$Port") 1 $remaining
        $reconnectNote = "RECONNECT: C1 closed at $($now.ToString('HH:mm:ss')) and started again"
        $reconnectAt = Get-Date
        $loadLimit = $reconnectAt.AddMinutes($LoadMinutes)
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
        if ($text -match "Start state rejected:|Startup failed|The host refused:") { $stopWhy = "start-failed"; $stopNote = "$n failed to start or verify the session" }
        $proc = $procs[[array]::IndexOf($names, $n)]
        if ($proc.HasExited -and !$playing[$n] -and $text -notmatch "Bot: done") {
            $stopWhy = "early-exit"; $stopNote = "$n exited before the first active tick sample (code $($proc.ExitCode))"
        }
        $last = Get-LastStamp $text
        if ($last -and -not $proc.HasExited -and ($now - $last).TotalSeconds -gt $FrozenSeconds) {
            $stopWhy = "frozen"; $stopNote = "$n's log stopped $([int]($now - $last).TotalSeconds) s ago (frozen)"
        }
        if (-not $proc.HasExited -and $text.Contains("Freeze:")) {
            $stuck = Get-LongFreeze ([regex]::Matches($text, $freezeLine).Value) $now
            if ($stuck) { $stopWhy = "frozen"; $stopNote = "$n's main thread ran no frame for $([Math]::Round($stuck, 1)) s" }
        }
    }
    $zx = Get-ChildItem $logs -Filter "ZXLog_host_*_H.txt" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($zx) {
        $zt = Read-Shared $zx.FullName
        if ($zt -and $zx.LastWriteTime -ge $started -and $zt.Contains("Gamesave Invalid")) { $stopWhy = "save-invalid"; $stopNote = "the host couldn't load the save (Gamesave Invalid)" }
    }
    if ($CapturePlay -and !$stopWhy -and $playing.Count -eq $names.Count -and !$playing.ContainsValue($false)) {
        $CapturePlay = $false
        for ($i = 0; $i -lt $names.Count; $i++) {
            $p = $procs[$i]
            $p.Refresh()
            $bmp = [TabmpShot]::Window($p.MainWindowHandle)
            if (!$bmp) { $stopWhy = "capture"; $stopNote = "couldn't capture $($names[$i])"; break }
            try {
                $file = Join-Path $logs "playing-$($names[$i]).png"
                $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png)
                Write-Host "Picture: $file"
            } finally { $bmp.Dispose() }
        }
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

function Median($rows, [int]$column) {
    $values = @($rows | ForEach-Object { $_[$column] } | Sort-Object)
    $middle = $values.Count -shr 1
    if ($values.Count % 2) { return $values[$middle] }
    return ($values[$middle - 1] + $values[$middle]) * 0.5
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
if ($Reconnect -gt 0 -and !$reconnectNote) {
    $lines += "FAIL: reconnect was requested but no client was restarted"
    $problems++
}
if ($reconnectNote) {
    # Never count ticks from the first process or a second session with no checksums.
    $c1 = LogOf "C1"
    $c1Text = if ($c1) { Read-Shared $c1.FullName } else { $null }
    $back = $c1Text -and $c1Text -match "session ended .*: [1-9]\d* ticks compared, ALL MATCHED" -and $c1Text -match "Bot: done"
    $hostLog = LogOf "H"
    $hostText = if ($hostLog) { Read-Shared $hostLog.FullName } else { "" }
    $resyncs = ([regex]::Matches($hostText, "RESYNC #")).Count
    $lines += $reconnectNote + "; " + $(if ($back) { "it came back into the game and played" } else { "it did NOT play again" }) + " (host resyncs: $resyncs)"
    $hostSessions = ([regex]::Matches($hostText, "session ended .*: [1-9]\d* ticks compared, ALL MATCHED")).Count
    if (-not $back -or $resyncs -ne 1 -or $hostSessions -ne 2) { $problems++ }
}
foreach ($n in $names) {
    $role = if ($n -eq "H") { "host" } else { "join" }
    $log = Get-ChildItem $logs -Filter "TABMP_${role}_*_$n.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($null -eq $log -or $log.LastWriteTime -lt $started) { $lines += "  ${n}: NO LOG"; $problems++; continue }
    $t = Get-Content $log.FullName
    # Count the mismatch itself, not the RPC dump that logs its filename on a second warning line.
    $desync = ($t | Select-String "\[WRN\].*Co-op: DESYNC:" -CaseSensitive).Count
    $resync = ($t | Select-String "RESYNC #").Count
    $repair = ($t | Select-String "Co-op: REPAIR:" -CaseSensitive).Count
    $errors = ($t | Select-String "\[ERR\]").Count
    $lost = ($t | Select-String "Co-op: (?:the connection to the other player was lost|.+ the connection was lost)").Count
    if ($Reconnect -eq 0 -or $n -ne "H") { $problems += $lost }
    $bot = ($t | Select-String "Bot: done").Line
    $ends = @($t | Select-String "session ended .* ticks compared," | ForEach-Object { $_.Line })
    $matched = @($ends | Where-Object { $_ -match ": [1-9]\d* ticks compared, ALL MATCHED" }).Count
    $lines += ("  {0} ({8}): sessions {1} (all matched {2}), desyncs {3}, repairs {4}, resyncs {5}, errors {6}, connection drops {7}" -f $n, $ends.Count, $matched, $desync, $repair, $resync, $errors, $lost, (ProfileText $n))
    # A bot can wake up past its wall-clock deadline and exit between polls with all earlier checksums matched.
    if (!$stopWhy) {
        $stuck = Get-LongFreeze ($t -match $freezeLine) $log.LastWriteTime
        if ($stuck) { $lines += "      FAIL: main thread ran no frame for $([Math]::Round($stuck, 1)) s"; $problems++ }
    }
    $over = ($t | Select-String "GAME OVER after tick" | Select-Object -First 1).Line
    if ($over) { $lines += "      " + ($over -replace "^.*\] ", "") }
    # how fast the game ran: the median of the stats lines while unpaused and ticking
    $speed = @($t | Select-String "stats: logic ([\d.]+) ticks/s, ([\d.]+) fps,.*tick ([\d.]+) ms avg.*paused=False" | ForEach-Object { $g = $_.Matches[0].Groups; , [double[]]@([double]::Parse($g[1].Value, [Globalization.CultureInfo]::InvariantCulture), [double]::Parse($g[2].Value, [Globalization.CultureInfo]::InvariantCulture), [double]::Parse($g[3].Value, [Globalization.CultureInfo]::InvariantCulture)) } | Where-Object { $_[0] -gt 0 })
    if ($speed.Count -gt 0) {
        $lines += ("      speed (median of {0} samples): {1:F1} ticks/s ({4} = full speed), {2:F0} fps, tick {3:F1} ms avg" -f $speed.Count, (Median $speed 0), (Median $speed 1), (Median $speed 2), $TickRate)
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
        $row = [pscustomobject]@{ Name = $n; Samples = $net.Count; Conns = [int](Median $net 0); MsgOut = Median $net 1; WritesOut = Median $net 2; KBOut = Median $net 3; MsgIn = Median $net 4; KBIn = Median $net 5; MsgOutTick = Median $net 6; BOutTick = Median $net 7; WritesTick = Median $net 8; MsgInTick = Median $net 9; BInTick = Median $net 10 }
        $netRows += $row
        $lines += ("      net (median of {0} samples, {1} connection(s)): sent {2:F1} msg/s in {3:F1} writes/s, {4:F2} KB/s; received {5:F1} msg/s, {6:F2} KB/s; per tick sent {7:F1} msg / {8:F0} B in {9:F1} writes, received {10:F1} msg / {11:F0} B" -f $row.Samples, $row.Conns, $row.MsgOut, $row.WritesOut, $row.KBOut, $row.MsgIn, $row.KBIn, $row.MsgOutTick, $row.BOutTick, $row.WritesTick, $row.MsgInTick, $row.BInTick)
    } else { $lines += "      net: no samples while the game ran" }
    foreach ($e in ($t | Select-String "\[ERR\]" | Select-Object -First 3)) { $lines += "      " + $e.Line }
    if ($stopWhy) {
        # what each game was doing when the run was stopped
        $lines += "      last log lines:"
        foreach ($l in ($t | Where-Object { $_ -notmatch "\] (net|stats\+|tick parts): " } | Select-Object -Last 12)) { $lines += "        " + $l }
    }
    if ($matched -eq 0 -or $matched -ne $ends.Count) {
        $lines += "      FAIL: every session must compare at least one tick and finish in agreement"
        $problems++
    }
    if (-not ($t -match "verified start state [\da-f]{16}")) {
        $lines += "      FAIL: no verified start state"
        $problems++
    }
    $switches = if ($n -eq "H") { $Extra } else { "$Extra $ClientExtra" }
    $renderFlags = [regex]::Matches($switches, '(?i)(?:^|\s)--dx(11|9)(?=\s|$)')
    if ($renderFlags.Count) {
        $expected = $renderFlags[$renderFlags.Count - 1].Groups[1].Value
        $presented = [bool]($t -match 'Direct3D 11: first frame presented')
        if ($presented -ne ($expected -eq "11")) {
            $lines += "      FAIL: expected DX$expected; Direct3D 11 frame presented: $presented"
            $problems++
        } else { $lines += "      renderer: DX$expected" }
    }
    $prediction = $t | Select-String "move prediction \(" | Select-Object -Last 1
    if ($prediction) { $lines += "      " + ($prediction.Line -replace "^.*move prediction \(.+?\): ", "prediction: ") }
    if ($Moves -and $switches -notmatch "(?:^|\s)--no-(?:client-sim|predict-moves)(?:\s|$)" -and
        (-not $prediction -or $prediction.Line -notmatch "on: [1-9]\d* orders, [1-9]\d* units predicted" -or
         $prediction.Line -notmatch "\b[1-9]\d* orders ran")) {
        $lines += "      FAIL: no predicted movement reached the simulation"
        $problems++
    }
    if ($RepairAt -ge 0) {
        $confirmed = @($t | Select-String "First matching checksum after repair: tick \d+")
        if ($desync -ne 1 -or $repair -ne 1 -or $confirmed.Count -ne 1 -or $resync -ne 0) {
            $lines += "      FAIL: expected exactly one forced desync, a repair and a subsequent matching checksum without reloading"
            $problems++
        } else { $lines += "      " + $confirmed[0].Line }
    } else {
        $problems += $desync + $repair
        if ($Reconnect -eq 0) { $problems += $resync }
    }
    $problems += $errors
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
if ($problems -ne 0) { exit 1 }
