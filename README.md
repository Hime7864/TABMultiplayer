# TAB Multiplayer

**Co-op survival for [They Are Billions](https://store.steampowered.com/app/644930/They_Are_Billions/) on Steam.** Build your own colony, send supplies to a friend, and hold the line together. If your Command Center falls, the others can still win. The team loses only when the last one falls.

**[Download TABMP for Windows](https://github.com/Hime7864/TABMultiplayer/releases/latest)** · [All releases](https://github.com/Hime7864/TABMultiplayer/releases) · [Report a problem](https://github.com/Hime7864/TABMultiplayer/issues)

> **Already playing co-op?** Close the game on every PC, extract the new ZIP and choose **Update / repair** in the new patcher. Keep `TAB-Coop.backup` in place. Everyone in the party must update before playing together.

[![Four colonies in a private party with the host’s starting area in view](docs/images/party.jpg)](docs/images/party.jpg)

## Install and play

Every player needs **64-bit Windows, .NET Framework 4.8, the Steam version of They Are Billions 1.0.14.29, and the same co-op release**. This replaces the old TABMP launcher. Don't run the two together.

1. Close the game. Download the **TABMP** ZIP under **Assets** in Releases, not GitHub’s *Source code* archive. Extract it outside the game folder.
2. Open **TAB Co-op Patcher.exe**. Check the detected Steam folder, or use **Browse** and select the main `TheyAreBillions.exe`. Choose **Install for Steam**.
3. Press **Play** in Steam. On the original title screen, choose **Multiplayer** between **Continue** and **Options** (or press **P**), then **Create party**. No separate launcher is needed after installation.
4. Invite up to three Steam friends, or choose **Start solo**. Everyone picks a color and can enlarge the preview. Guests choose **Ready**; the host chooses **Start game**. Changing the map resets readiness.

> **What changes on disk?** The patcher backs up the original executable, configuration and affected libraries to `TAB-Coop.backup` before replacing the main executable. Keep that folder. **Update / repair** reapplies the patch; **Uninstall** restores the originals without removing your co-op saves. Verifying the game in Steam restores its EXE but leaves the co-op libraries behind, so always finish with **Uninstall** to return to the original game. If the installer rejects a modified game or a damaged backup, verify the files in Steam first.

[![Original title screen with the Multiplayer entry and global infected counter](docs/images/title.jpg)](docs/images/title.jpg)

## Choose your starting ground

Pick one of six environments, a map from 256 × 256 to 512 × 512, 80–150 days and 20–150% infected. Enter a seed or reroll it.

**Preview: My spawn** is the default. Each player sees only the terrain visible from their own starting colony. Even in the enlarged view, your Command Center stays in the middle. No map outline or other starting markers give away your position.

<details>
<summary>Compare two players’ views of the same four-player map</summary>

| [![The host’s gold Command Center between two lakes, surrounded by fog](docs/images/spawn-host.jpg)](docs/images/spawn-host.jpg) | [![The third player’s lime Command Center south of a ridge, surrounded by fog](docs/images/spawn-guest.jpg)](docs/images/spawn-guest.jpg) |
|:---:|:---:|
| **Host · Gold** | **Guest · Lime** |

</details>

The host can click **Preview: My spawn** in the party or game setup, or press **M**, to show the **Full map** and all starts to everyone. Switching views resets readiness but leaves the seed and in-game fog alone. Switching back can’t undo what players have already seen.

> **Playing on a laptop?** Start at **256 × 256 with 50% infected**. A 512 × 512 map has four times the area. More infected means more AI and collision work, and one slow PC can hold up the whole party. The lobby's CPU load estimate is a guide, not an FPS prediction.

**Infected density (1.1.4):** On generated maps larger than 256 × 256, choose how the starting population scales. The percentage setting still applies. These are approximate counts of ordinary infected at the same percentage, not limits on waves or special enemies.

| Density | What changes | 512 × 512 compared with 256 × 256 |
|:---|:---|:---|
| Normal | Original density across the whole map | 4× |
| Balanced | Full density near each start, fewer infected farther out | 2× |
| Fixed | Spread roughly one standard map’s population across the larger map | 1× |

Choose **Fixed** if you want more building room without quadrupling the starting horde. Large maps still cost more to generate and draw. Workshop maps keep their authored population.

**PC benchmark:** Open **PC benchmark** in the party or Game setup and choose **Test this PC** on each computer. The game measures how many routes its pathfinder can solve per second on a fixed obstacle course. Higher is faster. Only the score is shared, not system details. The test is optional and does not measure GPU performance.

The recommendation uses the **lowest usable score** after everyone tests. It sets aside 8% of the host's measured score per guest for networking (none solo, up to 24% with four players). This is a safety margin, not measured Steam usage. **Apply settings** changes only size, infected percentage and density. This resets readiness like any map edit. Saved and Workshop maps keep their own settings.

| [![Game setup with six environments, seed, map size and survival settings](docs/images/setup.jpg)](docs/images/setup.jpg) | [![Expanded map with four marked starting locations and a resource key](docs/images/terrain.jpg)](docs/images/terrain.jpg) |
|:---:|:---:|
| **Game setup · My spawn** | **Optional full map** |

- **Even** — spaced clearings with matching starting resources.
- **Balanced** — natural clearings with reachable wood and stone for every colony.
- **Random** — start on the terrain the map generates, without the resource guarantee.
- **Clustered** — start within supporting distance of each other, with independent clearings and starting resources.

**Steam Workshop:** in **Game setup → Workshop maps**, choose an installed exterior survival map or generated survival scenario. Guests can subscribe or download through Steam from the lobby. The actual map file must match on every PC before anyone can start, resume or reconnect. The same preview switch applies. If the map can't fit your party, the lobby explains why and keeps the terrain hidden in **My spawn** mode. Choose **Generated map** to return to the normal settings.

**Scripted maps:** the first surviving colony answers shared scenario prompts. Play waits for the answer, and each living colony gets the map's starting supplies and shared reward packs. Personal interactions and custom Command Center choices belong to the player who triggered them. Campaign trains and interior missions aren't supported. Co-op still ends only when the last Command Center falls, not on a single-player win or loss trigger.

| [![A guest’s enlarged Workshop preview centered on their own colony](docs/images/workshop.jpg)](docs/images/workshop.jpg) | [![Four PC benchmark scores, the host reserve and recommended settings](docs/images/benchmark.jpg)](docs/images/benchmark.jpg) |
|:---:|:---:|
| **Workshop map preview** | **Party benchmark** |

## One map, independent colonies

Each player controls their own Command Center, buildings, army, research and stockpiles. Allies can defend the same front without taking orders away from each other. The game uses Direct3D 11, with uncapped rendering and a shared fixed-step simulation. Orders stay locked until everyone has loaded.

**Colony alerts:** Attack and infection markers, veteran notices, unit voices and construction sounds belong to the colony involved. You still hear infected, environmental sounds and shared events. Noise attracts infected as before.

**Building:** Preview a Tesla tower to see which tiles would receive power. A standard power plant adds **160 energy** without extending your grid, so its cursor shows the supply gain instead. Generated supply sites have trees cleared around them. Building over crops and finishing the Silent Beholder no longer depend on who is looking at the construction site.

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

- **Save:** the host opens **Esc → Save Multiplayer**. A disconnect also triggers a separate save attempt.
- **Recover after a crash:** the host keeps three rotating recovery saves per Steam party, starting at the first eligible checkpoint after 25 seconds of play, then about every three minutes of simulation time. Pausing doesn't advance the timer. Load the newest completed save; orders after that point are lost. A crash before the first save cannot be recovered from these slots.
- **Reconnect:** if a guest drops out, stay in the game. The host pauses the match and reserves the original seats for three minutes. Reconnect with the same Steam account and accept the host's invitation. The game restores the map and replays committed orders; unconfirmed orders must be reissued. There is no host migration.
- **Resync:** the game first tries to correct small stock and health differences in place. Otherwise everyone rebuilds from the same map and order history. This may take time on long matches. Input stays locked until the restored colonies agree. If the simulation diverges again immediately, the match stops rather than continuing with different worlds.
- **Load:** reassemble the exact same Steam accounts in a party. The host chooses **Load game**. Only compatible local saves appear. Steam IDs restore the original seats, even if people join in a different order. The host needs the save file. Matches started before 1.1.7 keep their original infected routing, so only new matches get the faster final wave.
- **Where:** `%LOCALAPPDATA%\They Are Billions Co-op\Multiplayer saves`. The co-op profile is separate from the vanilla profile. Start a fresh world when moving from the old launcher or a shared-mayor build.

**If colony states differ:** keep the turn, seed and player count. In the co-op profile, collect `CoopDesync.txt` and the corresponding file in `Match Logs` from each player. The last ten match logs survive restarts. During recovery, the host and each guest compare numeric game state to identify the first differing actor and field. An opening mismatch can also produce a compressed `.actors.gz` file. Keep it alongside the log.

**If the game crashes:** Paste `%LOCALAPPDATA%\They Are Billions Co-op\Crashes` into File Explorer. Keep the newest matching `.dmp` and `.txt` together. The text includes the build ID, exception details, recent log output and, during co-op, the seat, map and turn. If the profile folder was unavailable, check `%TEMP%\They Are Billions Co-op\Crashes`. Forced termination and power loss can't produce a report.

The mod does not upload logs or crash dumps. Dumps contain stack memory, and logs may include names and local paths. Share them privately with a trusted debugger, not in a public issue.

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
