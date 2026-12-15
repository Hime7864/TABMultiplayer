# Move prediction

From 0.25.16, TABMP draws your units answering a move order at the click, before the order runs in the game. This page
explains where the delay comes from, what other games do about it, and how TABMP predicts a move without the rubber
banding, sliding and angle snapping of the prediction that 0.25.11 removed.

## Where the delay comes from

Co-op runs the game in lockstep: every PC runs the same game from the same orders, so an order can only run once every
PC has it. A right click becomes an order for a tick a few ticks ahead (the input delay), and every PC runs it at that
tick. The unit then sets off at its next movement update (the game updates a unit's movement every other step, 67 ms),
after a path search if it can't walk straight. TABMP also draws the units a little behind the latest tick, from a
short buffer of ticks (at least a tick; more when ticks come unevenly, as in a game waiting for another player).
Together that is a few hundred milliseconds from the click to the unit walking. The session report shows the measured
value.

Age of Empires' developers measured how much of this players notice: 250 ms of command latency went unnoticed, 250 to
500 ms was very playable, and beyond 500 ms it was noticeable. A delay that varied felt worse than a longer, steady one.

In a two-player game, the PCs also compare how early each other's orders arrive. If one PC keeps waiting while the
other has time to spare, the one with less time in hand gradually moves its tick clock later by half the difference.
This changes **when** a tick runs, never its orders. Automatic delay increases quickly, but remembers the highest
delay needed over the last eight seconds before stepping down. Each connection's round trips are filtered separately.
Pausing clears the timing samples; a pause doesn't make the game think the connection has slowed down.

## What other games do

| Game | Technique | What it means for They Are Billions |
|---|---|---|
| Age of Empires (lockstep) | An order is scheduled two turns ahead, and the turn length adapts to the connection. | The same lockstep TABMP uses. On its own it doesn't hide anything. TABMP has played the order marker and the unit's voice at the click since 0.10.20. |
| Company of Heroes 3 | Separates command latency from the delay of displaying buffered simulation states. | Track the time from the click to visible movement, not just the network round trip. |
| GGPO | Compares both players' estimates of who is ahead and recommends waiting on the faster side. | Compare arrival margins instead of frame numbers and spread the adjustment over several ticks. |
| Stormgate (rollback) | The game runs ahead with the local player's input and runs again when the other players' input arrives. | Needs a simulation built to save and replay several ticks within a frame. They Are Billions' isn't. |
| Source engine (client prediction) | The client predicts its own player. When the server disagrees, the error is smoothed over 0.1 s (`cl_smoothtime`) instead of snapping. Dead reckoning blends corrections the same way (Murphy). | TABMP smooths every correction this way. |

## How TABMP predicts a move

1. **The game's own decision.** At the click, TABMP works out what the game will do with the order, by the game's own
   rules:
   - Clicking the ground or a friendly unit makes a move. An enemy makes an attack, which isn't predicted.
   - The group gets the game's formation slots around the click: slot by slot, the nearest unit, at the nearest free
     position for its size.
   - The route is a straight line if the unit's size grid is clear. Otherwise it is the game's own path search, on the
     same grid with the unit's own path mask. Corners are cut where the unit can see past them.
2. **Before the order runs**, the unit walks that route at its own speed. The speed is the game's speed value,
   corrected by what that unit type's real walks show. The unit turns at the game's rate (540° a second) and plays the walk
   animation the unit uses.
3. **Once the order runs**, the unit follows the real unit's own route (its destination and path, read every frame),
   a little ahead of the real unit. From 0.25.18, once the real unit walks, the drawn one walks at up to 85% of
   its usual pace until they meet, even mid-walk. The walk animation follows distance travelled. For two seconds
   after damage, prediction runs at most at half pace, so the gap closes faster and new clicks build less lead.
   - The lead is capped at the measured latency plus 150 ms of walking. Over the next 150 ms of lead the unit eases to a
     stop.
   - A real unit later than that is waited for: the drawn unit slows down instead of stopping dead.
4. **At the destination**, the drawn unit stops where the real one will. The game stops a unit within 0.2 cells of its
   destination; the drawn unit stops at the expected distance. The real unit walks into it and the prediction ends: the
   unit is drawn as before.
5. **Corrections fade.** Some of the real route doesn't come from the drawn unit's own walk: another slot, a detour, a
   push, a different stop. That part becomes an offset that fades in 0.1 to 0.35 s.
   - If the unit dies or starts fighting, its own pose takes over. Any remaining position and facing error decays
     with a 100 ms time constant (50 ms just after damage), provided the same unit is still in the scene.
   - The animation follows what the drawn unit does: walking while it walks, standing while it waits.
6. **It learns** the latency once per order, not once per soldier. A pause or stall doesn't teach it a longer
   delay. The game matches each click with the actual order that ran, even if several clicks were on the same spot.

## Not predicted

- Attack orders, Shift-queued orders, picking up items, entering buildings, interacting.
- Other players' units (their order markers show at their click) and zombies.

## Limits

| | |
|---|---|
| Speed | Never faster than the unit's own pace. |
| Lead | Including corrections and repeated clicks, at most 650 ms of walking or 2.9 cells, whichever is smaller. |
| A correction | Usually fades in 0.1 to 0.35 s. The distance limit takes priority. |
| Catch-up | If the order runs before the next frame, the drawing uses the result instead of starting a second walk. |
| The game | Unchanged. Only the drawing changes, so every player's game and the replays stay the same. |
| Turning it off | The host's "Client simulation" switch, under the tick rate on the Play page, turns it off for every player, along with the drawing at the frame rate. `--no-predict-moves` turns off only the prediction, on one PC. |

The session report separates predicted orders from the number of units drawn. A group move is one order.
The report also tracks the lead when orders ran, the learned latency and the corrections.

## Sources

- Relic, Company of Heroes 3, "1.6.5 Unit Responsiveness": <https://help.relic.com/hc/en-us/articles/39572773457299-1-6-5-Unit-Responsiveness>
- GGPO, time synchronization: <https://github.com/pond3r/ggpo/blob/master/src/lib/ggpo/timesync.cpp>
- P. Bettner, M. Terrano, "1500 Archers on a 28.8: Network Programming in Age of Empires and Beyond" (GDC 2001):
  <https://www.gamedeveloper.com/programming/1500-archers-on-a-28-8-network-programming-in-age-of-empires-and-beyond>
- PC Gamer, Stormgate's rollback:
  <https://www.pcgamer.com/an-upcoming-rts-will-incorporate-the-rollback-tech-that-took-fighting-games-by-storm/>
- Valve, Source SDK 2013, `cl_smooth` / `cl_smoothtime`:
  <https://github.com/ValveSoftware/source-sdk-2013/blob/master/src/game/client/c_baseplayer.cpp>
- C. Murphy, "Believable Dead Reckoning for Networked Games", Game Engine Gems 2 (2011):
  <http://www-inf.telecom-sudparis.eu/COURS/MultiplayerCourse/new_site/Supports/Documents/Misc/believableDeadReckoningForNetworkedGames.pdf>
