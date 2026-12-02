# Zombie population test: makes the same map with every combination of the larger-map zombie options and collects
# each map's population report, to check the options do what they should. Every game only makes the map, writes its
# report and closes (--quit-after-map); nothing is played or saved.
#
#   .\zombie-test.ps1 [-Themes 1,5] [-Scales 2] [-Seed -1188937484] [-Days 80] [-Infected 4] [-Parallel 4]
#                     [-ModDir "<TABMP folder>"] [-GameDir "<game folder>"] [-Window 800x450] [-BasePort 27200]
#                     [-TimeoutMinutes 6] [-NoBaseline] [-Extra "--some-switch ..."]
#
# For each theme (-Themes: 1 = BR Dark Moorland, 2 = TM, 3 = AL, 4 = DS, 5 = FA Deep Forest, 6 = VO) and each map
# scale above 1 (-Scales), it runs all 12 combinations of:
#   --zombie-spread near|even|vanilla   x   --zombie-types stretched|vanilla   x   --zombie-extras scaled|vanilla
# plus one x1 map per theme as the vanilla baseline (skip with -NoBaseline). -Infected is 0-5 (4 = Brutal).
# Up to -Parallel games run at once, each in its own window, with its own instance name (its own log file) and its
# own port. Everything goes into logs\zombie-test-<time>\: each run's log and map report (named after the run), and
# summary.txt / summary.csv (totals by zombie class, the extras, and the ratio to the x1 baseline).

param(
    [int[]]$Themes = @(1, 5),
    [double[]]$Scales = @(2),
    [long]$Seed = -1188937484,
    [int]$Days = 80,
    [int]$Infected = 4,
    [int]$Parallel = 4,
    [string]$ModDir = (Get-Location).Path,
    [string]$GameDir = "",
    [string]$Window = "800x450",
    [int]$BasePort = 27200,
    [double]$TimeoutMinutes = 6,
    [switch]$NoBaseline,
    [string]$Extra = ""
)

$ErrorActionPreference = "Stop"
$exe = Join-Path $ModDir "They Are Billions Unofficial Multiplayer Mod.exe"
if (-not (Test-Path $exe)) { throw "The launcher isn't in $ModDir (use -ModDir)." }
$logs = Join-Path $ModDir "logs"
$started = Get-Date
$stamp = $started.ToString("yyyyMMdd-HHmmss")
$outDir = Join-Path $logs "zombie-test-$stamp"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

# The runs: an id (also the instance name, so logs and reports never collide) and the switches.
$runs = @()
foreach ($t in $Themes) {
    if (-not $NoBaseline) {
        $runs += [pscustomobject]@{ Id = "zt$stamp-m$t-x1"; Theme = $t; Scale = 1; Spread = "-"; Types = "-"; Extras = "-"; Args = @() }
    }
    foreach ($s in $Scales) {
        if ($s -le 1) { continue }
        $sx = ([string]$s).Replace(",", ".")
        foreach ($sp in @("near", "even", "vanilla")) {
            foreach ($ty in @("stretched", "vanilla")) {
                foreach ($ex in @("scaled", "vanilla")) {
                    $id = "zt$stamp-m$t-x$($sx.Replace('.', '_'))-$sp-$ty-$ex"
                    $runs += [pscustomobject]@{ Id = $id; Theme = $t; Scale = $s; Spread = $sp; Types = $ty; Extras = $ex
                        Args = @("--map-scale", $sx, "--zombie-spread", $sp, "--zombie-types", $ty, "--zombie-extras", $ex) }
                }
            }
        }
    }
}
Write-Host "$($runs.Count) maps to make, $Parallel at a time. Output: $outDir"

# Windows in a grid.
$w, $h = $Window.Split("x") | ForEach-Object { [int]$_ }
Add-Type -AssemblyName System.Windows.Forms
$area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$cols = [Math]::Max(1, [Math]::Floor($area.Width / ($w + 8)))
function Pos([int]$slot) {
    $x = $area.X + ($slot % $cols) * ($w + 8)
    $y = $area.Y + [Math]::Floor($slot / $cols) * ($h + 32)
    return "$x,$y"
}

