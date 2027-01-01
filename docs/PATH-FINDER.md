# Path finder window

**Search setup** contains the start frame, checkpoint map, algorithm and search
limits. **Advanced options** holds movement permissions, checkpoint scoring,
and CPU and GPU settings. **Results** shows progress and copyable search details.
The search and verification buttons are available from every page. Hover over
a control for an explanation.

## Physics boxes

Pause on a Navigator map and open **Checkpoint map**. Purple outlines show
the physics boxes at the captured start, including boxes you already moved.
Place a checkpoint on the ledge you want to reach. Leave **Jump** enabled
to try stepping onto a box and jumping again. Enable **Dash** if the map
allows dash launches and you want to use one.

Beam and Wave read each box's live settings automatically. You can use a
non-pushable box as a step. For pushable boxes, the search varies the length
of the push based on the distance to the box and its configured speed.
Launch attempts use the box's launch force and require an available dash.
Beam tries these approaches near boxes during the search. Wave tries them at
the start of a section. Both evaluate ordinary inputs with the same physics
as input chains. Saving a checkpoint map saves the goals and zones.
The box positions come from the paused TAS each time you search.

Use **Verify candidate in game** before accepting the route. Small differences
in contact timing can change a landing. Zipper carries are outside the current
simulation. The static fallback cannot simulate moving boxes.

## Checkpoint map and timeline

Choose **Level start** and click a gold **Start** marker or select a level
from the list, which shows the nearest starts first. The map pins that
trigger first and its matching green **Finish** last. Your current checkpoints
stay between them. Click the map or use **Add current player** to insert points
before the finish. To return to a manual route, select either pinned row and
click **Unlink level**. **Clear route** removes all points.

The start frame still controls where simulation begins. If the level timer is
already running at that frame, the start counts immediately. Otherwise the
player must activate the start. The game must register a successful finish
after all intermediate points. A reset or a near miss cannot complete the level.
Only active courses with one identifiable start and one real exit appear.
Use **Refresh map** after changing areas. Maps without such a pair still
support manual checkpoints. Linked layouts require Tas Studio 0.26.0 or later.

**Save map...** writes a named `.tasmap` file with the ordered checkpoints,
their radii, the finish and forbidden zones. The default folder is
`Tas.Studio/data/checkpoint-maps`. Pause a TAS on the same course or custom
map revision, then use **Load map...** to replace the current layout. Loading
clears the previous search results. The movie and search settings stay intact.

The blue line shows the recorded path through the search start. The selected
prediction continues in green for the winner or teal for an alternative.
**Fit full path** includes the entire recording. **Fit goals** focuses on
the current section. Drag the slider or focus it and use the arrow keys to
inspect a frame. The white ring follows the player and the rest of the path
fades. The slider never moves the game, changes inputs or starts a replay.

**Jump / clip markers** shows yellow takeoffs and pink rings for likely
wallclips. A ring marks the airborne turn into a wall when a jump follows
within two physics updates without spending an air or wall jump. These are
visual estimates. Use replay to confirm the movement. The recorded positions
are collected in memory during recording or playback and stay out of TAS files.

## Replay a selected route

When the search finishes, select a route in **Results** or on the
**Checkpoint map**, then click **Replay selected route** in **Results**.
IGTAP plays the original TAS up to the search start, then plays the selected
inputs. This works even if the route missed checkpoints. You can replay
another route or use **Cancel / discard preview** to return to the original
TAS. Applying a route still requires **Verify in game**.

## Improve Run

When a search finishes, select a run on **Results** or the **Checkpoint map**
and set **Improve (s)** beside **Improve Run**. The two windows share this
timer. Its default is 30 seconds. Set it to 1–86,400 seconds between passes
without running the full search again. Choose Beam or Wave in **Search setup**.
The regular search timer stays unchanged. Each pass uses the selected inputs and one
budget across the full checkpoint route, including routes found with separate
checkpoint budgets. Keep the original start, frame limits, and movement options.

Turn on **Avoid crossings** beside **Improve Run** in either window to try
shortcuts where the selected section crosses itself. The setting starts off.
You can change it between passes without restarting the search. Beam and Wave
try removing the inputs inside loops and adjusting the timing at the join.
When a loop includes a checkpoint, they try steering changes instead. Beam
also targets some later edits near crossings on its current best routes.
They simulate the resulting inputs with the same checkpoints, forbidden zones,
and movement rules. The recorded path before the search start stays untouched.

