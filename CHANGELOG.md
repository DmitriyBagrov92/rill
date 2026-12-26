# Changelog

## 0.5.0

Water on steep ground lies on it.

- **Runs** (`LiquidRuns`, shader Rill/Run). Down a steep bank or a ledge the water used to be a sheet hung between the
  columns' centres and a curtain in the air: from the side there was nothing under it, its patterns slid over it, and every
  part of a stepped fall began with a level line. Now it is drawn on the ground's own mesh as a film as thick as the water
  that runs there. It leaves through the low places of the lip, each lane from its own spot, gathers in hollows, clings to
  the wall and clouds at its own pace. Where it leaves the ground, under an overhang, the curtain stays.
- To use it: `LiquidView.Ground`, or `ILiquidShape` + `LiquidRuns` for your own ground and frame order (`HeightGround` has
  it). Without it everything is drawn as before. The simulation is the same to the bit.
- **A trickle does not blink.** A lip's water fades in and out by its flow instead of being cut at a threshold, thin threads
  no longer show only while a lump runs through them, and nothing in a run's look changes faster than about six times a second.
- **No level stripes.** `RillGroundFilm` mixes the water's height at full precision (a texture unit's 1/256 steps soaked a
  wall in fine level stripes), and on a steep face the ground is wet by the run on it, not up to a level. A curtain's strands
  each begin and end at their own height, unless it falls into a pool.
- Cheaper to draw: open water reads its map nine times for sixteen, and `RillGroundFilm` looks up no film on a wall. What runs cost
  against the curtains is in the README.
- **Less white.** Low on a run the air in it only clouds the water, in its own cool tint, instead of painting it white, and the
  froth where it lands lets the bed show through.
- `LiquidRuns.Wet(x, z)`: how far a column's ground is wet by a run.
- The sample's valley uses it.
- `HeightGround` tells how far a point is from its mesh by the triangles round it, not by the slope of its own cell alone
  (at the foot of a ledge that jumped, and the threads on the wall broke along a level line).
- `LiquidRuns.Bed`: how much of the ground's light comes through the film, for a host that draws its ground wet.
- 140 tests.

## 0.4.0

Water that moves like water: falls run down their rock, a blast throws a pond into the air, waves are round.

- **Falls run down the face of the ledge.** A curtain used to be thrown 0.4–0.9 m clear of the wall whatever its
  discharge, and hung in the air. The ground can now say where its face is (`ILiquidFace`, set `LiquidField.Face`;
  `HeightGround` has it): a trickle clings to the rock and follows it over every bulge, a full stream leaps clear and
  comes back where the rock juts out (`LiquidTuning.ClingFlow`, `LeapFlow`). A face is traced once per lip and kept until
  the ground there changes. Without `ILiquidFace` a fall is drawn from the heights of its two columns.
- **A new look for falls**: strands of two sizes that merge, tear and stretch as they fall, clear at the lip and whiter
  toward the foot, over rock darkened by the wet. Still carried by the time the water left the lip.
- **Blasts and splashes.** `LiquidField.Blast(at, radius, speed)` throws part of the liquid up as lumps and drives the
  rest away; `Splash(…)` is the same for a body that falls in. Lumps fly their arcs (a Burst job, 512 at most) and land
  back in the field: no liquid is made or lost (`AirborneVolume`). `Drops`, `Thrown` and `Landed` say where to draw
  spray; `LandDrops()` brings everything down at once, before a save. A sluggish liquid heaves instead of splashing.
- **Fix: water keeps its way when the ground under it changes.** Rebuilding a column threw away its flow and its
  neighbours', so near ground that was still settling (after a blast, a landslide, digging) water stopped dead many
  times a second and moved like glue. Flow and speed are now carried over wherever the gap between two columns is still
  there. In the tests' pond, rebuilt ten times a second, a wave now keeps its energy to within 5 %; it used to lose all
  of it. It also fixes a small loss of water at rebuilds.
- **Round waves.** Where the surface bends, a cell of the sheet is drawn in up to 4 × 4 steps on a curve through the
  columns' heights (`LiquidSheetJob.Smooth`, `LiquidView.Smooth`, near the camera: `SmoothWithin`), so a wave has no flat
  facets. Still water keeps its coarse mesh, and there are no cracks between fine and coarse cells.
- The shader maps follow a sudden change about five times faster than a slow one: a splash's edge no longer lags.
- **A faster tick**: open country (one gap in a column and in its neighbours) has its four pipes reckoned at once, and dry
  columns are passed over. Against 0.3.0 in one run: ×0.92 in a cloudburst, ×0.89 dry (the same water to the bit).
