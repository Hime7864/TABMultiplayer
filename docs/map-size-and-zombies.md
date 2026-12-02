# Larger maps and zombie scaling

TABMP can make survival maps larger than the game's own, and it has options to control how many zombies a larger map gets and of what kind. This page explains how the game places zombies, what happens on a larger map, and what each option does.

## Map size

In the launcher, **Game setup > Map settings > Map size** goes from **x1** (the game's normal survival map) to **x2**, in steps of x0.25. The number is the map's **area**:

| Map size | Width (cells) | Area |
|---|---|---|
| x1 | 256 | normal |
| x1.25 | 286 | 1.25× |
| x1.5 | 314 | 1.5× |
| x1.75 | 339 | 1.75× |
| x2 | 362 | 2× |

The game's own map maker builds these maps. Everything else (terrain, resources, ruins, the starting command center in the middle) works as it does on a normal map. x1 is always exactly the game's own map.

## How the game places zombies

When the game makes a survival map, it lays a random pattern over the open land and puts groups of 1–3 zombies wherever the pattern is strong enough. The **infected population** setting (Very easy … Nightmare) decides how many places qualify.

Three things matter for larger maps:

1. **Zombie density is the same everywhere**, except for a quiet area right around your command center. So a map with twice the land gets about twice the zombies.
2. **The type of zombie depends on the distance from your command center.** Close by, there are only weak zombies. Further out come medium zombies, then strong ones, and on some maps the powerful ones (harpies, chubbies, venoms). These distances are fixed numbers of cells, the same on every map size.
3. **Some things come in fixed numbers**: doom villages (infection nests that keep spawning zombies), giants, mutants and ravens. A larger map gets the same number of them, just spread more thinly.

Waves come from the map edges. Their size doesn't depend on the map size, but on a larger map they have further to walk.

### What that means for a larger map without any changes

On a x2 map the game would place about **twice as many zombies**, which is heavier on the PC. It would also place a **much tougher mix**, because most of a big map is "far from the colony", where the game puts its strongest zombies. On one x2 Dark Moorland map, the powerful zombies went from 7% of all zombies to 25%. On a Deep Forest map, the strong ones more than quadrupled.

## The options

The three options are below the map size slider. They only apply to maps larger than x1.

### Zombies on larger maps

| Choice | What you get |
|---|---|
| **Normal near colony, fewer far** (default) | The same zombie density as a normal map around your colony, out to where a normal map would end, then gradually fewer towards the edges. About 1.1× a normal map's zombies at x1.25, 1.2× at x1.5 and 1.4× at x1.75–x2. |
| **Normal total, spread evenly** | As many zombies as a normal map, spread evenly over the larger map, so it's thinner everywhere. |
| **Normal density everywhere** | The game's own behaviour: about 2× the zombies at x2. |

### Zombie types

| Choice | What you get |
|---|---|
| **Stretched with map size** (default) | The distances at which medium, strong and powerful zombies start grow with the map. The mix of zombie types stays like a normal map's, just spread over more land. |
| **Normal distances** | The game's own distances. A large map's outer areas are then mostly strong and powerful zombies, so it's harder. |

### Villages, giants, mutants

| Choice | What you get |
|---|---|
| **More on larger maps** (default) | Doom villages, giants, mutants and ravens grow with the map's area. Fractions are rounded up or down at random for each map: on x1.5, a map type that normally has one doom village gets one or two. Some maps are a bit harder and some a bit easier, but it evens out. |
| **Normal numbers** | The game's own numbers, spread over the larger map. |

## Good to know

- **Only the host makes the map**, and the other players load it, so these options can't cause desyncs.
- **The same seed and the same options always give the same map.** Changing "Villages, giants, mutants" changes the zombie layout too (the game places them before the zombies), and x1 maps are laid out differently from larger ones even with the same seed.
- The host writes a **map report** for each new map (`logs\map-report-….txt`) with the zombie counts by type and distance, for anyone curious about the numbers.
- `tools\zombie-test.ps1` makes the same map with every combination of the options and sums up the results. It's the test used to check all of this.