Results show detected self-crossings in the selection and the winning route,
plus the number of initial loop edits proposed. Standing still, turning back along a
line, and touching a path without crossing it do not count. A partial scan
indicates that the route reached the analysis limit. The solver tries the
longest loops without checkpoints first. Faster finishes take priority. Among equally fast new
finishes kept for preview, fewer crossings win. Required crossings are allowed.

Results compare the selected and candidate lengths in TAS frames and seconds.
A completed selection is retained when the pass finds no faster route. Faster
candidates require **Verify in game**. Select a result again to run another pass,
or click **Use verified route** and then **Save edits** to apply it to the TAS.

## Beam and Wave comparison

Matching game-code jobs used two workers, nine seconds per solve, and the same
start, abilities, and seed inputs. On a five-checkpoint course at 144 FPS, the
original Beam kept the 241-frame seed. The new Beam found a 224-frame route
that visited all five points in native replay. Wave produced 224–235 frame
routes across the same test. Both solvers found a 74-frame route on the
unseeded wallclip fixture.

Beam previously spent its early refinement trials on fixed sweeps. Short
budgets could expire before it tried splices or shorter changes around input
edges. Beam now interleaves those trials with hold shortening and analog
steering changes, explores multi-action bursts during the main search, and
gives faster arrivals more weight once a complete route is available. The
archive keeps the quickest arrival in each cell alongside movement variants.
Route quality still depends on the map, the inputs, and the budget.

Version 0.18.0 supports sections in configured Navigator maps and captures the
native VMAN timer. See [custom-map support and numeric limits](CUSTOM-MAPS.md).

Version 0.19.9 adds ordinary Wall jump purchases in normal/timed/practice modes.
Passing an inactive or unaffordable box no longer rejects the route. Other
unsupported purchases still reject the candidate before granting or spending.
See [upgrade-box coverage](UPGRADE-BOXES.md).

## Ability controls

The Path finder window shows unlocks and dash and air-jump capacity at the
selected start frame. **Start frame** follows the paused TAS cursor by default.
Type an earlier frame to pin it, or click **Use current TAS frame** to follow
the cursor again.

The **Allowed abilities** checkboxes under **Advanced options** include Omni dash, Block swap, Refill
orbs, and Zippers alongside the basic movement controls. Set initial unlocks
in **Create New TAS** or earn them in the recorded prefix. Checked abilities
can also be earned during the search. Unchecking Omni dash excludes vertical
and diagonal dashes. If dashing swaps blocks in the level, unchecking Block
swap excludes that dash. Refill orbs refers to the native map objects, and
the Zippers checkbox controls new zipper contacts within the searched section.
Player light is shown as an unlock. Teleporter contacts remain outside
the supported search mechanics.

## Maintain momentum

**Advanced options > Maintain momentum** starts enabled. Beam and Wave favor
routes that carry momentum toward the next checkpoint. The preference fades
near the target and gives no credit for pushing into a wall or moving away.
The fastest valid finish still wins. You can change this setting between
**Improve Run** passes.

Beam and Wave use the current unlocks and allowed actions to estimate how
much horizontal speed a route retains. These flat-ground references were
checked on the Speed map at 144 FPS with the standard movement settings.

| Available actions | Peak horizontal speed (units/s) | Technique |
|---|---:|---|
| No Dash | 460 | Run |
| Dash with Jump disabled in search | 1,670 | Horizontal dash |
| Jump and Dash | 2,546.02 | Jump during a grounded forward dash |
| Jump, Dash and Omni Dash | about 5,000 | Chain downward bounces, then land without jumping |

One dash charge is enough on this floor because touching down refills it.
The six other toggles (wall jump, air jump, light, block swap, refill orbs
and zippers) did not change these peaks on the flat test map. Wall contacts,
moving platforms and special objects on other maps can change the result.
The targets only affect scoring. Higher speeds remain valid.

On long approaches the simulator can try a diagonal dash-jump followed by
straight-down dashes. Jumping late in the bounce window lets the cooldown
run down on the ground. Once the landing reaches the horizontal speed limit,
skipping Jump keeps the speed horizontal. The planner observes actual physics
updates and tests ordinary inputs at the TAS frame rate. Shorter launches
and other movement options remain available. Turn off Maintain momentum to
disable these trials and their scoring preference.

With **Time per checkpoint**, useful exit momentum can break ties between
intermediate arrivals, including in Input chain mode. It never changes the
recorded frame count or adds a lookahead simulation on its own.

## Try Pauslifts

