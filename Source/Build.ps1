# -FromInstalled repackages the existing co-op installation without compiling
# the game. The normal release path always compiles the full local source tree.
param(
    [string]$GameDir,
    [string]$StockDir,
    [switch]$FromInstalled,
    [switch]$Check
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Get-GameCandidates {
    # Source may still be inside the game. Otherwise try Steam's app registration,
    # its libraries (including secondary drives), then the default Steam location.
    $root
    [Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 644930', 'InstallLocation', $null)
    $clients = @(
        [Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\Valve\Steam', 'SteamPath', $null)
        [Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath', $null)
        "${env:ProgramFiles(x86)}\Steam"
    )
    foreach ($client in ($clients | Select-Object -Unique)) {
        if (!$client) { continue }
        "$client\steamapps\common\They Are Billions"
        $libraries = "$client\steamapps\libraryfolders.vdf"
        if (!(Test-Path -LiteralPath $libraries)) { continue }
        foreach ($line in Get-Content -LiteralPath $libraries -Encoding UTF8) {
            if ($line -match '^\s*"(?:path|\d+)"\s+"([A-Za-z]:[\\/][^"]+)"') {
                $library = $Matches[1].Replace('\\', '\')
                "$library\steamapps\common\They Are Billions"
            }
        }
    }
}

function Test-GameDir($path) {
    $path -and (Test-Path -LiteralPath "$path\ZXGame.dxprj" -PathType Leaf) -and
        (Test-Path -LiteralPath "$path\steam_api64.dll" -PathType Leaf)
}

function Build-Project($name) {
    & dotnet build "$PSScriptRoot\$name\$name.csproj" -c Release "-p:GameDir=$GameDir" "-p:StockDir=$StockDir" "-p:FromInstalled=$FromInstalled" --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw "$name build failed (exit $LASTEXITCODE)." }
}

if (!$FromInstalled -and !(Test-Path -LiteralPath "$PSScriptRoot\TheyAreBillions\ZXGame.cs")) {
    throw 'A game rebuild needs the full authorized local source tree. To rebuild just the patcher and checks against a patched Steam install, pass -FromInstalled -Check.'
}
if (!$GameDir) {
    $GameDir = Get-GameCandidates | Where-Object { Test-GameDir $_ } | Select-Object -First 1
}
if (!(Test-GameDir $GameDir)) {
    throw 'Pass -GameDir with the full path to the installed 64-bit Steam game (containing ZXGame.dxprj and steam_api64.dll).'
}
$GameDir = (Resolve-Path -LiteralPath $GameDir).ProviderPath.TrimEnd('\')
if ($FromInstalled -and (!(Test-Path -LiteralPath "$GameDir\TAB-Coop.backup\TAB-Coop.install") -or
        [Diagnostics.FileVersionInfo]::GetVersionInfo("$GameDir\TheyAreBillions.exe").FileDescription -ne 'They Are Billions Co-op')) {
    throw 'Install the current co-op release before building with -FromInstalled. Do not point -GameDir at the backup.'
}
if (!$StockDir) {
    $StockDir = if (Test-Path -LiteralPath "$GameDir\TAB-Coop.backup\TheyAreBillions.exe" -PathType Leaf) { "$GameDir\TAB-Coop.backup" } else { $GameDir }
}
if (!(Test-Path -LiteralPath "$StockDir\TheyAreBillions.exe" -PathType Leaf)) {
    throw 'Pass -StockDir with the folder containing the original Steam 1.0.14.29 TheyAreBillions.exe.'
}
$StockDir = (Resolve-Path -LiteralPath $StockDir).ProviderPath.TrimEnd('\')
Write-Host "Game: $GameDir`nStock: $StockDir"
Build-Project CoopPatcher
if ($Check) {
    Build-Project CoopChecks
    & "$PSScriptRoot\CoopChecks\bin\Release\net48\CoopChecks.exe"
    if ($LASTEXITCODE -ne 0) { throw "CoopChecks failed (exit $LASTEXITCODE)." }
    & "$PSScriptRoot\CoopChecks\CheckPatcher.ps1" -GameDir $GameDir -Stock $StockDir -FromInstalled:$FromInstalled
}
if (!$FromInstalled) {
    # Preserve the exact image/PDB pairs locally for dumps from older builds.
    # Load from bytes so an interactive PowerShell session won't lock the EXE.
    $bin = "$PSScriptRoot\TheyAreBillions\bin\Release\net48"
    $build = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes("$bin\TheyAreBillions.exe")).ManifestModule.ModuleVersionId.ToString('N')
    $symbols = "$PSScriptRoot\TheyAreBillions\bin\CrashSymbols\$build"
    [void][IO.Directory]::CreateDirectory($symbols)
    foreach ($file in 'TheyAreBillions.exe','DXVision.dll','DXPlatform_Desktop.dll') {
        $pdb = [IO.Path]::ChangeExtension($file, '.pdb')
        Copy-Item -LiteralPath "$bin\$file","$bin\$pdb" -Destination $symbols -Force
    }
    Write-Host "Private crash symbols: $symbols"
}
Write-Host "Patcher: $root\TAB Co-op Patcher.exe"
