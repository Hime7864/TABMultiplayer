# Releasing TABMP (quick start for agents)

A release is: **bump the version → build → commit → tag → push → GitHub release with the zip**.
This is the exact flow used for 0.24.5.

## 0. Prerequisites

- .NET SDK (`dotnet`).
- They Are Billions installed (Steam or GOG). The first build makes `refs/DXVision.woven.dll` from it; use
  `-RefreshEngine` after a game update. `refs/` and `dist/` are gitignored — never commit them.
- **git is not on `PATH` on this machine.** GitHub Desktop bundles it:

  ```text
  C:\Users\<user>\AppData\Local\GitHubDesktop\app-*\resources\app\git\cmd\git.exe
  ```

  Set `GIT=` to that path (or install Git for Windows). Examples below use `"$GIT"`.
- `curl.exe` (ships with Windows) and `jq` (available in the shell) for the GitHub API.

## 1. Version and notes

- `mod/TABMP.LS2/TABMP/ModInfo.cs` — the only version the build reads:

  ```csharp
  public const string Version = "0.24.5";
  ```

- `CHANGES.md` — add a `## x.y.z: title` section at the top (player-facing, one bullet per fix).
- `mod/dist-files/README-TABMP.txt` — add the same release at the top:

  ```text
  TABMP x.y.z (community build). Every player needs x.y.z.
  - ...
  ```

  This file is inside the release zip; update it **before** building.

## 2. Build the release

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File build.ps1 `
  -GameDir "C:\Program Files (x86)\Steam\steamapps\common\They Are Billions"
```

Outputs:

- `dist\TABMP-x.y.z\` — the files to play with
- `dist\TABMP-x.y.z.zip` — the release asset
- a printed SHA-256 (record it in the release notes if useful)

`build.ps1` reads the version from `ModInfo.cs`; the zip name follows it.

## 3. Commit

**Do not use the eval `commit` namespace in this repo.** `core.autocrlf=true` makes the working tree CRLF while
the index is LF, so its hunk attribution sees every file as a whole-file replacement (“pre-existing”) and refuses to
select anything. Use git directly and stage only the intended files:

```bash
GIT=/c/Users/<user>/AppData/Local/GitHubDesktop/app-*/resources/app/git/cmd/git.exe
cd /c/Users/<user>/Documents/GitHub/TABMultiplayer

"$GIT" status --short
"$GIT" add CHANGES.md mod/TABMP.LS2/TABMP/ModInfo.cs \
  mod/TABMP.LS2/TABMP.Net/Peer.cs mod/TABMP.LS2/TABMP.Net/PeerListener.cs \
  mod/TABMP.LS2/TABMP.Net/Secure.cs mod/TABMP.LS2/TABMP.MP/Session.cs \
  mod/dist-files/README-TABMP.txt
"$GIT" diff --cached --stat   # must be small; no whole-file CRLF diffs
"$GIT" commit -m "x.y.z: one-line summary" -m "- bullet
- bullet"
```

Never `git add -A`; keep unrelated working-tree changes out of the release commit.

## 4. Tag and push

```bash
"$GIT" tag -a vx.y.z -m "TABMP x.y.z: one-line summary"
GIT_TERMINAL_PROMPT=0 "$GIT" push origin main vx.y.z
```

Expected output:

```text
   <old>..<new>  main -> main
 * [new tag]     vx.y.z -> vx.y.z
```

`GIT_TERMINAL_PROMPT=0` makes a missing credential fail instead of hanging.

## 5. GitHub release + asset

`gh` is **not** installed here. Use the GitHub API with the credential git already has (GitHub Desktop / GCM).
**Never print the token.**

```bash
CRED=$(printf 'protocol=https\nhost=github.com\n\n' | \
  GIT_TERMINAL_PROMPT=0 GCM_INTERACTIVE=never "$GIT" credential fill 2>/dev/null)
TOKEN=$(printf '%s' "$CRED" | sed -n 's/^password=//p')
API=https://api.github.com/repos/Hime7864/TABMultiplayer
TMPB=/c/Users/<user>/AppData/Local/Temp
TMPW='C:/Users/<user>/AppData/Local/Temp'

# Is there already a release for this tag? (404 = create it)
curl -sS -o "$TMPW/rel.json" -w '%{http_code}\n' \
  -H "Authorization: Bearer $TOKEN" -H 'Accept: application/vnd.github+json' \
  "$API/releases/tags/vx.y.z"

# Create the release (tag must already be pushed).
BODY=$(sed -n '6,12p' CHANGES.md)   # adjust to the new section
jq -n --arg tag 'vx.y.z' --arg name 'TABMP x.y.z' --arg body "$BODY

Download **TABMP-x.y.z.zip** below. Every player needs x.y.z." \
  '{tag_name:$tag,name:$name,body:$body,draft:false,prerelease:false}' > "$TMPB/rel-new.json"
curl -sS -o "$TMPW/rel.json" -w '%{http_code}\n' -X POST \
  -H "Authorization: Bearer $TOKEN" -H 'Accept: application/vnd.github+json' \
  -H 'Content-Type: application/json' --data-binary @"$TMPW/rel-new.json" "$API/releases"

ID=$(jq -r '.id' "$TMPB/rel.json")

# Upload the zip built in step 2.
curl -sS -o "$TMPW/asset.json" -w '%{http_code}\n' -X POST \
  -H "Authorization: Bearer $TOKEN" -H 'Accept: application/vnd.github+json' \
  -H 'Content-Type: application/zip' \
  --data-binary @"C:/Users/<user>/Documents/GitHub/TABMultiplayer/dist/TABMP-x.y.z.zip" \
  "https://uploads.github.com/repos/Hime7864/TABMultiplayer/releases/$ID/assets?name=TABMP-x.y.z.zip"

jq -r '.html_url, .tag_name' "$TMPB/rel.json"
jq -r '.name, .size' "$TMPB/asset.json"
```

**Windows path gotcha:** `curl.exe` cannot see MSYS `/tmp`; use `C:/...` for `-o` and `--data-binary`. `jq` can read
either form.

If `gh` is installed later:

```bash
gh release create vx.y.z dist/TABMP-x.y.z.zip --title "TABMP x.y.z" --notes-file CHANGES-RELEASE.md
```

## 6. Verify

- `git log -1 --oneline` shows the release commit; `git tag -l vx.y.z` shows the tag.
- `git status` is clean (apart from ignored `dist/`, `refs/`, `bin/`, `obj/`).
- The release URL opens and has `TABMP-x.y.z.zip` attached.
- The zip's `README-TABMP.txt` starts with the new version.

## 0.24.5 example

- Commit: `3853b76 0.24.5: host port TIME_WAIT/port-in-use fix, clearer handshake timeout`
- Tag: `v0.24.5`
- Release: <https://github.com/Hime7864/TABMultiplayer/releases/tag/v0.24.5>
- Asset: `TABMP-0.24.5.zip` (3,529,893 bytes)