Choose **Beam search** or **Wave search**. Under **Advanced options**, allow
**Dash** and check **Try Pauslifts** beside **Try wallclips**. Turning **Dash**
off clears and disables **Try Pauslifts**. After turning **Dash** back on,
check **Try Pauslifts** again to opt in. The solver waits until the player has
unlocked Dash and has a charge available, including upgrades earned along the
route. Start on a live gameplay frame with the game menu closed.
The setting is off by default and requires the game-code simulator. It is
unavailable in VMAN and VMAN practice because pressing Pause can end the run.

Near a wall on either side, the worker can try a straight drop, a midair
turn-back, a reverse super with Jump, or a fast cling with Wall jump. It
presses Dash without a direction, steers toward the wall during the freeze,
and times the in-game Menu press to the next physics update. A second press
resumes play. Each input and each paused frame counts against the frame limit.
These trials run on the CPU even when GPU Search is active.

**Pauslift trials** counts attempts. The worker keeps a lift only if the
simulation gains height and resumes play. The finish must be reached alive
with the game menu closed. Use **Verify candidate in game** before accepting.
Keep the option enabled when improving a route that uses Menu.

Timing depends on the TAS frame rate and physics phase. The spike drop was
reproduced in simulation at 280 FPS. Other setups are experimental. A low
frame rate can leave no input frame between two physics updates.

## Wallclip trials

In **Advanced options**, enable **Try wallclips** with **Jump** checked in Beam or Wave search. The solver
looks for reachable walls on either side, including above the player. It can
line up or jump toward a wall from the ground, turn away, then turn back and
press Jump. It can also pass below an overhang and turn back into its far side,
or try a short turn when the player is already airborne beside a wall. After a
clip jump, both searches can try turning out promptly and re-entering the same
wall with a fresh Jump press. They vary the reversal, jump cut, and re-entry
around physics updates at the TAS's recording FPS. Short turn-outs let the
player continue rising beside the same wall with neutral steering, then
try turning back and jumping on the same input frame or the next. At a nearby
stationary wall, the solver checks the player collider's clearance and outward
velocity after physics updates. It tries the continuations that stay closest
first, including a turn-out one input frame earlier when the first jump still
works. The game-code simulator decides whether either jump succeeds. Routes
contain ordinary stick and jump inputs and go through in-game verification.

For double wallclips, both searches also try steering away on the last input
frame before the first jump PU, then centering the stick while rising. They
try several heights for the return turn. Releasing Jump on that turn and
pressing it again before the following PU can trigger another normal jump.
For a high checkpoint beside the wall, the solver also tries splitting the
climb evenly between the two jumps. When the player rises just below a static
wall with their back aligned, both solvers can plan the double clip before
reaching the wall. The timing accounts for height gained on approach.
A search starting midway through the
ascent can try the second jump on its own. These trials work on either side
and use the TAS frame rate. When multiple PUs share an input frame, the
existing short-turn trials remain available.

The checkbox adds targeted trials. With it off, search still uses the standard
game physics and can encounter a wallclip through ordinary inputs. Exhaustive
input-chain mode evaluates the specific inputs and hold lengths you supply.

Enable **Extra time for wallclips** to let Beam or Wave add five seconds if the
budget expires and a nearby wallclip or repeat clip could help reach the next
checkpoint. The extension requires **Try wallclips**. It can apply once per
checkpoint with **Time per checkpoint**, or once per search with a shared
budget. Results shows how much time was added.

## Numbered checkpoints

Open **Checkpoint map...** in the Path finder window while paused. **Refresh map**
captures the currently loaded collider outlines; this is a frozen planning map,
not a prediction of future moving objects. Blue outlines are solids, red are
hazards and amber marks other interactions. The player is the cross. The map
keeps those outlines visible during search preparation and updates them from
the selected start state when the search begins.

Select a search route on the right to draw its trajectory. The winner appears
first, followed by routes ranked by checkpoints reached and closest distance
to the next checkpoint. A red circle marks a route that stopped at an
blocked interaction or a forbidden zone. Use **Verify in game** to verify the winner.

Click empty map space to append a checkpoint; the list number is the required
visit order. Drag an existing numbered point to move it. Release inside the map
to apply the change; Escape or release outside the map cancels it. Only the final
drop is sent to the game thread. Middle-drag pans (right-drag also works), and
the wheel zooms. **Fit goals** fits the player and route;
**Center player** centers the last captured player position. Select a list entry,
edit X/Y/radius and click **Apply point**. **Move up/down** changes its number;
**Delete point** removes it. Radii accept decimal points or commas, from 1 to
1000 world units. Up to 64 points are supported.

