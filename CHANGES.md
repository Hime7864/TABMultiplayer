# What changed in this fork

These are changes on top of upstream TABMP 0.20.1 ([Tanaille/TABMultiplayer](https://github.com/Tanaille/TABMultiplayer)).
Every player in a game needs the same version, and each release below refuses players on the one before.

## 0.26.4: startup fixes for Wine Mono and clearer engine errors

- Delays loading Steamworks.NET when opening the launcher and DXVision when starting the game.
  This targets two crashes reported on Proton. Linux/Proton support is still experimental and unverified.
- The launcher and game logs now identify Wine Mono. The launcher no longer reports the embedded
  DXVision.dll as missing.
- Engine errors now explain what to try next and distinguish a failed build from a cache that couldn't
  be saved. If you're testing on Proton, extract the zip into a clean folder without copying DLLs.

## 0.26.3: original in-game HUD and launcher defaults

- Restored the game's original lower bar, minimap, commands, resource meters, alerts and tooltips.
  The Telegraph at the upper left and team and trade controls at the upper right stay as in 0.26.2.
- Each time the launcher opens, it starts at 30 ticks/s with client simulation off. You can change both
  until you close it. Direct3D 9 is the default; choosing Direct3D 11 is remembered.

## 0.26.2: command desk, Direct3D 11 and multiplayer pacing

- New in-game HUD: stock and service controls on the left, a working astronomical clock, commands beside
  the selection, a right-hand minimap and a pull-out team and trade ledger at the top right. Same shortcuts.
- The desk now looks salvaged from a fallen colony. Quick clicks use the button under the pointer, and
  tooltips follow the relocated controls without covering the buttons.

- Try **Options > Display > Use Direct3D 11** on this PC. Leave it off for the game's original renderer.
  Everyone in the same game can choose independently.
- A slow frame no longer costs an extra frame for every background physics step. Players catch up after
  brief delays without skipping simulation updates. The slowest PC can still limit the party's speed.
- The multi-core simulation now uses one worker per physical core by default. Use `--parallel N` to
  choose a different number of workers locally.
- In games with three or more players, clients can send orders while waiting for the host's next tick.
  The host still puts every player's orders into a single agreed order.

## 0.25.20: shared simulation, reconnections and loading

- Starts check the next entity ID and input delay as well as the world. A simulation failure stops play instead
  of advancing with a partial tick. A replay needs matching reference checksums to report success.
- Pauses, network stalls and repairs no longer train the movement predictor. Temporary drawing positions are
  restored before the next simulation update.
- Party games keep orders already sent by a departing player. NetNext passes orders on even while the host
  is waiting and accounts for both legs of a relayed connection. Automatic resume now works in parties too.
- A train tracks the loading stages from launch to play. Press **Tab** for connection details or **Esc** twice
  to return to the launcher. Earlier releases cannot join a 0.25.20 game.

## 0.25.19: verified starts and repairs, movement and shared controls

- Games start or resume only after the players have checked the same starting state. Repairs also check the
  world grids. A failed repair triggers a reload instead of saying the game is back in sync.
- Repeated move orders no longer give a unit a fresh head start on every click. A move that already ran during
  catch-up isn't predicted again. Orders that couldn't be shared no longer run on one PC alone.
- Players using different physics timing settings run commands at the same point in a tick.
- The host settles simultaneous pauses. Simultaneous orders for a shared unit no longer favor whoever launched first.
- Slow network writes no longer block the game thread. Automatic delay filters each connection separately and
  recovers at the same pace at higher tick rates. Pauses don't count as network delay.

## 0.25.18: unit health, movement in combat and experimental custom levels

- **Health is checked** alongside position. Damage that differs between players can now be detected before a unit
  dies. Older recordings still use their original checksums.
- **Move orders** still answer at the click, but the unit's on-screen head start now shrinks as it walks, faster
  after taking damage. When prediction ends, including on death, the remaining difference fades instead of snapping.
- **Two-player games** now balance how early orders arrive on each PC, so one PC isn't left waiting each tick while
  the other has time to spare. Automatic input delay waits longer before dropping a tick on an uneven connection.
- **Game setup → Custom level** lists local editor levels and subscribed Steam Workshop maps. One shared colony.
  The host answers opening dialogs before sharing the game. Install the same level on every PC for its extra content.
  Mid-game script windows and choices are **not synchronized** and can cause desyncs.

## 0.25.17: tick rates 12 to 120, the fog of war at any tick rate, smooth units at high tick rates

- **Tick rate 12 to 120** (it was 15 to 90). 30, the game's own, stays the default, and so does the client
  simulation.
- **Fog of war, health regeneration and the minimap keep the game's pace at any tick rate.** Three of the game's
  methods couldn't take the tick-rate fix: an exception filter in them stops Harmony. They are the map watcher that
  clears the fog of war around a unit, life regeneration (with the damage of standing in water or on a mountain), and
  the minimap's unit colours. They ran at the tick rate's pace:
  - Below 30, a unit whose number didn't line up with the steps the ticks skip never cleared the fog of war around it.
    At 15 ticks a second that was about half the units (those with an odd number), the likely cause of the other
    player's fog of war not updating.
  - Above 30, units regenerated too fast: up to 4 times at 120.

  The engine's own every-N-ticks checks now count in the game's steps (woven into the engine), so every caller keeps
  the game's pace.
- **Units turn at the game's pace at any tick rate:** 540 degrees a second. They turned 18 degrees a tick: 4 times as
  fast at 120, more slowly below 30.
- **No stop-and-jump at high tick rates.** The client simulation drew the units one tick behind and continued past
  the latest tick for at most 35 ms. A tick is short at a high rate (11 ms at 90), so whenever the lockstep waited for
  the other player longer than that, the units stopped and then jumped ahead. They looked worse, and faster, the
  higher the rate.
  - Now the units are drawn from a short buffer of recent ticks, as a networked game draws other players. The buffer
    lengthens when ticks come unevenly (up to 150 ms) and shortens again when they don't.
  - The drawing keeps the wall clock's pace, eased by up to 10% faster or 25% slower.
  - In a simulation of 90 ticks a second with a third of the other player's commits 20 to 80 ms late, frames where
    the units stopped or jumped went from 200 of 1300 to 4.
  - The session report shows how far behind the latest tick the units were drawn, and how often a late tick held
    them.

## 0.25.16: the players' units move at the frame rate, your move orders answer at the click

- **Your units are drawn at your frame rate, not the tick rate.** Each PC draws the players' units (soldiers, heroes,
  workers) between the game's ticks, so their walking, turning and animation move on every frame drawn instead of in
  steps of a tick (33 ms at 30 ticks a second, 67 ms at 15), at any tick rate the host sets. Their life bars, and the
  camera that follows a unit, go with them. A walking unit's speed is drawn even: before, it moved a quarter to half a
  physics step each tick.
- **Your move orders answer at the click.** A right click that moves your units (on the ground or on a friendly unit)
  starts them walking at once, before the order runs in the game a few ticks later. They take the route the game will
  give them (its formation slots and its own path search), at their own speed and turn rate, with their walk
  animation. Once the order runs they stay ahead of the real units by the delay at the same pace: no burst of speed to
  catch up, never pulled back. They stop where the game stops them and the real units walk into them. When the game's
  route differs (another slot, a detour, a push), the difference fades in a fraction of a second instead of jumping.
  Attacks, Shift-queued orders, picking up and entering are not predicted. How it works and what it's based on:
  [docs/move-prediction.md](docs/move-prediction.md). `--no-predict-moves` turns it off on one PC, for that launch.
- **The host turns both on or off:** "Client simulation: On / Off", under the tick rate on the Play page. Like the tick
  rate it's a game rule: every player's game takes the host's choice, and the party sees "client simulation off" in the
  game's summary. Off draws the units as up to 0.25.15: on the ticks, setting off when the order runs.
  `--no-client-sim` turns it off on one PC only, for that launch.
- **Drawing only.** The game itself is unchanged and every player's game stays the same: a unit is drawn between where
  the last two ticks had it (one tick behind, as the game draws its projectiles), or ahead of it while your move order
  is on its way. When the next tick is late, the unit keeps walking and its animation keeps playing for up to half a
  tick or two frames (35 ms at most, a few pixels); it doesn't turn past the latest tick.
- Zombies are still drawn on the ticks. The performance panel (Ctrl+Shift+L) shows the cost: "players' units between
  ticks" in the frame, "client sim" in the tick.

## 0.25.15: the host sets the tick rate, the launcher's way back to stable versions

0.26.0 and 0.26.1 (the free-tick co-op) are withdrawn: this version plays like 0.25.14, with these additions.

- **Tick rate, a game rule:** the host sets how many times a second the game updates, 15 to 90 (30 is the game's own),
  with the slider under "The game" on the Play page (`--tick-rate N` on the command line). Every player's game runs
  the host's rate, and a replay runs its recording's. The game keeps its normal speed at any rate: the steps the game
  takes each tick (movement without physics, projectiles, explosions, building, training and upgrade progress,
  resource generators, burning, the engine's animations) become the tick's share, and the work it does every N ticks
  (AI behaviours, health regeneration, zombie generators, nests, colonists, path checks) keeps its own pace in game
  time. The input delay keeps its size in milliseconds. Above 30, every player's PC does that much more work per
  second; a party member sees the host's rate in the game's summary.
- **Installing another version works again:** the launcher's version list (Steam & tools > Updates) was empty since
  0.25.5 (GitHub's release list wasn't read); it now lists every release. A "Stable versions" row installs 0.25.14 or
  0.24.11 in one click, from their checksums in the launcher, even without the release list.

At the default 30 ticks a second the game runs the same steps as in 0.25.14.

## 0.25.14: frames draw while the tick runs, the performance panel splits the worker threads' work

- **Frames don't wait for every tick:** since 0.25.0 a frame that started a tick waited for it to finish before it
  drew, so drawing never overlapped the tick (the performance panel showed it as "waiting for the last tick"). A frame
  now waits only when another tick is already due (catching up); otherwise it draws while the tick runs, as up to
  0.24.15.
- **Performance panel:** the worker threads' time is split by pass (sorting the entity list, tile order, unit updates,
  sprite steps, positions, checksum), each with its share of the tick, its CPU time and how many threads were busy. The
  CPU line shows the tick's own CPU and the physics step's; "the rest" is mostly the engine's per-frame work on pool
  threads, sound, network and garbage collection.
- **Less CPU in the tick:** the tick sorts its entities (some 77,000 in a big game) with one type lookup each instead of
  two; the sprite animation reads are counted per thread instead of on one counter every worker wrote; on maps with two
  or more command centers, the ownership check every 30 ticks walks the entity list once instead of twice.

The game plays out the same.

## 0.25.13: a performance panel (Ctrl+Shift+L), where to put the mod

- **Performance panel:** Ctrl+Shift+L in any running game shows what each part of the frame and of the tick costs,
  averaged over the last second: the process's CPU by thread (sim workers, main thread, tick thread, the rest),
  garbage collections, every part of the frame (the engine's own scene and drawing, the network, each co-op overlay,
  starting the ticks), every part of the tick (physics, systems, local entities, units, sprites, pathfinding, each
  after-tick hook, the checksum), the worker threads' load, the physics step on its own thread, and the costliest
  systems and entity types. A part over 15% of its frame or tick shows yellow, over 30% red. While the panel shows,
  its lines also go to the log every 10 s (`perf:`), for reports. It only reads timings: the game plays the same.
- **Where to put the mod:** the readmes now say the files work from any folder, and that a folder with the game's
  files (e.g. `They Are Billions\TABMP`) is recommended: the mod then finds the game by itself.

## 0.25.12: the simulation's threads stop busy-waiting, diagnostics off by default

- **The simulation's worker threads no longer spin through every tick.** After each batch of work a worker waited
  0.5 ms before sleeping, longer than most gaps between a tick's 19 batches, so every worker stayed busy for most of
  the tick; it now waits 50 µs. The tick's own thread sleeps while it waits for a batch instead of spinning, a batch
  wakes no more sleeping workers than it has jobs, and the workers run at normal priority, so Windows shares the cores
  with the rest of the game. The game plays exactly the same: a replay of a 0.25.11 game matches 0.25.11's own replay
  on every checked tick.
- **Full diagnostic logging in co-op is off by default** (on for everyone since 0.24.2). It traced every random draw
  behind one lock shared by all the worker threads and hashed the whole world grid every tick. Classic launcher >
  Diagnostics turns it back on to reproduce a bug; the game plays the same either way.

## 0.25.11: units drawn on the tick, automatic input delay and threads

- **No more drawing ahead of the game.** The move prediction (your units drawn moving at the click, before their
  order's tick) and the smoothed drawing between ticks are gone: units are drawn where the game has them, 30 times a
  second. `--no-smooth`, `--smooth`, `--smooth-delay`, `--uneven-physics` and `--no-predict-moves` are gone, and
  Ctrl+Shift+M no longer changes a drawing delay.
- **The input delay is always automatic.** The launcher's input delay choice (LAN / Internet / Long distance) is gone,
  and so are `--delay` and `--auto-delay`: the delay always follows the connection.
- **The simulation runs one worker thread per logical processor** (12 on a 6-core / 12-thread CPU, was 5), not pinned
  to any core: Windows spreads them. The launcher's "Threads on this PC" choice and `--threads` are gone, and with them
  the Options page's "Connection and performance" card and the Classic launcher's Performance card. A resync's state
  capture uses all logical processors but one again.
- **A test's CPU mask no longer sticks:** `--affinity` applies to its own run only. It is no longer saved, so it can't
  pin a later game to some cores.

## 0.25.10: the simulation no longer starves the renderer

- **CPU threads: the simulation now runs on the physical cores** (minus one, for the renderer) instead of the logical
  ones minus two. On a 6-core / 12-thread CPU (Ryzen 5 7600X) that is 5 workers instead of 10: before, ten busy
  simulation threads fought the render thread for six cores, so frames dropped to a fraction of the single-player
  rate while the game paused. The core count is detected at startup and logged ("CPU: 6 cores / 12 threads").
- **The between-tick smoothing no longer walks every entity every frame**: it keeps the list of moving entities and
  refreshes it only when the level's entity count changes (or every 16 frames). On a 125k-entity level that walk was
  the mod's largest per-frame cost.
- **The prediction's sprite hook no longer forces exception handling into the game's per-sprite pass** (its finalizer
  is gone), and it does nothing at all while nothing is predicted.
- New log lines to find slow PCs: `CPU: ...`, `frame parts (last frame, ms): smooth begin / smooth end / predraw /
  sprite calls / frame`, and `Local entities by type: ...` at level load.

## 0.25.9: the drawn unit keeps its lead when the real one sets off

- **No pull back when the real unit sets off.** A unit drawn ahead beside the real unit's route (the route bends
  around something) used to be steered onto the route and lost its lead: the rubber band at the first step. It now
  keeps its place ahead of the real unit and moves alongside the route at the same pace; only the sideways part closes,
  slowly.
- A new order never gets a distance limit smaller than where the unit is already drawn.

## 0.25.8: no rubber band at the first step, no sprint to catch up

- **The first step no longer rubber-bands.** A standing unit really sets off a moment after its order runs; the drawn
  unit used to walk out at full speed, stop, wait and get pulled back. It now eases in, reaching full pace about when
  the real unit sets off (the game's own start time is learned as you play), and is never pulled back.
- **No sprint to catch up.** A drawn unit that is off the real unit's route closes the gap at a small share of its
  speed instead of one and a half times its pace; walking back to a unit that stopped short is at normal pace.
- While the real unit gets up to speed, the drawn one keeps its own pace instead of slowing down with it.

## 0.25.7: the click's movement, rebuilt

- **No more spring feel.** A unit drawn moving at the click now walks at the unit's real travel speed (learned per
  unit type), and once the real unit sets off the drawn one stays a fixed distance ahead of it along its real route,
  at exactly its speed. It arrives early and the real unit walks into it: no catch-up, no fade.
- **Units only walk forward** while they are drawn ahead of their order: they move the way they face, and turn on the
  spot first when they face away.
- **No snap at a new order.** A new click continues from where the unit is drawn; the limit on how far a drawn unit
  may be from the real one is a walk back, never a jump.
- **No double backing:** the drawn unit keeps facing where it is walking until the real unit sets off.
- **The selection circle, shadow, life bar and range ring follow the drawn unit.**
- The drawing is shifted once a frame for the predicted units only (no cost per scene object).
- The log has a "Predict trace" of each predicted order (up to 400 lines a game), for reports.

## 0.25.6: units move at the click

- **Your units are drawn moving at the click**, while the order itself waits for its tick. In 0.25.4 and 0.25.5 this
  head start never took effect (the drawing hook failed to install); only the turn and the walk frames did.
- Each unit heads for the spot the game will send it to. When the order runs, the real unit catches up while the
  drawn one keeps moving forward, at the same pace at any frame rate.
- Only the drawing moves. `--no-predict-moves` turns it off.
- The log's "Predict moves" line now counts the object draws it shifted.

## 0.25.5: units turn and walk at the click, force start, older versions

- **Units turn smoothly at the click** instead of snapping to the target and back. The drawn turn goes the same way
  round as the game's own, waits for the real unit to catch up with it, and never jumps. Each unit turns toward the
  spot the game will send it to.
- **Units start their walk at the click:** a standing unit shows its walk frames while its order waits for its tick.
- **Sprites no longer face the wrong way** when a unit turns across the mirror line without its picture changing.
- Known: the drawn head start (units drawn moving before their order runs) is not active in this version or in
  0.25.4; only the turn and the walk frames are. 0.25.6 turns it on.
- **Force start:** the party's host can start without the players who aren't ready. They get Join game and enter the
  running game.
- **Install another version:** Steam & tools > Updates lists the published releases, older ones included, to go back
  to a version (every player in a game needs the same one).
- **Your internet address is hidden** on the Direct connection card (84.•••.•••.•••) until you click it. Copy and the
  invite still use the full address.
- The log says how many predicted orders met their real order ("Predict moves: ...").

## 0.25.4: smoother move prediction, party buttons on top

- **Your units no longer turn the wrong way at the click.** The predicted turn kept the sprite's old mirror image, so
  units first faced away from the target.
- **No more snap back when the order runs.** Units now set off at a gentler pace, and when the order runs the real
  unit catches up while the drawn one keeps moving forward, slower, until they meet - no jump backwards.
- **A selected group keeps its shape** while it starts moving, instead of every unit heading for the same point.
- **The prediction only moves the picture.** It now shifts where the unit is drawn on screen and nothing else, so it
  can't touch anything the game itself reads.
- **Party buttons on top:** New game / Load save and Ready / Start are now at the top of the Steam party card, above
  the player slots.

## 0.25.3: a snappier co-op, a network panel

- **Less input delay.** The automatic delay crept up to its 400 ms maximum: it added time for every wait, even when
  the wait was a slow PC rather than the connection, and one lag spike held it high for a minute. It now follows the
  round trip of the last few seconds (ignoring the odd spike), counts only waits caused by the connection, and comes
  back down within a few seconds. On a 115-155 ms round trip it stays at 4-5 ticks (130-170 ms).
- **Your units start moving at the click.** A move or attack order still runs at the same moment on every PC, but your
  own units are drawn turning and setting off toward the target right away, then ease into their real position when
  the order runs. Only the drawing changes. `--no-predict-moves` turns it off.
- **Network panel** (top left in a co-op game): ping to each player, the input delay, the game speed, this PC's time
  per tick and fps, and the traffic, with the waiting player shown when the game waits. **Ctrl+Shift+N** hides or
  shows it.

## 0.25.2: a lighter game tick

- **Each game tick costs about a third less** on a big map (measured on a 124,000-entity save: about 25 ms of tick
  work down to about 18.5): the units' update now uses up to 12 of a PC's cores instead of 4, and the animation step
  the tick did for every unit is left to the moment the game needs it. The game's results don't change: a recording
  made before replays identically, tick for tick.
- **A PC that waits no longer stalls on the physics step.** A PC held up by a slow player, or too slow to run two
  ticks in a frame, waited for the physics in place instead of drawing meanwhile.
- The logs show where each tick's time goes (a "tick parts" line every 10 seconds) and the local scenery count, for
  bug reports about a slow game.

## 0.25.1: a slow PC no longer drops to a slideshow, mayor votes stay in sync

- **A PC that can't keep up keeps its frame rate.** 0.25.0 let a PC that fell behind run up to 4 game ticks in one
  frame. A PC whose ticks take longer than the game's 33 ms (one player's took 42 ms) is always behind, so it ran 4
  every frame and drew about 8 frames a second. A frame now runs another tick only while it has time left (50 ms of
  ticks at most): that PC is back to about 21 fps, as in 0.24.15, and a fast PC still catches up. The game still runs
  at the slowest PC's pace.
- **Checksums every 10 ticks instead of every tick.** Every PC hashed the whole game every tick to check the players
  were in step: 2.5-4.5 ms of each tick on a big map. The host decides the interval and every player follows it; a
  desync is now found within 10 ticks (a third of a second). Recordings still check every tick.
- **Mayor votes no longer desync.** With players ahead of the host by the input delay, the host applied the chosen
  mayor at a tick they had already run, so the mayor's bonus came at different times. The choice now travels as an
  ordinary order and every PC applies it at the same tick.
- **Optional new network core (`--netnext`, off by default):** an alternative 3+ player lockstep, for testing. Every
  player needs the same setting.
- Test options: `--tick-cost` (a slower CPU), `--checksum-interval`; `tools\multi-test.ps1` shows each game's tick
  time and can make one PC CPU-bound.
- A new protocol (14): every player needs 0.25.1.

## 0.25.0: networking that scales with the players

- **3+ player games: the host sends one frame per tick.** Before, every player's orders went to the host and the
  host passed them on to every other player, every tick: with 8 players that was 49 messages a tick from the host,
  with 16 it would have been 225. Now each player sends only its own orders to the host, and the host sends each
  player one frame per tick with everyone's orders - the traffic grows in step with the number of players.
- **No more waiting on every player at every tick.** A player waits only for the host's frames; the host runs at most
  half a second ahead of the slowest player, so one late message no longer stalls everyone. The host's input delay is
  automatic now (it was fixed at 100 ms in 3+ player games), set from the slowest player's round trip.
- **The game no longer runs at the slowest player's frame rate.** A tick could only start on a drawn frame, so a PC
  drawing 20 frames a second ran 14 ticks a second instead of 30, and every other player with it. A PC that falls
  behind now runs the ticks due in one frame (up to 4); in a test with 8 players capped from 144 down to 20 fps, all
  ran at the full 30 ticks a second, in sync.
- **The network sends at the tick rate, not the frame rate.** Everything for a player is held and sent as one packet
  right after each tick (or every 67 ms while no tick runs): at most 30 packets a second per player.
- **The Steam connection no longer adds up to 15 ms per hop**: it checked for packets with a 1 ms sleep that Windows
  stretched to 15.6 ms.
- A new protocol (13): every player needs 0.25.0.

## 0.24.15: a liquid loading bar

- **The loading bar is one liquid now.** It was a row of pieces, one per stage, each the same dark-to-light gradient
  stretched again, so it looked repetitive and out of place. The fill is now one object under the bar's glass: the
  HUD's green prerendered as a 32-frame loop of slow waves, tiled and scrolling along while the frames fade into each
  other, with a sheen moving the other way inside it and a warm glow at its leading edge. The stages stay: a fine
  groove at each stage's end, and the rest of the current stage faintly filled and breathing.

## 0.24.14: a launcher look without repeats, an even loading bar

- **No more repeating pattern in the launcher.** The screen behind the pages and in the cards was a small piece of
  the game's HUD screen tiled over and over, so the same smudges showed everywhere. It is now one big texture made
  from that piece: its grime laid out again in random, flipped, softly blended patches, shaded with slow clouds and
  faint streaks, and the screen lines put back unbroken. Each card shows its own part of it, a little darker or
  greener, darker towards its pipes, with the pipe joints in its own places; the copper buttons come in three
  shades.
- **The loading bar moves evenly.** Its pieces had fixed shares that didn't match the steps: the host's "Preparing
  the map" and "Reloading the game" take about 25 s each but had a quarter of the bar, "Waiting for players" takes a
  moment but had 15%; a joining player's "Waiting for the host" takes 26 s but had 8%. The shares now follow the
  median of 10 co-op starts (host: 40/3/40/2/15%; joining player: 2/2/38/6/25/17/10%), and the bar's pace assumes a
  60 s start.
- The README is up to date again (eight party slots, team colours, the 25% trade tax, a horde per colony, kills,
  single player, Fix it, Advanced / direct IP), with new pictures of the launcher.

## 0.24.13: "Fix it" for Steam's launch options works, and a closed Steam is let go

- **"Fix it" (and Steam & tools > Set up) really sets the launch options now.** Closing Steam also closed the
  launcher - Steam ends the game connected to it - before it could edit Steam's settings, so nothing was set and Steam
  stayed closed. A small helper now does it after the launcher has closed: it closes Steam, sets the option, starts
  Steam again and opens TABMP through Steam's Play button.
- **Closing Steam while the launcher is open no longer keeps Steam from signing in again.** The launcher notices
  within 2 seconds, lets go of its Steam connection and forgets the party; start Steam again and press Retry.

## 0.24.12: what's new after an update, a banner for Steam's launch options

- **What's new**: the first start after an update shows what changed since the version you had (from the release
  notes that come with the mod); the About page's "What's new" button shows the last releases' notes again. The
  update question also shows the new release's notes before it installs.
