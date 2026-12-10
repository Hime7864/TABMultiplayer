# What changed in this fork

These are changes on top of upstream TABMP 0.20.1 ([Tanaille/TABMultiplayer](https://github.com/Tanaille/TABMultiplayer)).
Every player in a game needs the same version, and each release below refuses players on the one before.

## 0.22.2

- **Team panel art:** its frame and icons are drawn from the right part of the game's packed images (they showed
  pieces of other art).

## 0.22.1

- **Steam names:** with Steam, your in-game name is your Steam name and can't be changed. Only players without Steam
  (GOG) type a name.
- **Team panel:** it is now part of the game's HUD.
- **Command center labels:** your own no longer says "(you)".

## 0.22.0: colours, cursors, supplies, up to 4 colonies

| Feature | What it does |
|---|---|
| Player cursors | You see the other players' mouse cursors in their colour, with their name, plus a dot on the minimap. Turn off with "Show other players' cursors" (Options). |
| Player colours | In multi-colony, every player's buildings show on the minimap in their colour. Command centers carry their owner's name, and hovering another player's unit or building shows whose it is. |
| Sound isolation | Your teammates' unit deaths, building alarms, construction, research and training notices, and their placement and demolish sounds no longer play on your PC. Gunfire and impacts on screen still do. |
| Sending supplies | **Ctrl+Shift+T** (multi-colony): send gold, wood, stone, iron or oil to a teammate. The receiver gets 90% (a flat 10% tax, rounded down), limited to their free storage. It is a lockstep command, so it runs at the same tick on every PC. |
| Team panel and score | **Ctrl+Shift+S** shows or hides it. It lists each player's colonists, army, losses and score. |
| Fallen colonies | A colony that loses its command center (overrun or destroyed) now shows as fallen on every PC, also after a resync. Everyone gets a notice, and the game ends when the last colony falls. |
| Zombie waves | In multi-colony, each wave's zombies are split evenly between the standing colonies, type by type. The wave's total size is unchanged. |
| Up to 4 colonies | Multi-colony gives one colony per player for 2–4 players. The map grows with 3 or 4 colonies (×1.5 or ×2, up to the engine's 512×512 cells). In the launcher, Game setup > Colonies defaults to "One per player". |
| Cleaner screen | At most 3 short notices that fade out, plus one status line ("Waiting for…", "Resyncing…"). Tick and checksum details go to the log, or to the readout toggled with **Ctrl+Shift+I** (Options: "Show diagnostic info", off by default). |
| Steam party fix | The Direct connect section's big button starts the party's game while you're in a party. Before, a host who pressed it started a game the party never heard of. |

**How the score works:**
- **Adds:** each finished building is worth its resource cost ÷ 10, each army unit its cost ÷ 10 (at least 2), and each colonist 1.
- **Subtracts:** a destroyed building or a killed army unit takes its points off again, so a loss costs twice what it added. A killed colonist costs 1.
- **Same on every PC:** the score is identical on every PC and survives resyncs.

## 0.21.0: Steam parties and a new launcher

- **New launcher window** (WPF, animated) with these pages: Play, Game setup, Options, Steam & tools, and About. The
  old window is still there under Steam & tools > Classic launcher, for diagnostics, bug reports and replays.
- **Steam party** (Steam build): create a party, invite friends from your Steam friends list (with their names and
  avatars), everyone gets ready, and the host starts. The friends' games start by themselves. You can also join by
  accepting the invite in Steam, or with "Join game" on a friend's name in Steam.
- **No port forwarding:** the mod's own connection is carried over Steam's relayed peer-to-peer network, using the
  game's own Steamworks.
- **Steam Play button:** Steam & tools > Steam launch option sets the game's launch option to
  `"<launcher>" %command%`, so Steam's Play button and accepted invites start the mod. Steam is restarted to apply it,
  and its settings file is backed up once as `localconfig.vdf.tabmp-backup`. The game's own files are not changed.
- **Direct connect** (IP, port, or invite link) still works, for GOG players and anyone without Steam.

## 0.20.1.1: desync fixes

- **Multi-colony start:** the second player's command center got the host's extra food (+80) and energy (+20) on the
  host after every load or resync, so the games differed from tick 0.
- **Colonists:** choosing a building to walk to depended on the timing of the multi-core simulation. They now choose
  the same building on every PC.
- **Energy:** the "not enough energy" check that switches buildings off now goes through them in a fixed order, and
  each colony is checked against its own energy.
- **Starting while placing a building:** starting a session with a building placement in hand no longer changes, on
  that PC only, which buildings count as powered.
- **Desync repairs:** a desync soon after a repair is repaired again instead of reloading the whole game. A full
  resync only follows 4 repairs within a minute.

## Building

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -GameDir "C:\Program Files (x86)\Steam\steamapps\common\They Are Billions"
```

`build.ps1` makes `refs\` from your game: the woven engine, plus the game's `Steamworks.NET`, which the launcher
compiles against and loads from the game at run time. It then builds `dist\TABMP-<version>\` and its zip.
