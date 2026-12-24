# Run after a Release build. GameDir supplies the installed Steam data;
# Stock may instead point to the verified TAB-Coop.backup folder.
param(
    [Parameter(Mandatory=$true)][string]$Stock,
    [string]$EarlierBackup,
    [string]$GameDir,
    [switch]$FromInstalled
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath "$PSScriptRoot/..").Path
$patcher = (Resolve-Path -LiteralPath "$source/../TAB Co-op Patcher.exe").Path
$release = "$source/TheyAreBillions/bin/Release/net48"
$exe = 'TheyAreBillions.exe'
$backup = 'TAB-Coop.backup'
if (!$GameDir) {
    $dir = Get-Item -LiteralPath $Stock
    $GameDir = if ($dir.Name -eq $backup) { $dir.Parent.FullName } else { $dir.FullName }
}
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
if ($FromInstalled) { $release = $GameDir }
$stockFiles = $exe, "$exe.config", 'DXPhysicsNative.cfg'
$libraries = 'DXVision.dll','DXPlatform_Desktop.dll','ICSharpCode.SharpZipLib.dll','Steamworks.NET.dll','System.Resources.Extensions.dll'
$payload = $stockFiles + $libraries
$folders = 'ZXGame_Data','Fonts','Cursors','VLib'