- **Steam's launch options banner**: the Play page tells you when the game's launch options in Steam don't start this
  TABMP (none set, something else, or a TABMP in another folder), with a "Fix it" button that sets them - Steam is
  closed and started again for it, and the launcher reopens through Steam's Play button. Launch options with your own
  extra options around TABMP's count as set.

## 0.24.11: a starting window, single player from the launcher, kills on the team panel

- **"Make host" after a game sticks.** Back from a game the party handed the host role back to the player who hosted
  that game, every time, so nobody else could take it. The old host now asks for it back only once, within 3 minutes
  of the return; after that a "Make host" is kept.
- **A starting window** in the launcher's look (the landscape, the logo, the card and the game's gear) covers the
  seconds between the launcher closing and the game's first picture; it closes once the game has drawn its first
  frames.
- **Single player from the launcher**: "Play single player" next to "Create party" (and on the "Steam party isn't
  available" banner) starts the plain game with its own menus, without a party.
- **The team panel counts kills**: a Kills column per colony, and each zombie killed is 1 point of the score. A kill
  goes to the colony whose unit or tower hit the zombie last. The panel also shows the colonies at once when a game
  starts, not only after the first unpause.
- **The loading screen**: its gear turns, the steps wrap inside the card and the newest stay in view at the bottom,
  and the loading bar has no gaps between its pieces.

## 0.24.10: a joining player's pause no longer desyncs

- **Pausing as a joining player desynced the game** (since 0.24.7 made Space work again). The game adds the paused
  time to the colony of the player who pauses, on that player's PC only; the checksum left that clock bookkeeping out
  for the host's colony but counted it in the other colonies, so a client's pause or unpause was an instant desync.
  It is left out for every colony now.

## 0.24.9: the swarms come at every colony

- **A horde (and its icon) per colony for the swarms too** (the day-13 raid and the ones after it). A swarm comes from
  one side picked at random, and the game picks the side of its next swarm as soon as one is sent: the mod read the
  sides after that pick, so it found the swarm only one time in four - it then came whole out of one generator with a
  single icon, shared between the colonies. The sides are now read before the swarm is sent. The roaming waves
  (from every side) weren't affected.

## 0.24.8: the game port is freed for good

- **The game port no longer stays open after the game closes.** The game started the next launcher with its own
  handles, so the launcher (and the next game in it) inherited the old game's listening socket and kept the port
  open. The launcher is now started through the shell with none of the game's handles, and the listener can't be
  inherited any more.
- **Hosting frees a port that's still taken:** a listener left by an old TABMP launcher or game process is closed (the
  process is ended), a socket this launcher inherited from an older version is closed, and the port is opened again.
  Only a port held by another program is refused, with that program's name.
