# Game logic benchmark: loads one save on this PC and measures what a logic update costs, in three runs one after
# another: the plain game with the woven engine (--smoke), the plain game with the game's own engine (--smoke
# --original), and the mod's lockstep tick (--record, with the launcher's multicore update order). Each run loads the
# save by itself, unpauses it, ignores the first 10 s, measures for -Seconds and writes logs\bench-<mode>-<engine>.txt.
#
#   .\bench.ps1 [-Save "The Deep Forest co-op 10"] [-Seconds 20] [-ModDir "<TABMP folder>"] [-GameDir "<game folder>"]
#               [-Extra "--some-switch ..."] [-RecordExtra "--multicore"]
#
# -ModDir is the TABMP folder (the one with the launcher exe); default: the current folder. -GameDir picks the game
# (default: the mod folder's own TABMP_gamedir.txt). The table's "logic ms per update" is the plain game's own logic
# task in the first two rows and the mod's tick in the third; "core ms per update" leaves out what the tick does that
# the plain game's logic task doesn't (physics wait, pathfinding, sprite pull, interpolation, checksums, session work
# and the logic lock wait), so the two can be compared. The ratio printed last is the mod's tick over the plain game's
# logic update, and the core over it, both on the woven engine.
#
# The game closes itself at the end of each run. Deadlines (a run never hangs): a run still going -RunMinutes after it
# started (default: 4 minutes + the window), whose log stopped for 60 s, or that lost the game (GAME OVER) is stopped,
# with a picture of its window first (logs\shot-<time>-<why>-<run>.png) and its last log lines in the summary. The
# save's files are kept aside and put back after every run (the game deletes a survival save when the game is lost).
param(
    [string]$Save = "The Deep Forest co-op 10",
    [int]$Seconds = 20,
    [double]$RunMinutes = 0,
    [string]$ModDir = (Get-Location).Path,
    [string]$GameDir = "",
    [string]$Extra = "",
    [string]$RecordExtra = "--multicore",
    [switch]$SkipPlain,
    [switch]$SkipOriginal,
    [switch]$SkipRecord,
    [switch]$SkipFree
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "test-common.ps1")
$exe = Join-Path $ModDir "They Are Billions Unofficial Multiplayer Mod.exe"
if (-not (Test-Path $exe)) { throw "The launcher isn't in $ModDir (use -ModDir)." }
$logs = Join-Path $ModDir "logs"
$started = Get-Date
if ($RunMinutes -le 0) { $RunMinutes = 4 + $Seconds / 60.0 }
$saveBackup = Join-Path $logs "save-backup"
Backup-Save $Save $saveBackup
$stops = @()