- **For hosts that fill `LiquidSheetJob` themselves:** it has a new required field, `Faces = field.Faces`; call
  `field.TraceFaces()` before it.
- The sample has a blast, a stone to throw, and a `Spray` component that draws the lumps.
- 101 tests.

## 0.3.0

- **The sun dries the water** (`LiquidField.EvaporationMetersPerMinute`): open water of a type that evaporates loses
  depth at the host's rate — puddles dry, ponds sink, not only thin films — and soaked ground under the sky dries at half
  of it (`LiquidTuning.GroundEvaporationShare`). Never while it rains, never under a roof. 0 by default: everything as
  before, to the bit.
- `LiquidField.Moist`: the water soaked into the ground under each column, read-only.
- **Falls look like water.** Every second ribbon of a curtain was wound back to front: the shader turned its normal
  away and the curtain was drawn in alternate mirror-bright bands — a corrugated texture that flickered as the water
  moved. Each ribbon now faces the way its water is thrown. And its streaks are carried by the time the water left the
  lip, not by the clock times a speed that grew down the fall, which sheared them into ever finer bands across it the
  longer a game ran: they run down the curtain and stretch as it falls. A translucent sheet, glassy at the lip, whiter
  toward its foot — no cut-out strands.
- **A faster tick**: the flux job takes the snapshot the apply job mixes from (a pass of its own was a tenth of a tick),
  and a tick's jobs wait for each other on the worker threads — three waits a tick instead of seven. Against 0.2.1 in
  one run: ×0.94 in a cloudburst, ×0.93 dry (the same water to the bit), ×0.88 under a high sun.
- 73 tests.

## 0.2.1

- **Its own test pyramid, run on every push** (`.github/workflows/test.yml`, a self-hosted Mac, `.github/run-tests.sh`;
  never on pull requests). `LiquidMathTests`: the flux job's x^(4/3) against the library's (moved here from the game).
  63 tests.
- **Fix: the package declares the Terrain module** (`com.unity.modules.terrain`): `HeightGround.FromTerrain` takes a
  `Terrain`, so in a project without that module Rill did not compile.

## 0.2.0

Liquids that behave each their own way — a glue that clings and sets, an oil that dries — and a little faster.

- **`LiquidTraits` per type** (`LiquidField.SetTraits`): whether it soaks into soil (`Soaks`), whether rain adds to it
  (`TakesRain`), whether a thin film of it dries off (`Evaporates`), a yield depth that clings to the ground and does not
  flow (`StickDepth`: a thinner film holds on a wall, only the excess runs), and a time after which it sets
  (`CureSeconds`). Without traits every liquid behaves as before, to the bit.
- **Setting.** A setting liquid's age travels with it as it runs (mixed by volume, so a pour sets as one), survives the
  ground under it being rebuilt, and a fresh portion makes a layer younger by its share. What set leaves the field and is
  listed in `LiquidField.Cured` (column, floor, volume, type) for the host to make solid. Ages are not saved.
- **Which-liquid map channels** (`LiquidField.SetKindSlot`): any type can be given any of the four channels the water
  shader tells apart, and the channel is drawn with that type's optics (`_RillSlotAbsorb/Scatter`; by default channel
  N draws type N + 1, as before).
- **Faster:** the flow's apply and snapshot steps walk only the gaps a column has, not all six slots — a tick takes
  0.7–0.9 of what it took in 0.1.1 (the same scene, both versions in one run), and the results are the same to the bit.
- Tests: `LiquidTraitsTests` (sticking on three slopes, excess running, no soaking on three soils, no rain, drying on
  and off, setting on time and to the volume, age through rebuilds, a fresh pour, pumping out before it sets, water
  round a puddle of glue, map channels, the defaults bit-exact).

## 0.1.1

- Fixed: a ground shader using `RillGroundFilm` soaked a pit wall or bank well above the water, in horizontal stripes
  (one per row of columns). Dry ground next to water counts as covered so that the sheet runs into it, but its height
  in the sky-water map was its own ground's, and the shader soaks what lies under that height (read bilinearly, so the
  bank's column is mixed into the ground beside the water). Such a column now carries the level of the water it borders.
  Test: `TheMapForShaders_GivesADryBankTheWaterLevel_NotItsOwnGround`.

## 0.1.0

The first release: the layered shallow-water simulation (`LiquidField`) on a ground interface (`ILiquidGround`), two
ready grounds (`HeightGround`, `BlockGround`), the surface mesher with falls (`LiquidSheetJob`), the maps for shaders
(`LiquidMaps`), the URP water shader (`Rill/Water`), a component that runs and draws a field (`LiquidView`), a sample
(a valley with a spring), tests.