- The router's UPnP port mappings are removed before the game closes, also on the quick exit after a game.

## 0.24.7: quick restart, a horde per colony, colonists stay home, Space unpauses

- **Quick restart after a game:** Continue on the end screen closes the game at once and opens the launcher back in
  the same Steam party with the same settings; members come back ready, so the host can start the next run right
  away. The party's host gets the party back when it returns; if Steam closed the party (everyone left at the same
  moment), the host makes a new one and the others join it by themselves. Esc twice on the loading screen also goes
  back to the party.
- **One horde per command center:** with two or more colonies every wave (the day-13 raid and later ones) sends a
  full-size horde at each colony, each with its own horde icon on the minimap, instead of one horde (and one icon)
  shared between them.
- **Colonists stay with their own colony:** citizens carry goods only to their own colony's command center,
  warehouses and markets; they walked to another player's town center when it was closer.
- **Space unpauses again** in co-op (the pause key was taken for one of the game's own windows and skipped).
- **A host whose game can't start** (a locked map, a save that won't load) tells the joining players: their loading
  screen shows why instead of "Waiting for the host" for good. Long reasons wrap inside the card.

## 0.24.6: the host exits cleanly and frees the port

- **A host that returns to the launcher releases port 27077 before the process exits.** The listener is closed at the
  start of the shutdown, so the next host can bind even if the old process takes its time to finish exiting.
