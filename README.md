# They Are Billions Unofficial Multiplayer Mod (TABMP) - community fork

A fan-made co-op multiplayer mod for **They Are Billions**: two or more players play the same map together over the
internet or a LAN.

**To install,** unzip the release into a folder anywhere: the mod works from any folder. A folder with the game's
files is recommended, for example `They Are Billions\TABMP` inside the game's folder: the mod then finds the game by
itself.

> **This is a fork.** TABMP was created by **[Tanaille](https://github.com/Tanaille)**. The original project, its
> history and its releases are at **[Tanaille/TABMultiplayer](https://github.com/Tanaille/TABMultiplayer)**. This
> fork starts from the original's 0.20.1 and adds the changes listed below. Everything else, including the lockstep
> engine, the deterministic simulation, multi-colony, repairs and resyncs, the launcher and the tooling, is
> Tanaille's work. If you enjoy the mod, consider supporting the original author:
>
> [![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/H8C52BME31)

> **Unofficial.** This mod is not made, affiliated with or endorsed by Numantian Games. "They Are Billions" is a
> trademark of Numantian Games.
>
> **You need your own copy of the game.** Every player needs They Are Billions installed (GOG V1.1.4 or the Steam
> version). The mod contains none of the game's code or files. It works with the game installed on each player's
> PC.

![The launcher](docs/images/launcher-play.png)

![Game setup with the map preview](docs/images/launcher-map-preview.png)

## What this fork changes

All the details are in [CHANGES.md](CHANGES.md). In short:

### In-game HUD, rendering and multiplayer pacing (0.26.3)
- **In-game HUD:** the game keeps its original controls, minimap and tooltips. In co-op, the Telegraph
  stays at the upper left and the team and trade drawer at the upper right. Hold the backtick key for the roster,
  press **Ctrl+Shift+S** for the team ledger, **Ctrl+Shift+T** to trade between colonies,
  **Ctrl+Shift+N** for the network panel or **Ctrl+Shift+L** for performance details.
- **Options > Display > Use Direct3D 11** enables the experimental renderer on this PC. The default is the
  game's Direct3D 9 renderer. Players can mix both in a session. Direct3D 11 needs a feature level 11.0 GPU and
  the [DirectX June 2010 runtime](https://www.microsoft.com/en-us/download/details.aspx?id=8109).
- The launcher starts at **30 ticks/s** with **Client simulation off** every time it opens. Hosts can
  change both for the current session. The renderer choice is remembered separately.
- Slow PCs can catch up without skipping simulation steps or rendering
  an extra frame just to wait for physics.

### Steam integration and a new launcher (0.21)
- **Steam parties:** create a party from the launcher and invite Steam friends (with their names and avatars).
  Everyone readies up, the host presses Start, and everyone's game starts by itself.
- **No port forwarding with Steam:** the mod's connection is carried over Steam's relayed peer-to-peer network.
  Direct IP and invite links still work, for GOG players and anyone without Steam.
- **Steam Play button:** one click sets the game's Steam launch option, so Steam's Play button and accepted invites
  open the mod (**Steam & tools > Steam integration**, or **Fix it** on the Play page's banner when it isn't set).
  The game's own files are not changed.
- **New launcher:** a window in the game's own art with Play, Game setup, Options, Steam & tools and About pages.
  The original window is still there as the Classic launcher (**Steam & tools > Classic launcher**), for
  diagnostics, bug reports and replays.
- **Steam names:** with Steam, your in-game name is your Steam name.

### Co-op panel, trading, launcher-only setup and map previews (0.23)
- **Co-op panel** in the game's own HUD art, with Team and Trade buttons: send supplies to a teammate with the
  mouse.
- **Game-style markers:** command centers on the minimap and the other players' cursors use the game's own art in
  their team's colour.
- **The launcher starts everything:** a train follows loading progress until everyone is in sync. Press **Tab**
  to see connection details or **Esc** twice to leave. The launcher opens again after the game.
- **No log text in the game:** notices and diagnostics go to the log only.
- **Only players pause:** the game's own windows no longer pause the game for everyone.
- **Steam invites** pop up as a card (in the launcher and in the game) with a Join button.
- **2 to 8 players** (0.24: teams by colour).
- **The launcher in the game's style**, with a picture for each map and a **map preview**: see the map from above
  in the game's art (forest, mountains, resources, the infected, the colonies), zoom in and look around before you
  host it. Recent maps show their pictures.

### Trade slider, update button and party slots (0.23.1)
- **Trade slider** from nothing to all you have; the part beyond your teammate's free storage is red and only what
  fills it is sent. The trade tax is now **25%**.
- **Update button** in the launcher: gets the newest release from this fork, installs it and restarts.
- **Party slots:** eight slots in the Steam party (0.24); click a + to invite a friend.
- **Smaller command center medallions** on the minimap and in the map previews.

### Saves, auto-save and waves (0.23.2)
- **Saves fixed:** a joining player's saves are complete, everyone gets their own colony back when a save is
  loaded, and no more frozen, unkillable units after loading.
- **Auto-save** every 1-30 minutes (Options).
- **Waves for every colony:** each colony's share of a wave comes from its own side and heads for it.
- **Network log and crash/desync dumps** for bug reports, and a **new loading screen**.

### Host and join flows, sync hint (0.23.3)
- **Clear host / join roles** in the launcher: only the host chooses the game, with **New game** and **Load save**
  (a save picker showing who played each save).
- **Sync hint:** a small "Waiting for <name>" / "Out of sync" / "Resyncing" plate shows only while it happens.
- **Unit counters and "Repair all"** count only your own colony.

### Copy the last game's logs (0.23.4)
- **Steam & tools > Copy the last game's logs** puts a zip of the last game's logs (every player's) in the clipboard:
  paste it into your bug report.

### Teams by colour, 8 players, save pictures (0.24.0)
- **Teams by colour:** every player picks a colour in the lobby (their avatar's outline). The same colour = the
  same colony, shared; a colour of your own = a colony of your own. Up to **8 players**.
- **Lobby menu:** right-click a player to open their Steam profile; the host can also make them host or remove them.
- **Game setup** is for the party's host (or a direct host) and only sets up new games; saves are loaded from the
  "The game" box.
- **Save pictures:** a save keeps a picture of each player's base; the launcher shows yours in the save picker, and
  party members see their own base when the host picks a save.
- **Host left:** when the host leaves, the other players' games save and go back to the launcher.
- **Game names** default to the map's name ("The Deep Forest co-op", "... co-op 2").
- **Resumed saves keep their teams** (0.24.1): saved players get their colour back; new players join a team.

### Game over for everyone, friends' parties, freeze reports (0.24.2)
- **A fallen command center ends the game for every player**, at the same moment on every PC.
- **Join a friend's party** from "Friends playing", no invite needed; invites can be sent again after 3 s.
- **Ready / Not ready** on every party slot, and a new loading bar with a piece per step.
- **Auto-save every 5 minutes and all logs on** by default, with freeze reports for bug reports.
- **Destroying a structure asks first** (0.24.3).
- **Fewer desyncs** (0.24.4): a right click on the minimap and saving the game (a player's save, the game's own
  20-minute backup) no longer put the games out of sync.

### Back to the party, a horde per colony, kills, single player (0.24.5 - 0.24.14)
- **Continue** after a game takes everyone back to the same Steam party, ready; a **Make host** there sticks.
- **Space** pauses and unpauses in co-op too.
- **A full horde per colony** for every wave and swarm, each from its own side with its own minimap icon.
- **Kills** in the team panel: each colony's zombie kills, 1 point of the score each.
- **Play single player** from the launcher, without a party.
- **A starting window** until the game shows, and a loading screen with a turning gear, the steps scrolling in its
  card and a bar whose pieces follow how long each step takes.
- **What's new** after an update (again from **About > What's new**), and the release notes before installing one.
- **Fixes:** the game port is freed when the game closes, a joining player's pause no longer desyncs, and closing
  Steam under the launcher no longer keeps Steam from signing in again.

### In the game (0.22)
- **Player colours and cursors:** you see your teammates' cursors in their colour with their name. Every colony's
  buildings show on the minimap in its team's colour, and command centers carry the team's names.
- **Team panel** in the game's HUD (**Ctrl+Shift+S**): each colony's colonists, army, kills, losses and a score.
  - The score adds buildings, population and zombies killed.
  - It subtracts destroyed buildings and killed units.
  - It is the same on every PC.
- **Sending supplies** (**Ctrl+Shift+T**, multi-colony): give gold, wood, stone, iron or oil to a teammate, with a
  25% tax (0.23.1).
- **Up to 8 colonies** (0.24: one per colour team), and the map grows to fit.
- **Waves for every colony:** each colony gets a full horde from its own side (0.24.7; the swarms too, 0.24.9).
- **Fallen colonies:** a colony that loses its command center ends the game for every player (0.24.2).
- **Quieter co-op:** your teammates' unit deaths, alarms and actions no longer play sounds on your PC.
- **Cleaner screen:** at most a few short notices that fade out; diagnostic details go to the log.

### Desync fixes (0.20.1.1)
- **Multi-colony start:** the second command center got the host's extra food and energy on one PC only.
- **Colonists:** where workers walked depended on the multi-core simulation's thread timing.
- **Energy:** the "not enough energy" check now goes through buildings in a fixed order, per colony.
- **Desync repairs:** they are retried instead of escalating straight to a full resync.

## What the original mod does

- **Co-op for 2+ players.** Players either share one colony or each have their own (multi-colony). The original
  allows 3 to 8 players as an experimental mode; this fork supports 2 to 8, in teams by colour.
- **Hosting and joining:** invite links, automatic UPnP port forwarding and a firewall check, from the launcher.
- **Staying in sync:** if the games ever drift apart, the host repairs the difference in place. If that fails, it
  saves the game state and sends it to the others again.
- **Seeing your partner:** their order markers, building placements ("ghosts") and map pings in their colour.
- **Responsive units:** units are drawn at your frame rate, and your move orders answer at the click instead of a few
  ticks later (see [docs/move-prediction.md](docs/move-prediction.md)).
- **Larger maps:** options for map size, how many zombies the map gets and which types (see
  [docs/map-size-and-zombies.md](docs/map-size-and-zombies.md)).
- **The launcher:** it remembers your settings and keeps a list of the maps you've played; the Classic launcher
  builds bug reports.

## Installing and playing

1. Download the latest zip from this fork's [Releases](https://github.com/Hime7864/TABMultiplayer/releases) and
   unzip it into any folder. A folder with the game's files (e.g. `They Are Billions\TABMP`) is recommended.
2. Start **They Are Billions Unofficial Multiplayer Mod.exe**. The first time, it finds the game by itself or asks
   where it is installed.
3. **With Steam:** on the Play page, create a party and invite your friends. Once everyone is ready, the host
   presses **Start game**. If the Play page says Steam's launch options don't start TABMP, press **Fix it** so
   Steam's Play button and invites open the mod.
4. **Alone:** press **Play single player** next to Create party for the plain game.
5. **Without Steam (or by IP):** open **Advanced / direct IP**.
   - **Host:** pick Host and set up the map in **Game setup**, then send the invite link.
   - **Join:** paste the invite link, or type the host's address, port and password.

**Custom maps (experimental):** as host, pick **Game setup → Custom level** and select a local editor level or a
subscribed Steam Workshop level. Everyone shares one colony. The host answers any opening dialog before sharing the
game. Install the same level on every PC for its text, pictures and sounds. Avoid levels with mid-game dialogs:
their choices and timing aren't synchronized yet.

Every player needs the same TABMP version; the launcher's **Update** button installs the newest. GOG and Steam
players can play together over Advanced / direct IP. For a direct host, the launcher must be allowed through the
Windows firewall and the router port must be open. UPnP usually opens it automatically; otherwise forward the port
by hand. Steam parties need neither.

`README-TABMP.txt` in the release has the version history, and `COMMAND-LINE.txt` lists the command-line options.

**Startup problems:** `DXVision.dll` is inside `TheyAreBillions.exe`. TABMP creates `engine\DXVision.TABMP.dll`
when you start the game, not when you open the launcher. Don't copy it from another installation. If startup
fails, attach `logs\TABMP_launcher.log` and the latest game log (`logs\TABMP_*.log`, if created). Both logs
identify Wine Mono when detected.

## How it works (briefly)

- On each player's PC, the mod takes the engine (`DXVision.dll`) out of that player's own `TheyAreBillions.exe` and
  adds the mod's hook calls to it with Mono.Cecil (the "woven" engine, cached in `engine\`). Nothing of the game is
  redistributed.
- The game's own code is patched at runtime with Harmony. The game is obfuscated, so the mod uses a name map per
  supported game build (`TABMP.namemap*.tsv`) to find the members it patches.
- The hooks make the simulation deterministic: seeded random numbers, simulation ids, path finding at fixed points in
  the tick, a physics world rebuilt in a fixed order, and a fixed update order. A multi-core option updates map tiles
  in parallel without changing the result.
- Steam (this fork) uses the game's own Steamworks.NET and Steam libraries in the launcher. Steam parties are Steam
  lobbies, and the mod's TCP connection is tunnelled over Steam P2P through a local port, so the multiplayer code
  itself is unchanged.

The source is commented throughout. Good places to start are `TABMP.MP/Session.cs` (the multiplayer session),
`TABMP.Sim/Driver.cs` (the tick) and `TABMP.Sim/SimContext.cs`.

## Building from source

You need Windows, the [.NET SDK](https://dotnet.microsoft.com/download) (any recent version; it builds for .NET
Framework 4.8) and your own copy of They Are Billions (GOG V1.1.4 or Steam).

```
build.cmd -GameDir "C:\Program Files (x86)\Steam\steamapps\common\They Are Billions"
```

The result is `dist\TABMP-<version>\` (run the exe in it) and `dist\TABMP-<version>.zip`.

The mod is compiled against the game's engine with the mod's hooks woven in. That engine is the game's code, so it
isn't in this repository. On the first build, `tools/MakeRefs` makes it from your copy of the game, exactly as the mod
does at runtime, and keeps it in `refs/`, which is never committed. The build also keeps the game's Steamworks.NET
and SlimDX references there. Run with `-RefreshEngine` after a game update. Harmony and Mono.Cecil come from NuGet.
On Linux, `build.sh` builds the same, but it needs the `refs/` made on Windows.

### Layout

```
mod/TABMP.LS2/            the mod (TABMP.Multiplayer.dll)
  TABMP/                  start-up, configuration, game patches, overlay, logs
  TABMP.Game/             access to the game's obfuscated code
  TABMP.Net/              connections, handshake, messages, UPnP, status server
  TABMP.Rendering/        Direct3D 11 desktop renderer, sprite batches and image handling
  TABMP.Sim/              the deterministic simulation: tick driver, checksums, state capture, tracing
  TABMP.MP/               the multiplayer session, lockstep, repair, in-game menu and co-op features
  TABMP.Weaving/          weaving the hooks into the player's engine
mod/TABMP.LS2.Launcher/   the launcher (the exe)
  TABMP.Launcher/Ui/      the WPF launcher window (this fork)
  TABMP.Launcher/Steam/   Steam: sign-in, parties, P2P tunnel, launch option (this fork)
mod/dist-files/           files shipped with the release
tools/MakeRefs/           build tool: makes the engine (and Steamworks.NET) to compile against from your game
tools/multi-test.ps1      multi-player stability test: a host and several joining games played by the test bot
tools/zombie-test.ps1     zombie population test: the same map with every combination of the larger-map options
docs/                     player-facing write-ups (larger maps and zombie scaling, move prediction)
```

## Bug reports

- **Problems with this fork's features** (Steam parties, the launcher, the co-op features above): open an
  [issue here](https://github.com/Hime7864/TABMultiplayer/issues).
- **Everything else:** see the [original project](https://github.com/Tanaille/TABMultiplayer/issues).
- **Making a report:** **Steam & tools > Copy the last game's logs** puts every player's logs of the last game in
  the clipboard as a zip, or the Classic launcher's **Diagnostics > Create bug report** makes a zip on your desktop
  with the logs and the latest recordings. By default they remove your user name, PC name and public IP address.

## Credits

- **[Tanaille](https://github.com/Tanaille)**: TABMP itself, the original
  [TABMultiplayer](https://github.com/Tanaille/TABMultiplayer).
- **This fork:** desync fixes, Steam integration, the new launcher and the co-op features listed above.
- **Libraries:** [Harmony](https://github.com/pardeike/Harmony) and [Mono.Cecil](https://github.com/jbevain/cecil).
- **They Are Billions:** © Numantian Games.
