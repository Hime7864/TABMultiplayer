# TAB Multiplayer

**Co-op survival for [They Are Billions](https://store.steampowered.com/app/644930/They_Are_Billions/) on Steam.** Build your own colony, send supplies to a friend, and hold the line together. If your Command Center falls, the others can still win. The team loses only when the last one falls.

**[Download TABMP 1.1.3 for Windows](https://github.com/Hime7864/TABMultiplayer/releases/download/v1.1.3/TABMP-1.1.3.zip)** · [All releases](https://github.com/Hime7864/TABMultiplayer/releases) · [Report a problem](https://github.com/Hime7864/TABMultiplayer/issues)

> **Already playing co-op?** Close the game on every PC, extract the new ZIP and choose **Update / repair** in the new patcher. Keep `TAB-Coop.backup` in place. Everyone in the party must update before playing together.

[![Four ready colonies in a private Steam party, with colors and starting positions on the shared map](docs/images/party.jpg)](docs/images/party.jpg)

## Install and play

Every player needs **64-bit Windows, .NET Framework 4.8, the Steam version of They Are Billions 1.0.14.29, and the same co-op release**. This replaces the old TABMP launcher. Don't run the two together.

1. Close the game. Download **TABMP-1.1.3.zip** from Releases, not GitHub’s *Source code* archive. Extract it outside the game folder.
2. Open **TAB Co-op Patcher.exe**. Check the detected Steam folder, or use **Browse** and select the main `TheyAreBillions.exe`. Choose **Install for Steam**.
3. Press **Play** in Steam. Pick **Multiplayer** on the title screen, then **Create party**. No separate launcher is needed after installation.
4. Invite up to three Steam friends, or choose **Start solo**. Everyone picks a color and can enlarge the preview. Guests choose **Ready**; the host chooses **Start game**. Changing the map resets readiness.

> **What changes on disk?** The patcher backs up the original executable, configuration and affected libraries to `TAB-Coop.backup` before replacing the main executable. Keep that folder. **Update / repair** reapplies the patch; **Uninstall** restores the originals without removing your co-op saves. If the installer rejects a modified game, verify the files in Steam first.

## Choose your starting ground

Pick one of six environments, a map from 256 × 256 to 512 × 512, 80–150 days and 20–150% infected. Enter a seed or reroll it. The preview shows terrain, resources, infected and the party’s starting positions.

> **Playing on a laptop?** Start at **256 × 256 with 50% infected**. A 512 × 512 map has four times the area. More infected means more AI and collision work, and one slow PC can hold up the whole party. The lobby's CPU load estimate is a guide, not an FPS prediction.

**PC benchmark:** Open **PC benchmark** in the party or Game setup and choose **Test this PC** on each computer. The game measures how many routes its pathfinder can solve per second on a fixed obstacle course. Higher is faster. Only the score is shared, not system details. The test is optional and does not measure GPU performance.

The recommendation uses the **lowest usable score** after everyone tests. It sets aside 8% of the host's measured score per guest for networking (none solo, up to 24% with four players). This is a safety margin, not measured Steam usage. The host can **Apply settings** to change just map size and infected population. This resets readiness like any map edit. Saved and Workshop maps keep their own settings.

| [![Game setup with six environments, seed, map size and survival settings](docs/images/setup.jpg)](docs/images/setup.jpg) | [![Expanded map with four marked starting locations and a resource key](docs/images/terrain.jpg)](docs/images/terrain.jpg) |
|:---:|:---:|
| **Game setup** | **The party’s map preview** |

- **Even** — spaced clearings with matching starting resources.
- **Balanced** — natural clearings with reachable wood and stone for every colony.
- **Random** — start on the terrain the map generates, without the resource guarantee.
- **Clustered** — start within supporting distance of each other, with independent clearings and starting resources.

**Steam Workshop:** in **Game setup → Workshop maps**, choose an installed exterior survival map or generated survival scenario. Guests can subscribe or download through Steam from the lobby. The actual map file must match on every PC before anyone can start, resume or reconnect. Everyone can enlarge the terrain preview. Starting markers show the independent Command Centers. If there's not enough connected land for your party, the lobby keeps the preview and explains why you can't start. Choose **Generated map** to return to the normal settings.

**Scripted maps:** the first surviving colony answers shared scenario prompts. Play waits for the answer, and each living colony gets the map's starting supplies and shared reward packs. Personal interactions and custom Command Center choices belong to the player who triggered them. Campaign trains and interior missions aren't supported. Co-op still ends only when the last Command Center falls, not on a single-player win or loss trigger.

| [![A guest's enlarged Workshop preview with four colony locations](docs/images/workshop.jpg)](docs/images/workshop.jpg) | [![Four PC benchmark scores, the host reserve and recommended settings](docs/images/benchmark.jpg)](docs/images/benchmark.jpg) |
|:---:|:---:|
| **Workshop map preview** | **Party benchmark** |

## One map, independent colonies

Each player controls their own Command Center, buildings, army, research and stockpiles. Allies can defend the same front without taking orders away from each other. The game uses Direct3D 11, with uncapped rendering and a shared fixed-step simulation. Orders stay locked until everyone has loaded.

**Colony audio (1.1.3):** You'll hear your own unit voices, work, construction and alerts, not your allies' actions. Infected, environmental sounds and shared events remain audible. This changes playback only: noise still attracts infected as before.

**Rescue:** clear infected and scavengers within eight tiles of a fallen Command Center. Keep a surviving ally’s army unit within six tiles for eight uninterrupted simulation seconds. Leave the footprint empty. The original owner gets the center back, not the rescuer. Losing the last center still ends the game immediately.

| Control | In the match |
|:---|:---|
| **Alt + left click** on terrain or minimap | Send a short-lived ping in your colony color, even while paused. Teammates’ camera outlines appear on the minimap. |
| **F9** | Jump to the latest active ping. |
| **F8** | Toggle FPS, process CPU, simulation ticks and work time, ping, input lead and who the game is waiting for. |
| **Ctrl + Shift + R** | Request a complete resync from the host’s last committed turn. |
| **F11** while a guest is missing | Host sends a fresh Steam invitation to the missing player. |

The host adapts input delay to measured Steam round trips, including the trip through the host between guests. This changes when an order is sealed, not simulation speed or the rendering frame rate.

[![A developed colony with farms, workshops and housing on day eleven](docs/images/colony.jpg)](docs/images/colony.jpg)

**Mayors belong to your colony.** At 30, 200, 600 and 1,200 colonists you choose between two candidates. Only you get their technology, free units, supplies or stat improvements. If two colonies qualify together, both can choose at once. The simulation waits for the last choice.

| [![Two mayor candidates with different benefits](docs/images/mayors.jpg)](docs/images/mayors.jpg) | [![Score drawer listing the four colonies, armies, losses and team score](docs/images/scores.jpg)](docs/images/scores.jpg) |
|:---:|:---:|
| **Choose your mayor** | **Compare colony scores** · Ctrl + Shift + S |

**Trade** gold, wood, stone, iron or oil with a surviving ally. Choose a recipient and amount, then check what they'll receive after the 25% fee. The panel accounts for the recipient's remaining storage.

| [![Sending gold and previewing the fee, delivery and storage balance](docs/images/trade.jpg)](docs/images/trade.jpg) | [![Load screen showing manual and automatic saves for the current party](docs/images/saves.jpg)](docs/images/saves.jpg) |
|:---:|:---:|
| **Trade** · Ctrl + Shift + T | **Load a matching save** |

## Continue a game

- **Save:** the host opens **Esc → Save Multiplayer**. If a player disconnects during play, the host also attempts a recovery save. This can't recover a host process that was killed or crashed.
- **Reconnect:** if a guest drops out, stay in the game. The host pauses the match and reserves the original seats for three minutes. Reconnect with the same Steam account and accept the host's invitation. The game restores the map and replays committed orders; unconfirmed orders must be reissued. There is no host migration.
- **Resync:** the game first tries to correct small stock and health differences in place. Otherwise everyone rebuilds from the same map and order history. This may take time on long matches. Input stays locked until the restored colonies agree. If the simulation diverges again immediately, the match stops rather than continuing with different worlds.
- **Load:** reassemble the exact same Steam accounts in a party. The host chooses **Load game**. Only compatible local saves appear. Steam IDs restore the original seats, even if people join in a different order. The host needs the save file.
- **Where:** `%LOCALAPPDATA%\They Are Billions Co-op\Multiplayer saves`. The co-op profile is separate from the vanilla profile. Start a fresh world when moving from the old launcher or a shared-mayor build.

If a match reports different colony states, keep the turn number, seed, player count and each player's `CoopDesync.txt` and `ZXLog.txt` from the co-op profile. Check logs for personal information before posting an [issue](https://github.com/Hime7864/TABMultiplayer/issues).

**If the game crashes (1.1.3):** Paste `%LOCALAPPDATA%\They Are Billions Co-op\Crashes` into File Explorer. Keep the newest matching `.dmp` and `.txt` together. The text includes the build ID, exception details, recent log output and, during co-op, the seat, map and turn. If the profile folder was unavailable, check `%TEMP%\They Are Billions Co-op\Crashes`. Forced termination and power loss can't produce a report.

Nothing is uploaded by the mod. Dumps contain stack memory, and logs may include names and local paths. Share the pair privately with a trusted debugger, not in a public issue.

<details>
<summary>Source, building and verification</summary>

The public tree contains the [multiplayer simulation and Steam party code](Source/TheyAreBillions), [Direct3D 11 renderer](Source/DXPlatform_Desktop/DXPlatform_Desktop), [patcher](Source/CoopPatcher) and [checks](Source/CoopChecks). It does not redistribute the base game source, art archives or a standalone copy of the game. Release patches are built against the original Steam executable.

With the .NET 9 SDK, .NET Framework 4.8 targeting pack and this release already installed, run in Windows PowerShell:

~~~powershell
.\Source\Build.ps1 -FromInstalled -Check
~~~

This builds the installer using your installed co-op binaries and verified Steam backup. It compiles the network checks from source and tests install, repair and uninstall in a temporary folder. It does **not** compile a new game. With a complete authorized game and engine source tree, omit `-FromInstalled` to rebuild the game as well. Both modes accept `-GameDir 'D:\SteamLibrary\steamapps\common\They Are Billions'`.

Screenshots are in-game captures from local multiplayer sessions. The local multi-process checks use test identities and the game’s real simulation. They do not measure internet or Steam relay performance.

</details>

---

Unofficial community mod. Not affiliated with Numantian Games or Valve. [MIT](LICENSE) covers the original mod code only. The game, its art and trademarks belong to their respective owners. Third-party components retain their own licenses.