- **The exit no longer hangs.** Returning to the launcher after a game that had already ended ran the session's end
  sequence a second time from the process-exit handler, where waiting for the game's logic loop deadlocked the exit.
  The shutdown is now one-shot, skips the logic wait while closing, and runs from the menu's exit path instead.

## 0.24.5: the host port and a clearer handshake failure

- **A host that starts a game right after the last one** no longer fails to open its port. The previous session's
  Steam tunnel leaves the game port in TIME_WAIT for a minute or two; it is reused now. A port held by another
  running game is refused with a clear message instead of hosting with no listener.
- **The host waits for the port instead of starting the map:** when the network couldn't start it reports the port
  and retries every 10 s, and the joining player is told when the host's game doesn't answer.

## 0.24.4: the desyncs of real games

Found from the logs of seven desynced games and the game's own code:

- **A right click on the minimap** (send the selected units there) ran on the clicking player's PC only - the units
  walked in one game and stood in the other. It is an order like any other now.
- **Saving no longer desyncs.** Any save on one PC - a player's Save or Save & exit, and the game's own backup save
  every 20 minutes, which every PC makes at a moment of its own - was taken for a desync and ended in a full resync
  (the checksum counted a number the game only writes when it saves). A save in a co-op game also waits for the
  running tick first.