function NoLibraries($path) {
    foreach ($name in $libraries) { if (Test-Path -LiteralPath "$path/$name") { throw "Left behind: $path/$name" } }
}
function RestoreFromSteam {
    # Steam's file check replaces its own three files and ignores everything else.
    foreach ($name in $stockFiles) { Copy-Item -LiteralPath "$Stock/$name" -Destination $work -Force }
}
function HashOf($path) {
    if (Test-Path -LiteralPath $path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash } else { '-' }
}
function CompareFiles($a, $b, $names) {
    foreach ($name in $names) {
        if ((HashOf "$a/$name") -ne (HashOf "$b/$name")) { throw "Mismatch: $a/$name vs $b/$name" }
    }
}
function CopyEarlierBackup {
    $null = New-Item -Type Directory -Path "$work/$backup"
    foreach ($name in $payload + 'TAB-Coop.install') {
        if (Test-Path -LiteralPath "$EarlierBackup/$name") { Copy-Item -LiteralPath "$EarlierBackup/$name" -Destination "$work/$backup" }
    }
}
function Patch($mode, $expected = 0) {
    $p = Start-Process -FilePath $patcher -ArgumentList "--$mode ." -WorkingDirectory $work -Wait -PassThru -RedirectStandardError "$work/error.txt"
    if ($p.ExitCode -ne $expected) { throw "$mode exited $($p.ExitCode): $(Get-Content "$work/error.txt" -Raw)" }
}
if ((HashOf "$Stock/$exe") -ne '695CEF4AD913F9FFD1F9F0508D26862546B130922DB53DCE716051FE9B0A9D2D') {
    throw 'Use the Steam 1.0.14.29 EXE, not a locally rebuilt or patched executable.'
}
if ($EarlierBackup -and (HashOf "$EarlierBackup/$exe") -ne 'C429057787948600DD26E9CC5E3622AA0A6317124A94C811540D9DFEFBD48C99') {
    throw 'Expected an earlier rebuild backup.'
}
$work = Join-Path ([IO.Path]::GetTempPath()) ('TAB patcher ' + [guid]::NewGuid().ToString('N'))
$null = New-Item -Type Directory -Path $work
try {
    foreach ($folder in $folders) { $null = New-Item -Type Junction -Path "$work/$folder" -Target "$GameDir/$folder" }
    foreach ($file in 'ZXGame.dxgal','ZXStrings.dat','ZXCampaign.dat','ZXGame.dxprj','ZXRules.dat','Bass.Net.dll','bass.dll','CSteamworks.dll','steam_api64.dll','SlimDX.dll','DXPhysicsNative.dll','D3DCompiler_43.dll','GalaxyCSharp.dll','Ionic.Zip.dll','SmartPropertyGrid.dll') {
        Copy-Item -LiteralPath "$GameDir/$file" -Destination $work
    }
    foreach ($name in $stockFiles) { Copy-Item -LiteralPath "$Stock/$name" -Destination $work }
    Patch install; Patch verify
    CompareFiles $work $release $payload
    CompareFiles "$work/$backup" $Stock $stockFiles
    [IO.File]::AppendAllText("$work/DXVision.dll", 'changed')
    Patch verify 1; Patch install; Patch verify
    CompareFiles $work $release $payload
    Copy-Item -LiteralPath "$Stock/$exe" -Destination $work -Force
    Patch verify 1; Patch install; Patch verify; Patch uninstall
    CompareFiles $work $Stock $stockFiles
    NoLibraries $work
    if (Test-Path "$work/$backup") { throw "Left behind: $backup" }
    'PASS Steam-only install, repair and exact uninstall without preexisting co-op DLLs'

    [IO.File]::WriteAllText("$work/TAB-Coop.lock", '')
    Patch install
    Remove-Item -LiteralPath "$work/$backup" -Recurse
    Patch install 1
    RestoreFromSteam
    Patch install; Patch verify
    NoLibraries "$work/$backup"
    Patch uninstall
    CompareFiles $work $Stock $stockFiles
    NoLibraries $work
    'PASS stale lock ignored, lost backup rebuilt without co-op DLLs'

    Patch install
    [IO.File]::AppendAllText("$work/$backup/$exe", 'changed')
    Patch install 1; Patch uninstall 1
    RestoreFromSteam
    Patch uninstall
    CompareFiles $work $Stock $stockFiles
    NoLibraries $work
    'PASS damaged backup replaced once Steam has restored the originals'

    # Releases up to 1.1.5 could record a co-op DLL as an original.
    Patch install
    Copy-Item -LiteralPath "$release/Steamworks.NET.dll" -Destination "$work/$backup"
    $marker = "$work/$backup/TAB-Coop.install"
    [IO.File]::WriteAllText($marker, [IO.File]::ReadAllText($marker).Replace('Steamworks.NET.dll -', 'Steamworks.NET.dll ' + (HashOf "$release/Steamworks.NET.dll")))
    Patch install; Patch verify
    NoLibraries "$work/$backup"
    Get-ChildItem -LiteralPath "$work/$backup" | ForEach-Object { $_.IsReadOnly = $true }
    Remove-Item -LiteralPath "$work/$exe"
    Patch uninstall
    CompareFiles $work $Stock $stockFiles
    NoLibraries $work
    if ((Get-Item -LiteralPath "$work/$exe").IsReadOnly -or (Get-ChildItem -LiteralPath $work -Filter 'TAB-Coop.stage-*')) { throw 'Uninstall kept read-only or temporary files' }
    Get-ChildItem -LiteralPath $work -Directory -Filter "$backup.previous-*" | Remove-Item -Recurse -Force
    'PASS co-op DLLs dropped from an older backup, missing EXE restored from a read-only backup'

    if ($EarlierBackup) {
        Copy-Item -LiteralPath "$EarlierBackup/$exe" -Destination $work -Force
        Patch install 1
        if (Test-Path -LiteralPath "$work/$backup") { throw 'Adopted an earlier rebuild as the Steam original' }
        CompareFiles $work $EarlierBackup @($exe)
        CopyEarlierBackup
        Patch install 1; Patch uninstall
        CompareFiles $work $EarlierBackup $payload
        if (Test-Path -LiteralPath "$work/$backup") { throw 'Earlier backup not removed on uninstall' }
        'PASS rebuild declined for install and repair, earlier backup restored exactly on uninstall'

        # Steam restores its three files, but leaves patched DLLs and the old backup.
        foreach ($name in $stockFiles) { Copy-Item -LiteralPath "$Stock/$name" -Destination $work -Force }
        foreach ($name in $libraries) { Copy-Item -LiteralPath "$release/$name" -Destination $work }
        CopyEarlierBackup
        Copy-Item -LiteralPath "$release/DXPhysicsNative.cfg" -Destination $work -Force
        Patch install 1
        CompareFiles "$work/$backup" $EarlierBackup ($payload + 'TAB-Coop.install')
        Copy-Item -LiteralPath "$Stock/DXPhysicsNative.cfg" -Destination $work -Force
        Patch install; Patch verify; Patch install
        CompareFiles "$work/$backup" $Stock $stockFiles
        NoLibraries "$work/$backup"
        Patch uninstall
        CompareFiles $work $Stock $stockFiles
        NoLibraries $work
        $archives = @(Get-ChildItem -LiteralPath $work -Directory -Filter "$backup.previous-*")
        if ($archives.Count -ne 1) { throw 'Expected exactly one preserved earlier backup' }
        CompareFiles $archives[0].FullName $EarlierBackup ($payload + 'TAB-Coop.install')
        'PASS incomplete Steam restore refused, migration preserved previous backup and restored Steam files'
    }
    [IO.File]::AppendAllText("$work/$exe", 'changed')
    $changed = HashOf "$work/$exe"
    Patch install 1
    if ((HashOf "$work/$exe") -ne $changed -or (Test-Path "$work/$backup")) { throw 'Adopted an unknown executable' }
    'PASS modified executable rejected without overwriting or backing it up'
} finally {
    foreach ($folder in $folders) {
        if (Test-Path -LiteralPath "$work/$folder") { [IO.Directory]::Delete("$work/$folder") }
    }
    [IO.Directory]::Delete($work, $true)
}
