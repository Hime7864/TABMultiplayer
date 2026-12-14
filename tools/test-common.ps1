# Shared by the test scripts (multi-test.ps1, bench.ps1; dot-source it): pictures of the game windows for a run that
# hit a deadline, the save kept aside for a run (the game deletes a survival save when the game is lost), and reads of
# logs the games are still writing.

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
if (-not ("TabmpShot" -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public static class TabmpShot {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    // The window's own content (PW_RENDERFULLCONTENT: a covered window and a DirectX one still show), or null.
    public static Bitmap Window(IntPtr h) {
        RECT r;
        if (h == IntPtr.Zero || !GetWindowRect(h, out r)) return null;
        int w = r.R - r.L, hh = r.B - r.T;
        if (w <= 0 || hh <= 0) return null;
        Bitmap bmp = new Bitmap(w, hh);
        using (Graphics g = Graphics.FromImage(bmp)) {
            IntPtr dc = g.GetHdc();
            bool ok;
            try { ok = PrintWindow(h, dc, 2); } finally { g.ReleaseHdc(dc); }
            if (!ok) { bmp.Dispose(); return null; }
        }
        return bmp;
    }
}
"@
}

# Pictures of the running games' windows (processes and their names, in the same order) as
# <logs>\shot-<time>-<why>-<name>.png; the whole main screen if no window could be taken. Returns the files.
function Save-Shots($procs, [string[]]$names, [string]$why, [string]$logs) {
    $stamp = (Get-Date).ToString("yyyyMMdd-HHmmss")
    $files = @()
    for ($i = 0; $i -lt @($procs).Count; $i++) {
        $p = @($procs)[$i]
        $name = $names[$i]
        try {
            if ($p.HasExited) { continue }
            $p.Refresh()
            $bmp = [TabmpShot]::Window($p.MainWindowHandle)
            if ($null -eq $bmp) { continue }
            $file = Join-Path $logs "shot-$stamp-$why-$name.png"
            $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
            $bmp.Dispose()
            $files += $file
        } catch { Write-Host "Picture of $name failed: $($_.Exception.Message)" }
    }
    if ($files.Count -eq 0) {
        try {
            $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
            $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
            $gr = [System.Drawing.Graphics]::FromImage($bmp)
            $gr.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
            $gr.Dispose()
            $file = Join-Path $logs "shot-$stamp-$why-screen.png"
            $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
            $bmp.Dispose()
            $files += $file
        } catch { Write-Host "Picture of the screen failed: $($_.Exception.Message)" }
    }
    foreach ($f in $files) { Write-Host "Picture: $f" }
    return $files
}

function Get-SavesDir {
    return Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
}

# Copies the save's files (<save>.*) into $dir (emptied first). Throws if there is no such save.
function Backup-Save([string]$save, [string]$dir) {
    $savesDir = Get-SavesDir
    $saveFiles = @(Get-ChildItem -LiteralPath $savesDir -ErrorAction SilentlyContinue | Where-Object { $_.Name.StartsWith("$save.") })
    if (-not ($saveFiles | Where-Object { $_.Extension -eq ".zxsav" })) { throw "No save `"$save`" in $savesDir" }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Get-ChildItem -LiteralPath $dir | Remove-Item -Force
    $saveFiles | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $dir -Force }
}

# Puts the save's files back from $dir. Returns a note: whether the game had deleted the save (a lost game).
function Restore-Save([string]$save, [string]$dir) {
    $savesDir = Get-SavesDir
    $gone = -not (Test-Path -LiteralPath (Join-Path $savesDir "$save.zxsav"))
    Get-ChildItem -LiteralPath $dir | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $savesDir -Force }
    if ($gone) { return "SAVE: the game deleted `"$save`" (a lost game) - put back from the copy taken before the run" }
    return "SAVE: `"$save`" put back as it was before the run"
}

# A file a game is still writing (shared read), or $null.
function Read-Shared([string]$path) {
    try {
        $fs = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
        try { return (New-Object IO.StreamReader($fs)).ReadToEnd() } finally { $fs.Dispose() }
    } catch { return $null }
}

# The time of a log's last line (its "HH:mm:ss.fff" stamp), or $null.
function Get-LastStamp([string]$text) {
    $ms = [regex]::Matches($text, "(?m)^(\d\d):(\d\d):(\d\d)\.\d{3} ")
    if ($ms.Count -eq 0) { return $null }
    $g = $ms[$ms.Count - 1].Groups
    $t = (Get-Date).Date.AddHours([int]$g[1].Value).AddMinutes([int]$g[2].Value).AddSeconds([int]$g[3].Value)
    if ($t -gt (Get-Date).AddMinutes(1)) { $t = $t.AddDays(-1) }
    return $t
}