- **Repairs get the time they need:** in a big game the repair was given up after 12 s, just as it was ready (the
  other player's state takes about 10 s to arrive over Steam), and every desync became a full resync. 30 s now.
- **The game-over screen and message come** when a command center falls (they were queued for a tick that never ran).
- **Entity ids** can no longer be mixed up when two threads make one at the same moment (a desync).
- **The host keeps accepting players** after a failed connection attempt (it stopped for good), and a client goes
  back to the launcher after a game that had a resync.
- **Floating-point check:** .NET's maths functions give the same results on every processor now, and each PC's
  fingerprint (its .NET maths, and whether its processor has AVX2 - which the game's physics library goes by) is
  compared when players connect; a difference is shown and logged, not refused.
- **An order that runs outside the lockstep** (an input path nobody captured) is logged with where it came from.
- Messages from other players can no longer make the game allocate huge buffers or loop (bad lengths, a tick far in
  the future); connections that never say hello are dropped in party games too.
- Launcher: removing the firewall rule reports success correctly; a bad seat number in a save's pictures is ignored.
- The test bot (`--bot`) also right-clicks the minimap and saves, through the game's own code.

## 0.24.3: confirm before destroying a structure

- **Destroying a structure asks first** in co-op: the game's own Yes/No window ("Destroy this ...?"). Yes sends the
  order as before; No cancels it. The game's own question (all buildings of a type, or a unique one) is unchanged.

## 0.24.2: game over for everyone, joining friends' parties, freeze reports

- **A fallen command center ends the game for every player** at the same tick: the colony's loss is decided in the
  simulation, and a GameOver message tells everyone (a game that hasn't ended by itself ends there). This replaces
  the "fallen colony, the others play on" rule, after which the clients desynced. No checksums, repairs or resyncs
  run after the game is over. Protocol 12.
- **Join a friend's party without an invite:** "Friends playing" lists your friends' TABMP parties with a Join
  button (disabled with the reason: another version, full, started, removed, or you're already in a party).
- **Invites:** the same friend can be invited again 3 seconds after the last invite (it stayed "Invited" for good).
- **Party card:** without a party it shows only Create party and the friends' parties; in a party every slot shows
  Ready / Not ready (your own pulses until you're ready), and "Waiting for: ..." sits above the buttons. The
  explanatory sentences are gone.
- **Loading screen:** one bar in a piece per loading step (done in green, the current one gold and breathing), paced
  for a start of about 70 s; the gear always turns.
- **Defaults while co-op is still unstable:** auto-save every 5 minutes, the detailed network log and full co-op
  diagnostics on (applied once to existing settings).
- **Freeze reports:** a black box (logs\blackbox_<role>.txt) keeps the last log lines and the player's last actions
  even if the game is killed; a watchdog writes logs\rpc-dump_<role>_<time>_freeze.txt after 5 s without a frame
  (every thread's stack and CPU use, the last actions and messages), and the next start reports how the last run
  ended (rpc-dump_..._lastrun.txt). "Copy the last game's logs" includes them.
- **Save pictures** install again (a patch of the game's save deletion broke them on the woven engine).

## 0.24.1: resumed saves keep their teams

- **Resuming a save forces the saved teams in the lobby:** players the save knows get their colony's colour
  (locked, "Colour from the save"); players who aren't in the save are marked "Not in this save" with the team they
  will join, and saved players who are missing are listed under the slots.
- **New players on a save join a team:** they pick the colour of one of the save's colonies (taking over a missing
  player's colony is allowed) or Auto, which joins the team with the fewest players. A save never gets a new colony,
  and nobody is refused.
- The colour is picked on your own party slot (the row in the "You" card is gone).
- The save picker shows the players of saves made with 0.24 again (in their colours) and can delete saves
  (Ctrl/Shift-click for several; they go to the Recycle Bin).

## 0.24.0: teams by colour, 8 players, save pictures, host left

- **Teams by colour:** every player - host or not - picks a colour (or Auto) in the lobby or on the Play page; it
  outlines their avatar in the party slots. Players with the same colour share one colony (command center, units,
  resources); a colour of your own is a colony of your own. Auto takes the lowest colour nobody picked. Up to
  **8 players** and 8 colonies; the map grows to fit. Teammates select and command each other's units, the HUD,
  repair-all, the team panel, waves, mayors and supplies work per colony, and a colony falls for its whole team.
  Cursors and markers keep each player's colour; the minimap and the command center use the team's. Saves keep the
  teams. Protocol 11.
- **Lobby menu:** right-click a player: Open Steam profile; the host also gets Make host and Remove from party.
- **Game setup** is enabled only for the party's host (or the direct-IP host) and only sets up new games; loading a
  save is done from "The game" box's Load save. The multi-colony on/off choice is gone: the colours decide (a direct
  host picks the colony count).
- **Save pictures:** every co-op save keeps a picture of each player's base (`<save>.tabmp-shots`); the save picker
  and "The game" box show yours, and party members see their own base when the host picks a save.
- **The host leaving** (Save & exit, Exit, closing the game) tells everyone: the other games show "The host left -
  saving...", save the game and go back to the launcher.
- **Game names:** an empty game name (the new default) names the game after its map - "The Deep Forest co-op", then
  "... co-op 2" and so on - so new games don't overwrite each other's saves.
- The "Resyncing" hint shows only during a resync.

## 0.23.4: copy the last game's logs

- **Copy the last game's logs** (Steam & tools): zips the last game's logs - every player's logs of that game,
  this PC's game and launcher logs, and the network dumps - and puts the zip in the clipboard, ready to paste into
  Discord, an email or a GitHub issue. Anonymized like the bug report (the classic launcher's "Anonymize logs").

## 0.23.3: host and join flows, sync hint, own unit counts

- **Host or join:** the launcher works out whether you host or join (Steam party owner or member, or the direct
  Host / Join switch). Players who join can't open Game setup or change the game; a party member sees the host's
  game read-only.
- **The game box:** the host has one "The game" box (party card and direct Host panel) with **New game** and
  **Load save**. Load save opens a save picker - newest first, auto-saves marked, and the players saved in each
  multi-colony save. Start / HOST GAME starts exactly what the box shows.
- **Sync hint in the game:** a small plate at the top appears only while something is wrong - "Waiting for <name>"
  when the game is held up by another player, "Out of sync", or "Resyncing" - and goes away when it's over.
- **Unit counts per player:** the army counters at the right edge and the resource tooltips count only your own
  colony (they added both players' together). "Repair all" repairs only your own buildings (it repaired and charged
  for the other colony's too).

## 0.23.2: saves fixed, auto-save, waves for every colony, network log, new loading screen

- **Saves made by a joining player are complete:** they used to keep the game as it was at the last start or
  resync - newer buildings missing, no zombies, and old units that came back "dead" (they couldn't be selected,
  moved, hurt or killed, so a game could never be lost). Loading an older broken save now leaves those dead units
  out.
- **Everyone gets their own colony back:** a loaded save gives every player the colony they had (matched by player
  name), whoever hosts the load. Buildings and units keep their owners; saves whose names contain a dot find their
  colony file again.
- **A destroyed command center** while another colony stands now puts only its player out (this was broken by a
  patch that never installed).
- **Waves for every colony:** each colony gets its share of every wave, spawned out of sight on the wave's side
  near that colony and heading for its own command center - also after loading a save (where every share used to
  go for the same colony).
- **Auto-save:** the host saves the game every 1 to 30 minutes of play (Options; default every 10 minutes) into two
  alternating slots, "<game> (autosave 1)" and "(autosave 2)".
- **Network log for bug reports:** every message between the players and every order is kept in memory; on a
  desync, a lost connection, a freeze or a crash a dump file with the game's state and the last messages is written
  to the logs folder. Options > "Detailed network log" also writes them all to rpc_*.log.
- **New loading screen:** the mod's logo over the game's own scenery, a launcher-style card, and a progress bar that
  follows the real loading steps (with a pip per step) instead of a few fixed jumps.

## 0.23.1: trade slider, update button, launcher clean-up

- **Trade slider:** the Trade page picks the amount with a slider, from nothing to all you have of the resource.
  The part beyond what your teammate's storage can take (after the tax) is red; a slider in the red sends only what
  fills their storage exactly, and the rest stays with you. The page shows just what is sent and what arrives, and
  keeps its size. + / - (with Ctrl+Shift+T) move the slider by a twentieth.
- **Tax 25%:** a transfer now loses 25% on the way (it was 10%).
- **Smaller command center medallions** on the minimap and in the map previews (half the size).
- **Update button:** the launcher's Update button (bottom left) looks for a new release on this fork's GitHub page;
  if there is one, it downloads it, checks it, replaces the mod's files and restarts the launcher. The automatic
  check at start-up uses this fork's releases too.
- **Party slots:** the Steam party card shows four player slots; every open one is a + that invites a Steam friend
  (making the party first if there is none). The party-size dropdowns are gone: a party always has room for 4, and
  the game starts for the players in it.
- **Loading screen:** it stays steady while the game changes scenes behind it (it used to fade out and back several
  times). Its bar keeps the game's brass ends in shape, its glass lights up exactly inside them, and it fills
  smoothly; the gear turns as the bar fills.
- **Launcher clean-up:** no more protocol numbers, file checksums or the install status line (it shows only when
  something is wrong).

## 0.23.0: co-op panel, trading, launcher-only setup, map previews

| Feature | What it does |
|---|---|
| Co-op panel | The team table and the new Trade page share one panel on the bottom bar's right end. Its frame is made at run time from the game's own HUD art (read from your install). A Team and a Trade button use new icons drawn in the style of the HUD's buttons. Clicking a page's button opens it; clicking again folds the panel. Ctrl+Shift+S and Ctrl+Shift+T still work. |
| Trading with the mouse | On the Trade page (multi-colony), click the teammate, the resource (the game's own icons, with what you have) and − / + for the amount, see what arrives after the 10% tax, and press Send. Clicks on the panel never reach the map. |
| Minimap command centers | Drawn as the game's own colony medallion, recoloured in the owner's colour. |
| Player cursors | The other players' cursors are the game's own arrow cursor in their colour. |
| Launcher-only setup, loading screen | The launcher sets up and starts every game; the game's main menu no longer hosts, joins or chooses maps (the "Choose in game" option, the in-game Multiplayer menu and "Start game (in-game menu)" are gone). Every player sees a loading screen instead of the main menu - the host making the game and waiting for the others, a joining player connecting and loading the host's game - with a progress bar and the steps, until everyone is in sync. After the game the launcher opens again. Esc twice goes back to the launcher. |
| No log text in the game | Notices, the status line and the diagnostic readout (Ctrl+Shift+I, "Show diagnostic info") are gone from the game screen; everything goes to the log. Holding ~ still shows the player list. |
| Pausing | In co-op, only a player pauses: Space or the HUD's pause button. The game's own windows (game menu, options, research, mayors…) no longer pause everyone. |
| Steam invites | An invite shows as a card with Join / Not now: in the launcher, and in the game while you play (joining closes the game and opens the launcher in the party). No Steam overlay needed. |
| 4 players at most | The launcher's Players box, the Steam party size and `--players` go up to 4; a host turns away a fifth player. Multi-colony always gives one colony per player: the Colonies choice is gone. |
| Launcher in the game's style | The launcher is dressed in the game's own art and colours (read from your install): brass frame, the game's logo, HUD-green highlights. |
| Map pictures and preview | Game setup shows each map theme as a picture made from the game's own ground and trees. "Preview map" makes the chosen map exactly as the host will (the game's own generator, run invisible and silent, about 20 seconds) and draws it from above in the game's view and art: the theme's ground, mountains with light and shadow, water, the theme's trees, gold, iron, stone, oil, the infected by strength, doom villages and the colonies as medallions. Zoom with the mouse wheel and drag to look around, or enlarge it to the whole window. With "Random seed" on, the preview fixes a seed so you play the map you saw. Every map you host is pictured the same way, and the recent maps list shows each map's picture. Locked maps can't be previewed. |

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
