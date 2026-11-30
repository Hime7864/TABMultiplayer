# They Are Billions Unofficial Multiplayer Mod (TABMP)

A fan-made co-op multiplayer mod for **They Are Billions**: two or more players run the same colony together over
the internet or a LAN.

> **Unofficial.** This mod is not made, affiliated with or endorsed by Numantian Games. "They Are Billions" is a
> trademark of Numantian Games.
>
> **You need your own copy of the game.** Every player needs They Are Billions installed (GOG V1.1.4 or the Steam
> version). The mod contains none of the game's code or files. It works with the game installed on each player's
> PC.

## What it does

They Are Billions is single-player only. TABMP makes it a deterministic **lockstep** co-op game: every player's PC
runs the full simulation, only the players' orders travel over the network, and every tick is checked to make sure
all the games stay identical.

- **Co-op for 2 players.** Both control the same colony. Either player can pause; mayor choices are a vote.
  3 to 8 players is an experimental mode.
- **Hosting and joining:** an invite link to share, UPnP port forwarding, a firewall check, and hosting or joining
  from the game's own main menu.
- **Staying in sync:** if the games ever drift apart, the host repairs the difference in place within a few seconds.
  If that fails, it sends its game to the others again.
- **Automatic input delay** that follows the connection's round trip.
- **Seeing your partner:** their order markers, building placements ("ghosts") and map pings in their colour.
- **The launcher:** it remembers your settings, keeps a list of the maps you've played, installs updates from the
  GitHub releases and builds bug reports.

## Installing and playing

1. Download the latest release zip from [Releases](https://github.com/Tanaille/TABMultiplayer/releases) and unzip
   it into any folder. It doesn't have to be inside the game folder.
2. Start **They Are Billions Unofficial Multiplayer Mod.exe**. The first time, it finds the game by itself or asks
   where it is installed.
3. **Host:** pick Host, then Copy invite link and send the link to the other player. Start a game.
   **Join:** pick Join and paste the invite link, or type the host's address.

Every player needs the same TABMP version and the same game build: GOG and Steam players can't play together. The
host must let the launcher through the Windows firewall, and needs its router port open. UPnP usually does this
automatically.

`README-TABMP.txt` in the release has the version history, and `COMMAND-LINE.txt` lists the command-line options.

## How it works (briefly)

- On each player's PC, the mod takes the engine (`DXVision.dll`) out of that player's own `TheyAreBillions.exe` and
  adds the mod's hook calls to it with Mono.Cecil (the "woven" engine, cached in `engine\`). Nothing of the game is
  redistributed.
- The game's own code is patched at runtime with Harmony. The game is obfuscated, so the mod uses a name map per
  supported game build (`TABMP.namemap*.tsv`) to find the members it patches.
- The hooks make the simulation deterministic: seeded random numbers, simulation ids, path finding at fixed points in
  the tick, a physics world rebuilt in a fixed order, and a fixed update order. A multi-core option updates map tiles
  in parallel without changing the result.

The source is commented throughout. Good places to start are `TABMP.MP/Session.cs` (the multiplayer session),
`TABMP.Sim/Driver.cs` (the tick) and `TABMP.Sim/SimContext.cs`.

## Building from source

Requirements: the .NET SDK (for building .NET Framework 4.8), bash and zip.

Two kinds of files are needed that aren't in the repository:

- `lib/0Harmony.dll` and `lib/Mono.Cecil.dll`: copy them from a release zip.
- `refs/DXVision.woven.dll`, the engine to compile against. It comes from your own game: run a release of the mod once
  and copy the `engine\DXVision.TABMP.dll` it creates to `refs/DXVision.woven.dll`.

Then run `./build.sh`. The mod and the launcher are in `dist/TABMP-<version>/` and the zip is in `dist/`.

```
mod/TABMP.LS2/            the mod (TABMP.Multiplayer.dll)
  TABMP/                  start-up, configuration, game patches, overlay, logs
  TABMP.Game/             access to the game's obfuscated code
  TABMP.Net/              connections, handshake, messages, UPnP, status server
  TABMP.Sim/              the deterministic simulation: tick driver, checksums, state capture, tracing
  TABMP.MP/               the multiplayer session, lockstep, repair, in-game menu and co-op features
  TABMP.Weaving/          weaving the hooks into the player's engine
mod/TABMP.LS2.Launcher/   the launcher (the exe)
mod/dist-files/           files shipped with the release
```

## Bug reports

Open an [issue](https://github.com/Tanaille/TABMultiplayer/issues). The launcher's **Diagnostics > Create bug
report** makes a zip on your desktop with the logs and the latest recordings. By default it removes your user name,
PC name and public IP address.