**Add current player** captures the actual paused position. All checkpoint editing
is in this map window; free-camera and in-game placement controls have been removed.
Placement does not move the player or record input. The final checkpoint is the
finish. **Clear route** removes the points; place a new finish before starting
another search.

Select **Draw forbidden zones** and drag across the map to mark a rectangle.
Drag an existing rectangle to move it. Click one to select it and use
**Delete zone** to remove it. Select **Draw forbidden zones** again to return
to checkpoint editing.

Beam, Wave, and exhaustive input-chain searches reject movement if the player's
position touches or crosses a marked rectangle. The simulator and in-game
verification check physics updates as well as recorded frame boundaries. If
the selected start frame is inside a forbidden zone, move the zone or choose
a start frame outside it.

All three search modes carry the next required checkpoint in each trajectory,
branch snapshot and archive state. Touching point 3 before point 2 does not count;
it must be visited again after point 2. Overlapping consecutive circles may count
on the same movie-frame boundary. By default, a search optimizes the whole route
in one time budget. Optional per-checkpoint budgets carry distinct arrivals
into the next leg, retaining velocity, inputs, resources and simulated world state.
Beam and Wave use the captured geometry to prioritize detours around obstacles.
Only the simulator can decide whether a route is traversable.
Progress reports the furthest ordered checkpoint count.
This remains a budgeted search for the best candidate found, not a proof of the
globally fastest route. Native verification checks each movie-frame endpoint,
requires every checkpoint in order and a living player inside the final circle.

## Frame targets, checkpoint budgets and lookahead

- **Automatic frame target** is on by default for new Beam and Wave searches.
  Choose the route and search time. The worker estimates the number of TAS frames
  from the frame rate, checkpoint distances, climbs, obstacles, movement abilities
  and starting speed. It adds room for detours and expands the limit as live
  attempts approach it. Expanding keeps the search history and the same timer.
  If progress stalls, the search samples a wider range of positions.
- **Results** shows the initial estimate, current limit, expansion count and best
  finish. With separate checkpoint timers, each retained arrival gets a new
  estimate based on its position, velocity and resources. Displayed frame limits
  include the frames used to reach that arrival. Expansions count across the
  search. **Deepest attempt** can exceed the current limit after a faster
  finish reduces it. A complete route becomes the
  time to beat. Intermediate arrivals can take longer when keeping alternate routes
  or scoring with lookahead. Improve Run always has room for the selected route.
  The section still has a safety limit of 20,000 frames or the remaining movie
  capacity, whichever is smaller. An estimate does not guarantee a solution.
- Turn off **Automatic frame target** to enter a manual limit. Exhaustive input
  chains always use manual limits. Existing jobs without the new option keep
  their previous limits.
- **Allow extra frames** switches **Maximum frames** to a target and enables
  **Extra frames allowed** in **Advanced options** (default **1000**). The hard ceiling is target
  plus allowance, across the complete section. Shorter valid routes remain better;
  reaching the target is not a requirement. With the toggle off, the original
  maximum is the hard limit. The combined ceiling is at most 20,000 frames.
- **Time per checkpoint** gives each remaining checkpoint that
  many seconds. Four pending checkpoints at 60 seconds receive up to 240 seconds
  of search time, plus setup and route reconstruction. Set **Routes kept per point** to
  retain between 1 and 8 distinct states when a checkpoint's time expires.
  These states share the next checkpoint's budget. A stage can retain useful
  alternatives with different velocity, facing, resources or PU timing. If a
  stage finds no arrival, the best partial routes are still visible on the map.
  Cancellation leaves the source movie unchanged. Already-reached/overlapping
  checkpoints need no extra stage. Finite input-chain enumeration can finish early
  once every combination has been tried; the chain is applied anew at each stage.
- **Score with lookahead** is available only with per-checkpoint time enabled. Set X
  to test up to X more frames after each arrival toward the next circle. Workers
  compare holding current controls, steering toward the next point, and coasting.
  The score combines arrival frames, preview frames and remaining distance
  converted into an estimated travel time. This can prefer a slightly later
  arrival with better momentum. Preview frames count as search work, respect
  ability restrictions and the remaining hard frame ceiling, and are restored
  afterward: they do not become part of the selected segment. The last checkpoint
  uses arrival time alone. This is a heuristic estimate, not a guarantee of the
  best possible continuation. It costs extra simulation work within each budget.

