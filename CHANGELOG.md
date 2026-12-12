# Changelog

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
