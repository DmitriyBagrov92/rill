# Changelog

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