Checkpoint timing and lookahead work with all three search modes. Progress
includes the current checkpoint, its timer, committed frames and lookahead work.
Leave **Time per checkpoint** off to use one budget for the whole route.

## CashPerLoop purchases

Local CashPerLoop single purchases are enabled in normal play with new native
purchase witnesses. Currency, local upgrade levels, box count/cost/cooldown and
active/cap state participate in validation. The game-code backend keeps its
economy model and original local-upgrade game objects synchronized after buying
and restoring a branch. Buy-max, Vman purchases, global CashPerLoop and other
upgrade types still stop unsupported rollouts. A blocked rollout is not an actual
failed in-game purchase; its reason appears in the search report. Older captures
without purchase witnesses need recapturing through the updated mod.

Open **Studio > Run > Path finder** during a paused recording or replay.
The controls run in a third native window inside IGTAP. Search evaluation runs
outside Unity. The portable release includes a self-contained game-code host in
`PathFinder/Host`, automatically prepared from the installed game on first search.
It takes priority over a saved development registration. It requires neither an
SDK nor a separate runtime. An explicit `TAS_STUDIO_ENGINE_HOST` environment
override still takes priority for development. Missing, altered or incompatible
portable files report an error rather than silently using the approximate solver.
See [host setup and validation](SIMULATOR-DEVELOPMENT.md).

Development packages without `PathFinder` use `Solver/TasStudio.Solver.exe` and
need .NET 10, unless a game-code host is registered. Install the whole package.
The scope is section search: start frame, goal point/radius and ability limits.
Continue authoring from the accepted endpoint; input chains are optional. See
[release scope](SECTION-SEARCH-RELEASE.md).

Each search uses the current TAS recording's saved frame rate. Every candidate
and worker runs at that one FPS, with 50 Hz physics; the search does not explore
other frame rates. Candidate verification and playback use the same recorded FPS.

## Workflow

The solver selector offers **Beam search**, **Exhaustive input chain**,
and **Wave search**. Only Wave search requires the local
game-code host. It runs the original upstream `OfflineSolver` from the pinned
dependency, using our frame clock and full worker-owned snapshots. Its shared
archive, random exploration, route mutations, plateau walking, segment splicing,
compressed input history and bounded state caches remain upstream code.

