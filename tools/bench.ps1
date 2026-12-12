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
# The game closes itself at the end of each run (and after 10 min if it never got there); the script waits for it.
param(
    [string]$Save = "The Deep Forest co-op 10",
    [int]$Seconds = 20,
    [string]$ModDir = (Get-Location).Path,
    [string]$GameDir = "",
    [string]$Extra = "",
    [string]$RecordExtra = "--multicore"
)

$ErrorActionPreference = "Stop"
$exe = Join-Path $ModDir "They Are Billions Unofficial Multiplayer Mod.exe"
if (-not (Test-Path $exe)) { throw "The launcher isn't in $ModDir (use -ModDir)." }
$logs = Join-Path $ModDir "logs"
$started = Get-Date

function Run-Variant([string]$what, [string[]]$roleArgs) {
    $a = @("--auto", "--bench", "$Seconds", "--load-save", "`"$Save`"") + $roleArgs
    if ($GameDir -ne "") { $a += @("--game-dir", "`"$GameDir`"") }
    if ($Extra -ne "") { $a += $Extra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    Write-Host ("Running {0}: {1}" -f $what, ($a -join " "))
    $sw = [Diagnostics.Stopwatch]::StartNew()
    # The game closes itself when the window ends (the launcher exits with it); -Wait keeps the runs one after another.
    Start-Process -FilePath $exe -ArgumentList $a -WorkingDirectory $ModDir -Wait
    Write-Host ("  {0} done in {1:0.0} min" -f $what, $sw.Elapsed.TotalMinutes)
}

# The files of an earlier run would be read as this run's if the game failed to start: remove them first.
$files = @("bench-plain-woven.txt", "bench-plain-original.txt", "bench-record-woven.txt")
foreach ($f in $files) { Remove-Item (Join-Path $logs $f) -ErrorAction SilentlyContinue }

Run-Variant "plain (woven engine)" @("--smoke", "--woven")
Run-Variant "plain (original engine)" @("--smoke", "--original")
$recordArgs = @("--record", "--woven")
if ($RecordExtra -ne "") { $recordArgs += $RecordExtra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
Run-Variant "record (lockstep tick, woven engine)" $recordArgs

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

$lines = @()
$lines += "TABMP game logic benchmark, $($started.ToString('yyyy-MM-dd HH:mm:ss')): save `"$Save`", $Seconds s window (the first 10 s ignored)"
$lines += ""
$lines += ("{0,-40} {1,14} {2,10} {3,8} {4,10} {5,14}" -f "run", "logic ms/update", "updates/s", "fps", "entities", "core ms/update")
$rows = @(
    [pscustomobject]@{ Name = "plain (woven engine)"; H = $plainWoven },
    [pscustomobject]@{ Name = "plain (original engine)"; H = $plainOriginal },
    [pscustomobject]@{ Name = "record (lockstep tick, woven)"; H = $recordWoven }
)
foreach ($r in $rows) {
    $h = $r.H
    $lines += ("{0,-40} {1,14} {2,10} {3,8} {4,10} {5,14}" -f $r.Name,
        (Inv "{0:F2}" (Num $h "logic ms per update")),
        (Inv "{0:F1}" (Num $h "updates/s")),
        (Inv "{0:F1}" (Num $h "fps")),
        $(if ($h) { $h["entities"] } else { "-" }),
        (Inv "{0:F2}" (Num $h "core ms per update")))
}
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
$logicOriginal = Num $plainOriginal "logic ms per update"
if ($null -ne $logicWoven -and $null -ne $logicOriginal -and $logicOriginal -gt 0) {
    $lines += ("plain original / plain woven: {0:F2}x" -f ($logicWoven / $logicOriginal))
}

$out = Join-Path $logs ("bench-" + $started.ToString("yyyyMMdd-HHmmss") + ".txt")
$lines | Set-Content -Path $out -Encoding UTF8
$lines | ForEach-Object { Write-Host $_ }
Write-Host "Written to $out"