function Start-Run($run, [int]$slot) {
    $a = @("--host", "$($BasePort + $slot)", "--new-game", "--map", "$($run.Theme)", "--days", "$Days", "--infected", "$Infected",
        "--seed", "$Seed", "--quit-after-map", "--window", $Window, "--window-pos", (Pos $slot), "--instance", $run.Id, "--auto") + $run.Args
    if ($GameDir -ne "") { $a += @("--game-dir", "`"$GameDir`"") }
    if ($Extra -ne "") { $a += $Extra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    Write-Host ("[{0}] start {1}" -f (Get-Date).ToString("HH:mm:ss"), $run.Id)
    $p = Start-Process -FilePath $exe -ArgumentList $a -WorkingDirectory $ModDir -PassThru
    return [pscustomobject]@{ Run = $run; Proc = $p; Slot = $slot; Started = Get-Date }
}

# Run them, -Parallel at a time; each slot keeps its own window position and port.
$queue = [System.Collections.Queue]::new()
$runs | ForEach-Object { $queue.Enqueue($_) }
$active = @()
$freeSlots = [System.Collections.Generic.List[int]]::new()
0..($Parallel - 1) | ForEach-Object { $freeSlots.Add($_) }
while ($queue.Count -gt 0 -or $active.Count -gt 0) {
    while ($queue.Count -gt 0 -and $freeSlots.Count -gt 0) {
        $slot = $freeSlots[0]; $freeSlots.RemoveAt(0)
        $active += Start-Run $queue.Dequeue() $slot
        Start-Sleep -Seconds 4   # the starts are staggered: each launcher prepares the game folder
    }
    Start-Sleep -Seconds 2
    $still = @()
    foreach ($a in $active) {
        $timedOut = ((Get-Date) - $a.Started).TotalMinutes -gt $TimeoutMinutes
        if ($a.Proc.HasExited -or $timedOut) {
            if (-not $a.Proc.HasExited) {
                Write-Host "  $($a.Run.Id): no report after $TimeoutMinutes min - closing it"
                Stop-Process -Id $a.Proc.Id -Force -ErrorAction SilentlyContinue
            }
            Write-Host ("[{0}] done  {1}" -f (Get-Date).ToString("HH:mm:ss"), $a.Run.Id)
            $freeSlots.Add($a.Slot)
        } else { $still += $a }
    }
    $active = $still
}
# The launcher may still be closing its game: give the logs a moment.
Start-Sleep -Seconds 3

# Collect: each run's log and report, then the summary.
function Parse-Report([string]$path) {
    $r = [ordered]@{ Total = ""; Cells = ""; Weak = 0; Medium = 0; Strong = 0; Powerful = 0; Other = 0
        Villages = 0; Giants = 0; Mutants = 0; Ravens = 0 }
    $t = Get-Content $path
    $z = $t | Select-String "^Zombie layer: (\d+) zombies in (\d+) cells" | Select-Object -First 1
    if ($z) { $r.Total = [int]$z.Matches[0].Groups[1].Value; $r.Cells = [int]$z.Matches[0].Groups[2].Value }
    $byClass = ($t | Select-String "^Zombie layer:" | Select-Object -First 1).Line
    if (-not $byClass) { $byClass = "" }
    foreach ($m in [regex]::Matches($byClass, "(\w+) (\d+) \(nearest")) {
        $k = $m.Groups[1].Value; $v = [int]$m.Groups[2].Value
        if ($r.Contains($k)) { $r[$k] = $v } else { $r.Other += $v }
    }
    $inExtras = $false
    foreach ($line in $t) {
        if ($line -like "Extra entities*") { $inExtras = $true; continue }
        if (-not $inExtras) { continue }
        if ($line -match "^\s+(\S+)\s+(\d+)\s") {
            $name = $Matches[1]; $n = [int]$Matches[2]
            if ($name -like "DoomBuilding*") { $r.Villages += $n }   # nest buildings (villages are clusters of them)
            elseif ($name -eq "ZombieGiant") { $r.Giants += $n }
            elseif ($name -eq "ZombieMutant") { $r.Mutants += $n }
            elseif ($name -eq "Raven") { $r.Ravens += $n }
        }
    }
    return $r
}

$rows = @()
$problems = @()
foreach ($run in $runs) {
    $log = Get-ChildItem $logs -Filter "TABMP_host_*_$($run.Id).log" -ErrorAction SilentlyContinue | Select-Object -First 1
    $row = [ordered]@{ Run = $run.Id; Theme = $run.Theme; Scale = $run.Scale; Spread = $run.Spread; Types = $run.Types; Extras = $run.Extras }
    if ($null -eq $log) { $problems += "$($run.Id): no log"; $rows += [pscustomobject]$row; continue }
    Copy-Item $log.FullName (Join-Path $outDir "$($run.Id).log")
    $lt = Get-Content $log.FullName
    $written = $lt | Select-String "Map report: .*written to (\S+\.txt)" | Select-Object -Last 1
    $scaleLine = ($lt | Select-String "Zombie scale: map area .* zombies in" | Select-Object -Last 1).Line
    $extrasLine = ($lt | Select-String "Zombie scale: map area .*doom villages" | Select-Object -Last 1).Line
    foreach ($e in ($lt | Select-String "\[ERR\]" | Select-Object -First 3)) { $problems += "$($run.Id): $($e.Line)" }
    if ($null -eq $written) { $problems += "$($run.Id): no map report in its log"; $rows += [pscustomobject]$row; continue }
    $rep = Join-Path $logs $written.Matches[0].Groups[1].Value
    if (-not (Test-Path $rep)) { $problems += "$($run.Id): report file missing"; $rows += [pscustomobject]$row; continue }
    Copy-Item $rep (Join-Path $outDir "$($run.Id)-report.txt")
    $p = Parse-Report $rep
    foreach ($k in $p.Keys) { $row[$k] = $p[$k] }
    $row["ScaleLog"] = if ($scaleLine) { $scaleLine -replace "^.*Zombie scale: ", "" } else { "" }
    $row["ExtrasLog"] = if ($extrasLine) { $extrasLine -replace "^.*Zombie scale: ", "" } else { "" }
    $rows += [pscustomobject]$row
}

# Ratios to the theme's x1 baseline.
foreach ($r in $rows) {
    $base = $rows | Where-Object { $_.Theme -eq $r.Theme -and $_.Scale -eq 1 } | Select-Object -First 1
    $r | Add-Member -NotePropertyName VsX1 -NotePropertyValue $(if ($base -and $base.Total -and $r.Total) { [Math]::Round($r.Total / $base.Total, 2) } else { "" })
}

$rows | Export-Csv -Path (Join-Path $outDir "summary.csv") -NoTypeInformation -Encoding UTF8
$lines = @("TABMP zombie population test, $($started.ToString('yyyy-MM-dd HH:mm:ss')): seed $Seed, $Days days, infected $Infected, themes $($Themes -join ','), scales $($Scales -join ',')", "")
$lines += "{0,-6} {1,-5} {2,-8} {3,-10} {4,-8} {5,7} {6,6} {7,6} {8,6} {9,6} {10,7} {11,6}   {12,5} {13,6} {14,7} {15,6}" -f "theme", "scale", "spread", "types", "extras", "total", "vs x1", "weak", "medium", "strong", "powerful", "other", "nests", "giants", "mutants", "ravens"
foreach ($r in $rows) {
    $lines += "{0,-6} {1,-5} {2,-8} {3,-10} {4,-8} {5,7} {6,6} {7,6} {8,6} {9,6} {10,7} {11,6}   {12,5} {13,6} {14,7} {15,6}" -f $r.Theme, $r.Scale, $r.Spread, $r.Types, $r.Extras, $r.Total, $r.VsX1, $r.Weak, $r.Medium, $r.Strong, $r.Powerful, $r.Other, $r.Villages, $r.Giants, $r.Mutants, $r.Ravens
}
$lines += ""
$lines += if ($problems.Count -eq 0) { "RESULT: all $($runs.Count) maps reported" } else { @("PROBLEMS:") + ($problems | ForEach-Object { "  $_" }) }
$lines | Set-Content -Path (Join-Path $outDir "summary.txt") -Encoding UTF8
$lines | ForEach-Object { Write-Host $_ }
Write-Host "Written to $outDir (summary.txt, summary.csv, one log and report per run)"