Wave search adapts [OfflineSolver from ChandlerFerry/IGTAPTasMod](https://github.com/ChandlerFerry/IGTAPTasMod/blob/72dad2dc1a42f1c55340e03164c532f327aaa09e/enginesim/Runtime/OfflineSolver.cs).
Tas Studio 0.28.0 uses [revision `72dad2dc`](https://github.com/ChandlerFerry/IGTAPTasMod/commit/72dad2dc1a42f1c55340e03164c532f327aaa09e).

- **Block shifts** counts edits that move a stretch of 2–50 TAS frames one
  frame earlier or later while keeping the route length the same. This lets
  Wave adjust a turn or jump without shifting all the inputs that follow it.
- **Ties behind** counts equal-time alternatives discarded for losing ground
  along the same route. Every second worker compares the physics update
  counts at nearby positions. Other workers can keep ties even if the player
  falls behind briefly. Use at least two workers for both behaviors. One
  worker still tries block shifts.

Both features run automatically during Wave optimization, including
**Improve Run**. Your checkpoint order and forbidden zones determine the
route. The upstream Course 1 presets and record files are separate from
Tas Studio's map and movie formats.

The upstream macro-tick offsets (`dashJump`, `springDash`, lock/freeze stick and
pause macros) and automatic technique-demo graft library are not enabled in this
first frame adapter. They cannot be applied as movie frames without translation.
Direction, Jump, Dash and optional Menu rows run through the original game code
at the TAS FPS, including frames between PUs. Ability restrictions and native verification
apply to every algorithm. Archive search reports the best found, not an exhaustive
or globally optimal result. Its state cache budget is 64 MiB per worker and its
shared archive budget is 64 MiB, in addition to the game worlds and runtime.
The upstream exact-state convergence shortcut is disabled for frame-adapter runs
until its equality test covers the frame scheduler; native snapshots still restore.

The exhaustive chain mode remains useful for timing a specific input sequence.
Beam mode remains available for controlled comparisons and independent
development. Selecting the archive option never silently falls back to beam.

1. Pause the recording or replay. Open **Checkpoint map...** and place the finish,
   optionally preceded by intermediate checkpoints. The map can also add the
   current player position. Edit each radius in the map; decimal points and commas
   are supported.
2. Enter **Start frame**, an already executed frame at or before the TAS cursor.
   **Use TAS cursor** copies the current frame. Set the maximum search frames, time
   budget, workers and allowed abilities.
3. Keep the automatic frame target or set a manual limit. Optionally enable per-checkpoint time and lookahead.
   Scroll the window when its lower controls do not fit the display.
4. Click **Start search**. Path finder captures the current paused game directly.
   If you chose an earlier frame, IGTAP first replays to that frame once.
   Keep the TAS paused on a live gameplay frame outside hitstop and the game's
   pause menu. The external worker starts at the snapshot. It skips simulation of
   earlier inputs and can use existing future inputs as a seed.
5. A candidate is **unverified**. The map and search results show predictions.
   **Replay selected route** also works for partial routes. Results and the map
   show how many checkpoints the player reached in IGTAP alongside the prediction.
   The counter stops at the first death, even if the player respawns. Completed
   previews write `replay-<route number>.json` in the search folder.
   A preview never authorizes a replacement.

   Click **Verify in game** to replay the
   original prefix and candidate at the movie FPS. The native player must reach
   the goal alive; observed resource consumption also rejects disabled air-jump,
   wall-jump or dash use. The temporary verification movie cannot overwrite the TAS.
   If a route fails, the result shows the first observed death and the first input
   frame where either position coordinate differed by more than 0.01 world units,
   when available. The job's `verification.json` includes the predicted and actual
   positions. Small position differences alone do not reject a route.
6. **Use verified route** stages the replacement from Start frame onward.
   **Save edits** in the Frame Editor applies it, removes the old suffix, rebuilds
   the changed recording and saves it. Undo/Redo and draft recovery remain available.
   **Cancel / discard preview** restores the original inputs and reconstructs their
   state when necessary. Original movies are backed up before reconstruction.

The ability boxes restrict use; they do not grant upgrades or change the recording's
start setup. Dash count and extra-jump count come from the actual selected start.
The checkpoint map never moves the game camera or player. Preparation and native
verification own the TAS transport until they finish or are cancelled.

## Search modes

**Heuristic beam search** keeps a bounded archive of reachable states and expands
small groups with different priorities: goal progress, less explored cells,
velocity and early arrival. Cells retain several contact/resource/momentum and
timing variants; finer cells near the goal protect small goal radii. These labels
are heuristic diversity, never an exact-state equivalence or convergence claim.

Input holds mix single frames, short powers of two and longer bursts. **Input hold
hint** adds a useful duration; it does not constrain every edit to that spacing.
The final movie still contains ordinary frame rows, including changes between PUs.
Goals are checked after every simulated frame, not only at hold endpoints.

The existing suffix seeds the archive and a possible incumbent. Search continues
with input changes, cuts, inserts, button/run retiming and splice attempts. Every
changed join is simulated from its real preceding state; reaching a nearby map
cell does not establish matching hidden state. No unchanged old suffix is required.

Each dedicated worker owns its simulator and snapshot tokens. Native parent
snapshots are reused across siblings, with a 64 MiB allocation-based target for
retained snapshots per worker, excluding the mandatory root, active temporary
tokens, worlds and runtime. Cache misses replay immutable input histories.
Progress includes replay frames and estimated retained cache bytes. Winning
preview arrays are built when a result changes, without progress-triggered replay.

Beam automatically continues improving a found route for the remaining time;
there is no optimization toggle. A refinement plateau or exhausted archive does
not finish the search early. Mixed-control continuations from retained states
and the start keep exploration active, while the current best remains available.
Shortening passes restart after each better route, including a sweep of
single-frame cuts alongside coarse cuts, retiming and splices. Progress shows
**Improving Beam route** after finding a candidate. Stop retains the best complete
candidate already found. A start already at the final goal needs no search.

The result is best found, not exhaustive or globally optimal. Workers remain
configurable from 1 to 32; actual speed and memory depend on the captured world.

Beam tries goal-facing actions earlier while retaining the other directions. Its
refiner also tests systematic coarse-to-fine cuts and shifts input-run boundaries.
These are search-order heuristics, not new movement rules or a shortest-path proof.

**Experimental work stealing (Beam only)** is off by default. Normal affinity
assigns parent batches to their existing worlds. With stealing enabled, an idle
worker can take an unclaimed task from another queue and reconstruct that task's
immutable input history in its own world. Native snapshot tokens never cross
workers. Progress reports the scheduling mode, completed tasks and stolen tasks.
Wave already uses its upstream multithreaded solver; this checkbox affects Beam.
More workers can spend more time rebuilding histories and initializing worlds.
Start with two; compare on the section before increasing the count.

### GPU options for Beam

Select **Beam** in **Search setup**, then open **Advanced options**.
Both GPU options start off. Selecting one clears the other. The compatibility
check tests each mode before enabling its checkbox. Wave and input-chain
searches keep their existing CPU behavior.

**GPU Search (experimental)** runs a Vulkan search while the CPU continues to
expand and refine routes. Click **Batch** to cycle through 16,384, 32,768 and
65,536 trials per generation. Start with 16,384 for quicker feedback. A larger
batch explores more input combinations before returning results and may
increase GPU load. Compare verified finish frames under the same time and
frame limits to choose a setting for your map.

The worker uploads a spatial index of static solids, convex polygon pieces,
hazards and forbidden zones once for the job. At each batch it supplies up to
four states from the current Beam search. Three generations compete on the
GPU. Each group keeps a winner, varies button presses and hold times, and
also tries fresh inputs. The GPU ranks ordered checkpoint progress first and
compares completed paths by their arrival frame. It returns up to 16 short
input sequences to the CPU, keeping the intermediate plans on the device.

Enable **Jump** and **Try wallclips** in a game-code search to try turns,
jump releases, reversals and a second jump on the same wall. GPU Search
tests left and right walls, using the recording's frame rate and the 50 Hz
physics clock. The model approximates collision corrections, jumps, dashes
and ground rays. Moving platforms, physics boxes, changing terrain, upgrades
and custom trigger effects still depend on the CPU simulator.

**Screened** counts GPU trials across all generations, including mutations
and repeated inputs. **CPU checks** counts finalists sent through the search
simulator after removing duplicates. Only CPU replay can advance the route
or claim a checkpoint. Verify the chosen candidate in game before accepting.
GPU estimates never change the player's state or write inputs to the TAS.
If the map exceeds the GPU storage limits or initialization fails, the worker
tries GPU Assist and reports the fallback. CPU search remains available.

**GPU Assist (Beam)** uses Vulkan to
screen batches of short input chains with a simplified movement
model. Beam runs the shortlisted inputs through its existing CPU simulator
at the recording's FPS. The usual CPU expansion and route refinement also run,
and in-game verification is still required. The screening model approximates
run, jump, wall jump and dash movement. Terrain, triggers and moving objects are
handled during the CPU checks.

Opening Path finder runs a short compatibility check in the background. The
worker runs the Beam shader on a Vulkan GPU and checks the results. It tries
OpenCL if Vulkan is unavailable or fails the check. If both fail, the
checkbox stays disabled and CPU search remains available. The status shows
the active API and GPU or the reason the check failed. The portable check
works before the simulator's first-use setup. Both workers include the
compiled shader, so players only need their graphics driver.

During search, the status shows how many chains the GPU screened and how
many went to the CPU. If Vulkan reports a dispatch error, Beam keeps running
on the CPU while it tries OpenCL. A failed OpenCL dispatch leaves Beam on CPU.

For troubleshooting, run either worker with `gpu-check vulkan` or
`gpu-check opencl` to test a specific driver. To start with OpenCL on
hardware where it performs better, set the environment variable
`TAS_STUDIO_GPU=opencl` before starting the game. Unset it or use `auto`
to restore Vulkan with automatic fallback. The value `vulkan` limits
the initial check to Vulkan.

When editing either shader, rebuild its embedded binary with glslang and
include the updated `.spv` alongside the source. Run the probes from the
repository root. Set `$managed` to the game's Managed directory for the
Newtonsoft.Json reference. The Assist comparison requires both drivers.

```powershell
glslang -V --target-env vulkan1.0 -Os --spirv-val -o Engine.Host/Gpu/BeamScreen.spv Engine.Host/Gpu/BeamScreen.comp
glslang -V --target-env vulkan1.0 -Os --spirv-val -o Engine.Host/Gpu/BeamSearch.spv Engine.Host/Gpu/BeamSearch.comp
dotnet run --project Tests/BeamGpu.Probe.csproj -c Release
dotnet run --project Tests/GpuSearch.Probe.csproj -c Release -p:ManagedDir="$managed"
```

Developers can compare affinity/stealing without starting the game:

```powershell
.\Compare-Search.ps1 -JobPath 'C:\captures\job.json' -Seconds 5 -Workers 1,2,4 -Repeats 2
```

The script copies captured inputs into new artifact folders and leaves the source
job untouched. Its candidates remain unverified until replayed in the game.

**Exhaustive input chain** enumerates duration choices for a bounded action sequence:

```text
R:1-30; R+J:1-6; R:1-40
```

This means hold Right for 1-30 frames, Right+Jump for 1-6 frames, then Right for
1-40 frames. The finite choice count is 7,200 before horizon/unsupported pruning.
An action with one duration, such as `R+Dash:1`, has a fixed length.

Directions are `N`, `R`, `L`, `U`, `D`, `UR`, `UL`, `DR`, `DL`. Add `+J` or `+Dash`
for buttons, subject to the ability restrictions. Durations are movie frames,
not PUs. The goal is checked at the end of the complete chain. Maximum search
frames remains a hard limit. Time/cancelled searches report incomplete coverage;
unsupported branches also prevent an optimality claim. Enumeration completeness
does not establish accuracy of the experimental simulation model.

The window shows search status, depth/horizon, evaluated branches, simulated frames,
PUs, elapsed/budget time, unsupported rollouts, nearest distance, candidate length
and native verification status. Progress/result files are atomically replaced in
`data/search/<job-id>/`. The original movie and immutable job export are stored there.
Jobs can be run directly with `Solver/TasStudio.Solver.exe <job.json>`.

## Current simulation coverage

The smaller development package's fallback is an **exploratory static-platform
simulator**. That fallback does not run the game's retargeted managed code or a
Unity-equivalent Box2D backend. The portable release uses the game-code host
described below; neither backend certifies every game behaviour.

It uses captured movement parameters and a separate frame/50 Hz PU clock, static
convex polygon/edge geometry, swept player bounds, an acceleration/gravity/jump/dash
model and worker-local branch states. A spatial index avoids scanning the full map
for every movement query. This supports short route experiments but is approximate,
including jump/dash transitions, contact responses and interpolation behaviour.

Moving platforms, many special triggers and unsupported shapes stop affected
rollouts. Known course/checkpoint/camera/clone-visibility triggers are omitted from
movement exploration; their economy/camera/RNG effects are not simulated. Native
verification executes those real callbacks. Scene transitions, arbitrary coroutine
state, full economy and glitch simulation are not covered. No glitch toggle is
enabled until a backend can reproduce the relevant behaviours.

Native verification establishes **goal reachability for that input sequence**, not
offline/native state parity or global optimality. A verified result is then rebuilt
to obtain actual recording probes, and its subsequent movie playback checks those
native observations. Rejected candidates preserve the original recording. If a
job repeatedly has no candidate or fails native verification, it may be outside
the initial model's coverage rather than an impossible route.

The optional game-code backend executes the installed game's retargeted movement
code with its frame/PU clock and Box2D world. Each worker checks the imported
state against one native sample at the selected frame. Old jobs with a complete
input history still check their recorded prefix. Saved TAS files need no conversion.
Chain and beam searches across a tested refill interaction have passed
native verification. Test30 zipper rides now pass full state comparison, branch
restores, two-worker checks and native chain/beam candidate verification. The
tested `zipMover` type is enabled. Spring contacts now require spring-state
witnesses, including cooldown; the supplied spring fixture is documented in
[GLITCH-VALIDATION.md](GLITCH-VALIDATION.md). Generic movers, other purchases, teleporters
and unrepresented geometry remain guarded. Already-active contacts are checked
when search starts. Every new search export includes mover, spring and local
CashPerLoop purchase state.
It is still experimental and does not certify all game
behaviour or glitches. A failed snapshot import or invalid registration stops the
search and reports the reason.

## Validation

Workspace tests exercise input chains, parallel results, cancellation, independent
branch restores, all nine frame/PU schedules, unknown contacts, polygon outlines,
camera bindings, real worker processes and staged suffix replacement. Session tests
use a fake Unity boundary and do not certify game physics.

A temporary probe also ran the actual installed game at 50 FPS: it recorded a
short Level 1 route, used its final player position as the goal, reconstructed frame
0, exported 5,795 shapes, searched externally on two workers, verified the candidate
in-game, accepted/saved the replacement and replayed the resulting 16-frame movie
with matching native probes. It checked camera restoration and unchanged player,
velocity, movie/frame and RNG during camera panning, plus unchanged saved-progress
hashes after the run. This is one short controlled case, not all-mechanic parity.
The probe is not included in the release.