function Run-Variant([string]$what, [string[]]$roleArgs) {
    $a = @("--auto", "--bench", "$Seconds", "--load-save", "`"$Save`"") + $roleArgs
    if ($GameDir -ne "") { $a += @("--game-dir", "`"$GameDir`"") }
    if ($Extra -ne "") { $a += $Extra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    Write-Host ("Running {0}: {1}" -f $what, ($a -join " "))
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $runStart = Get-Date
    $limit = $runStart.AddMinutes($RunMinutes)
    # The game closes itself when the window ends (the launcher exits with it); the runs go one after another.
    $p = Start-Process -FilePath $exe -ArgumentList $a -WorkingDirectory $ModDir -PassThru
    $why = $null
    $text = $null
    while (-not $p.HasExited) {
        Start-Sleep -Seconds 5
        $now = Get-Date
        $log = Get-ChildItem $logs -Filter "TABMP_*.log" -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne "TABMP_launcher.log" -and $_.Name -notmatch "\.prev\.log$" -and $_.LastWriteTime -ge $runStart } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($log) {
            $t = Read-Shared $log.FullName
            if ($t) {
                $text = $t
                if ($t.Contains("GAME OVER after tick")) { $why = "game-over" }
                $last = Get-LastStamp $t
                if ($last -and ($now - $last).TotalSeconds -gt 60) { $why = "frozen" }
            }
        }
        if ($now -ge $limit) { $why = "deadline" }
        if ($why) { break }
    }
    if ($why) {
        $tag = ($what -replace "[^a-z]+", "-").Trim("-")
        Write-Host "  STOPPED ($why after $([int]$sw.Elapsed.TotalMinutes) min)"
        $pics = @(Save-Shots @($p) @($tag) $why $logs)
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        $script:stops += "STOPPED: $what - $why after $('{0:0.0}' -f $sw.Elapsed.TotalMinutes) min"
        foreach ($f in $pics) { $script:stops += "  picture: $f" }
        if ($text) {
            $script:stops += "  last log lines:"
            foreach ($l in (($text -split "`r?`n") | Where-Object { $_ -and $_ -notmatch "\] (net|stats\+|tick parts): " } | Select-Object -Last 12)) { $script:stops += "    " + $l }
        }
    }
    Start-Sleep -Seconds 1
    $note = Restore-Save $Save $saveBackup
    if ($note -match "deleted") { $script:stops += "$($what): $note" }
    Write-Host ("  {0} done in {1:0.0} min" -f $what, $sw.Elapsed.TotalMinutes)
}

# The files of an earlier run would be read as this run's if the game failed to start: remove them first.
$files = @("bench-plain-woven.txt", "bench-plain-original.txt", "bench-record-woven.txt", "bench-free-woven.txt")
foreach ($f in $files) { Remove-Item (Join-Path $logs $f) -ErrorAction SilentlyContinue }

if (-not $SkipPlain) { Run-Variant "plain (woven engine)" @("--smoke", "--woven") }
if (-not $SkipOriginal) { Run-Variant "plain (original engine)" @("--smoke", "--original") }
$recordArgs = @("--record", "--woven")
if ($RecordExtra -ne "") { $recordArgs += $RecordExtra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
if (-not $SkipRecord) { Run-Variant "record (lockstep tick, woven engine)" ($recordArgs + @("--sync", "lockstep")) }
# 0.26.0: the hint sync's free tick (the game's own update, paced by the mod, physics off the tick)
if (-not $SkipFree) { Run-Variant "free (hint sync tick, woven engine)" @("--record", "--woven", "--sync", "hints") }

# A bench file as a name -> value table.
function Read-Bench([string]$mode, [string]$engine) {
    $path = Join-Path $logs ("bench-$mode-$engine.txt")
    if (-not (Test-Path $path)) { return $null }
    $h = @{}
    foreach ($line in Get-Content $path) {
        $i = $line.IndexOf("=")
        if ($i -gt 0) { $h[$line.Substring(0, $i)] = $line.Substring($i + 1) }
    }
    return $h
}

function Num($h, [string]$key) {
    if ($null -eq $h -or -not $h.ContainsKey($key)) { return $null }
    return [double]::Parse($h[$key], [Globalization.CultureInfo]::InvariantCulture)
}

function Inv([string]$format, $value) {
    if ($null -eq $value) { return "-" }
    return [string]::Format([Globalization.CultureInfo]::InvariantCulture, $format, $value)
}

$plainWoven = Read-Bench "plain" "woven"
$plainOriginal = Read-Bench "plain" "original"
$recordWoven = Read-Bench "record" "woven"
$freeWoven = Read-Bench "free" "woven"

$lines = @()
$lines += "TABMP game logic benchmark, $($started.ToString('yyyy-MM-dd HH:mm:ss')): save `"$Save`", $Seconds s window (the first 10 s ignored)"
$lines += $stops
$lines += ""
$lines += ("{0,-40} {1,14} {2,10} {3,8} {4,10} {5,14} {6,8}" -f "run", "logic ms/update", "updates/s", "fps", "entities", "core ms/update", "cpu")
$rows = @(
    [pscustomobject]@{ Name = "plain (woven engine)"; H = $plainWoven },
    [pscustomobject]@{ Name = "plain (original engine)"; H = $plainOriginal },
    [pscustomobject]@{ Name = "record (lockstep tick, woven)"; H = $recordWoven },
    [pscustomobject]@{ Name = "free (hint sync tick, woven)"; H = $freeWoven }
)
foreach ($r in $rows) {
    $h = $r.H
    $lines += ("{0,-40} {1,14} {2,10} {3,8} {4,10} {5,14} {6,8}" -f $r.Name,
        (Inv "{0:F2}" (Num $h "logic ms per update")),
        (Inv "{0:F1}" (Num $h "updates/s")),
        (Inv "{0:F1}" (Num $h "fps")),
        $(if ($h) { $h["entities"] } else { "-" }),
        (Inv "{0:F2}" (Num $h "core ms per update")),
        (Inv "{0:F2}" (Num $h "cpu")))
}
$lines += "(cpu: the whole process's CPU over the window, in logical processors busy - what Task Manager shows)"
$lines += ""

# What the tick spends its time on (ms per tick, averaged over the window).
if ($recordWoven) {
    $parts = @($recordWoven.Keys | Where-Object { $_.StartsWith("part.") } | Sort-Object)
    if ($parts.Count -gt 0) {
        $lines += "tick parts (ms per tick): " + (($parts | ForEach-Object { $_.Substring(5) + " " + (Inv "{0:F2}" (Num $recordWoven $_)) }) -join ", ")
        $lines += ""
    }
}

$logicWoven = Num $plainWoven "logic ms per update"
$tickWoven = Num $recordWoven "logic ms per update"
$coreWoven = Num $recordWoven "core ms per update"
if ($null -ne $logicWoven -and $null -ne $tickWoven -and $logicWoven -gt 0) {
    $lines += ("mod tick / plain logic per update: {0:F2}x (woven engine)" -f ($tickWoven / $logicWoven))
    if ($null -ne $coreWoven) {
        $lines += ("mod tick's logic work / plain logic per update: {0:F2}x (the rest of the tick: physics wait, paths, sprites, interpolation, checksum, session work, lock wait)" -f ($coreWoven / $logicWoven))
    }
} else {
    $lines += "RESULT: not every run produced a bench file - see logs\bench-*.txt and the game logs"
}
$freeTick = Num $freeWoven "logic ms per update"
if ($null -ne $freeTick -and $null -ne $tickWoven -and $freeTick -gt 0) {
    $lines += ("lockstep tick / free tick: {0:F2}x; cpu lockstep {1} / free {2} logical processors" -f ($tickWoven / $freeTick), (Inv "{0:F2}" (Num $recordWoven "cpu")), (Inv "{0:F2}" (Num $freeWoven "cpu")))
}
$logicOriginal = Num $plainOriginal "logic ms per update"
if ($null -ne $logicWoven -and $null -ne $logicOriginal -and $logicOriginal -gt 0) {
    $lines += ("plain original / plain woven: {0:F2}x" -f ($logicWoven / $logicOriginal))
}

$out = Join-Path $logs ("bench-" + $started.ToString("yyyyMMdd-HHmmss") + ".txt")
$lines | Set-Content -Path $out -Encoding UTF8
$lines | ForEach-Object { Write-Host $_ }
Write-Host "Written to $out"
