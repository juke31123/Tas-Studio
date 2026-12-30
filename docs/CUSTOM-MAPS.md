# Custom maps and VMAN

Open **Mods > Tas Studio > Create New Tas**. The start-position list includes
installed Navigator maps as **Custom: <map name>**, after the built-in levels.
The list refreshes each time you open Create New Tas and once per second while
that screen is open. Updates wait until the dropdown closes and preserve your
selected map by its folder ID when other maps are installed or removed.
Navigator must be enabled;
Studio supports both Recharge's built-in Maps module and the older Navigator mod.

Select a map, abilities, recording FPS and run mode, then **Start Tas**. The map
uses its main spawn. Studio calls Navigator's map builder, waits for its objects
and tile colliders, and performs the final native spawn placement before TAS
warmup. The selected abilities override the map's ability defaults. Currency and
progress start fresh; this does not continue the player's existing map save.
Navigator's spawn-switcher keys are suppressed while the TAS owns the game.

The movie stores the map folder ID, name and SHA256 fingerprint, as well as the
VMAN settings. Playback prefers the recorded ID and revision, then looks for
the same content under an installed ID. If exactly one installed map shares the
recorded name, Tas Studio can try that revision with the original startup and
replay checks. Duplicate names need an exact content match. Navigator's loaded
scene root uses the recorded ID in world witness keys, so a folder rename alone
does not cause a desync. Other hierarchy, player and world differences still
stop verification. Hub metadata does not affect the fingerprint.
Map files are read in place; they are not copied into the TAS or release ZIP.
Both the normal save and Navigator's map-save paths are isolated while the TAS
is active. Stopping returns to the main menu.

To extend a saved run, load it in **Mods > Tas Studio**, then select
**Continue editing**. Studio verifies the recorded inputs up to the end and
opens the desktop editor in paused recording mode. Press **F6** or your
configured pause key to start recording new inputs. The movie folder holds a
`-before-branch.tas.json` copy of the loaded run.

The in-game settings and desktop window titles show the map Navigator actually
loaded. A map change invalidates the checkpoint-map geometry; it refreshes
automatically once the TAS is initialized and paused. A capture must match the
resolved map ID and loaded revision. Each external search job also stores this map
identity, which is checked against its exported world before simulation.
Geometry comes from the loaded scene, so new maps need no hand-authored geometry
file or entry in Studio's source code. Installing a map does not switch an
already running TAS to it; select it when creating a new TAS.

## Run mode

- **Normal** uses ordinary gameplay.
- **Timed VMAN** enables VMAN and accepts a duration in whole seconds (default
  60, range 1–86,400). The native VMAN timer advances with physics updates.
- **VMAN practice** enables the game's practice mode and its count-up clock.

The selected player abilities apply in all three modes. VMAN mode, time and score
are included in the simulation capture; time/score participate in replay world
checks. The timed duration starts during game setup, so warmup physics also
consumes time. The simulator supports clock advancement and branch restoration.
A search section cannot cross timed VMAN's expiry/scene transition. VMAN shop
purchases remain guarded until their purchase semantics are validated.

## Path finder

Use the existing Path finder and checkpoint-map windows. Their coordinates come
from the loaded map and floating origin. Beam and Wave use exported live collider
geometry and native game scripts at the TAS recording's FPS. The selected map
is also rebuilt when preparing an earlier start frame or verifying a candidate.
With RechargeLoader 2, the external worker is prepared from the matching
original game assembly. The package checks the deployed and original assemblies
and uses geometry and mechanic state captured from the running modded game.

Amplifier uses the game's spike script for kill zones. The worker also models
ability, refill, respawn, launch and wind triggers and Amplifier boxes that sell
dash, air jump, wall jump, block swap, omnidash or personal light. Captures track
trigger use and purchase count and cooldown across saved search branches.
Custom touch-operated zippers can use the native mover simulation when the map
has no physics boxes and the zipper uses the default native movement and
momentum rules.

