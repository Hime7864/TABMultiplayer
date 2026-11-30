# Publishes a TABMP release on GitHub: builds it (build.ps1), tags the version and uploads the zip.
#
#   .\release.ps1 -GameDir "C:\GOG Games\They Are Billions" [-NotesFile notes.md] [-Draft]
#
# Needs the GitHub CLI (https://cli.github.com), signed in with "gh auth login", and a clean working tree with the
# version already set in mod\TABMP.LS2\TABMP\ModInfo.cs and committed. The release is tagged v<version>.
#
# Players' launchers find the newest release by itself and install it after checking the zip's SHA-256: GitHub
# records the digest of every uploaded file, and the notes carry it as well ("sha256 <zip>: <hash>", the form the
# launcher reads when the digest is missing).
param(
	[string]$GameDir = $env:TAB_GAME_DIR,
	[string]$NotesFile,
	[switch]$Draft
)
# Native tools (dotnet, git, gh) are checked by their exit codes; cmdlets that matter stop on errors themselves.
$ErrorActionPreference = 'Continue'
Set-Location $PSScriptRoot

function Fail($msg) { Write-Host "RELEASE FAILED: $msg" -ForegroundColor Red; exit 1 }

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { Fail "the GitHub CLI (gh) isn't installed: https://cli.github.com" }
gh auth status *> $null
if ($LASTEXITCODE -ne 0) { Fail "the GitHub CLI isn't signed in: run gh auth login" }
if (git status --porcelain) { Fail "there are uncommitted changes: commit them first (a release is built from a commit)" }

$ver = [regex]::Match((Get-Content 'mod\TABMP.LS2\TABMP\ModInfo.cs' -Raw), 'Version = "([^"]+)"').Groups[1].Value
$tag = "v$ver"
if (git tag --list $tag) { Fail "the tag ${tag} already exists: raise the version in ModInfo.cs" }
if (git ls-remote --tags origin "refs/tags/$tag") { Fail "GitHub already has the tag ${tag}: raise the version in ModInfo.cs" }

& "$PSScriptRoot\build.ps1" -GameDir $GameDir
if ($LASTEXITCODE -ne 0) { Fail "the build failed" }

$zip = "dist\TABMP-$ver.zip"
$zipName = Split-Path $zip -Leaf
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()

$notes = if ($NotesFile) { Get-Content $NotesFile -Raw } else { "TABMP $ver" }
$notes += @"


Unzip into any folder and start **They Are Billions Unofficial Multiplayer Mod.exe**, or update from the launcher (About / install). Every player needs the same version and their own copy of They Are Billions (GOG V1.1.4 or Steam). Not affiliated with or endorsed by Numantian Games.

sha256 ${zipName}: $sha
"@
$notesPath = Join-Path $env:TEMP "tabmp-release-notes-$ver.md"
Set-Content -Path $notesPath -Value $notes -Encoding UTF8

git tag -a $tag -m "TABMP $ver"
git push origin $tag
if ($LASTEXITCODE -ne 0) { Fail "pushing the tag $tag" }

$ghArgs = @('release', 'create', $tag, $zip, '--title', "TABMP $ver", '--notes-file', $notesPath)
if ($Draft) { $ghArgs += '--draft' }
gh @ghArgs
if ($LASTEXITCODE -ne 0) { Fail "creating the GitHub release (the tag $tag is pushed; fix the problem and run gh release create by hand)" }

Write-Host ""
Write-Host "Released $tag ($zipName, sha256 $sha)" -ForegroundColor Green
if ($Draft) { Write-Host "It's a draft: publish it on GitHub when ready (players' launchers only see published releases)." }