Path finder captures active Navigator physics boxes from the paused game.
Every collider of a tiled box belongs to the same simulated body. The worker
tracks position, velocity, gravity, damping, mass and contact state when it
branches. Each box can have different settings on the same map.

- Walk push and wall-slide push use the configured push speed. Dash launch
  uses its own launch force, including the lift on horizontal dashes.
- Ability refresh controls whether the surface refills movement abilities.
  A non-refilling box can still serve as a platform.
- Mass and bounciness affect contact response. Both boxes must allow momentum
  transfer. Player impacts and jump inheritance use separate switches and
  strength values.
- Respawn on death or restart returns only opted-in boxes to their original
  spawn points on death or a supported course restart. Search still rejects
  lethal routes.

See [physics box routes](PATH-FINDER.md#physics-boxes).

Boxes riding zippers, extended zipper controls, trade signals, group switches and area
transitions still need separate simulation and validation. Contact with an
unsupported mechanic stops that search branch. Manual recording and playback
execute Navigator's own mechanics.

When a player turns into a wall, the hitbox can touch two polygons of the same
static composite collider. One contact may be on an internal diagonal shared
by the polygons. Native replays showed that either face can resolve first.
Resolving the diagonal first can add upward speed and change whether a jump
is available. Starting with 0.22.16, the simulator reverses the order in which
the physics solver visits the pair when their normals are nearly parallel
and one face is a shared edge. A deeper turn can reach a third polygon along
a second shared edge. The simulator reverses that connected group as well.
Larger groups and unrelated contacts keep their original order. This follows
the observed order on both walls during input reconstruction and search.
Both contacts and the game's callback order are preserved.

Starting with 0.22.14, Path finder captures the paused world, including the
loaded map and its revision. An earlier tile collision cannot block a new search
through accumulated differences between Unity and the external physics backend.
The game still verifies proposed routes before acceptance.

For older exported jobs that reconstruct the custom-map input prefix,
body position/velocity differences up to **0.0001** world units are allowed.
Version 0.19.2 corrects custom-map contact visitation order. It also permits one
specific transient during prefix reconstruction: a solid contact clearing the
internal vertical velocity to zero instead of leaving one gravity step. This
must resolve by the next PU, with no recent jump or vertical momentum. The
almost-zero vertical body-velocity remainder at these contacts has a separate
intermediate limit of **0.001**. The position limit stays the same.

On custom maps far from the world origin, a tiny body residual can round to
different rendered positions. Path finder checks both positions by interpolating
each pair of physics poses and applying the player parent's offset. Both must
reproduce the observed render values exactly. The difference must be one
local floating-point step, at most **1/256** unit, and clear on the next frame.
The search report counts these frames separately.

The final search-start witness uses the normal checks, including the original
**0.0001** body limit and exact render and internal movement fields. No witnessed values are
written into the simulation to force agreement. Persistent differences, other
movement changes, RNG, currencies, flags and clocks still reject preparation.
Built-in prefixes retain their exact checks. The search report counts recovered
contact samples and explicitly marks these prefixes as not bit exact. Movie
hashes and in-game replay checks are unchanged. Every candidate still needs
**Verify candidate in game**, then **Accept result as draft** and **Save edits**.

The strict diagnostic trace comparer continues to report every float-bit
difference, including smaller residuals accepted during custom-map preparation.
This support is not a claim that all custom interactions or glitch thresholds
have exact external emulation.

Navigator lifecycle references:
[MapManager](https://github.com/SumDumIdiut/recharge/blob/master/next/src/Recharge.Module.Maps/MapManager.cs),
[MapSpawn](https://github.com/SumDumIdiut/recharge/blob/master/next/src/Recharge.Module.Maps/MapSpawn.cs),
[MapSaves](https://github.com/SumDumIdiut/recharge/blob/master/next/src/Recharge.Module.Maps/MapSaves.cs).
