# Rill — water over terrain

Real-time water for Unity that behaves like water on real ground: it runs downhill, gathers in hollows, fills pits
and caves, levels, sloshes, spills over a rim and falls from a ledge. Layered shallow water on a grid of columns,
simulated with Burst jobs; a seamless surface mesh, waterfalls and white water; rain, soil that drinks it, several
liquids. It does not care how your ground is made — a height map, a Unity terrain, voxels, blocks: you tell it
where each column's open space is.

- **Runs off, pools, overflows.** Nothing is scripted: rain lands, runs downhill and stands where the ground holds it.
- **Speed of a real stream.** A sheet on a slope settles at Manning's speed (h^⅔·√slope / n); a pond sloshes and comes to rest.
- **Under a roof too.** Tunnels, caves, pockets: water finds its level through them, and a full pocket presses out
  through any opening.
- **The ground can change.** Dig a ditch and the pond drains through it; pour a heap in and the water is lifted. No water
  is lost or invented.
- **Rain and soil.** Rain falls on what the sky sees; rock sheds it, soil drinks some, turf nearly all.
- **Several liquids** that do not mix (water and oil, say), each with its own flow rate and optics; rainwater muddies groundwater.
- **Drawn as one sheet.** No cracks or seams between cells or chunks, puddle edges that are curves, falling water where it
  goes over a ledge, foam where it lands and where it runs fast.
- **Still water costs nothing.** Tiles of the grid sleep when their water rests.

MIT licence. Unity 6 (6000.0+), Burst, Collections, Mathematics. The simulation is render-pipeline-agnostic; the water
shader is for URP.

| | |
|---|---|
| ![A stream down a valley, two waterfalls, a pond](Documentation~/images/valley.png) | The demo valley: a spring at its head, the stream finds its own way down, goes over a ledge in two falls and fills the hollow below. |
| ![The falls from closer](Documentation~/images/falls.png) | Where the stream goes over the ledge the sheet ends on the lip and the water is drawn falling: a translucent curtain with white streaks running down it, faster as it falls; it churns white where it lands and runs on. |
| ![After a shower](Documentation~/images/shower.png) | After a shower with no spring at all: the run-off has gathered into the stream, puddles stand in the hollows of the upper ground, the pond is full and overflows down the valley. |
| ![The same valley after four minutes of sun](Documentation~/images/sun.png) | The same valley four minutes of sun after that shower (`EvaporationMetersPerMinute` 0.03): the puddles of the upper ground have dried up and the pond has sunk. Without the sun they would stand as long as the field runs. |
| ![Glue on the valley's bank](Documentation~/images/glue.png) | A second liquid with traits of its own (`LiquidTraits`): a grey glue poured on the bank. A film of it clings to the slope and only the excess runs; it takes no rain, does not soak in; ten seconds after it was poured it sets and leaves the water (`LiquidField.Cured`). |

(The package itself on bare ground — the sample scene, a sun. Nothing is drawn in afterwards.)

## Install

Package Manager → *Add package from git URL*:

```
https://github.com/DmitriyBagrov92/rill.git
```

For the water shader, the URP asset needs **Opaque Texture** and **Depth Texture** on (the water refracts and tints
what is under it).

## The demo

Package Manager → Rill → Samples → **Valley** → Import. Put `ValleyDemo` on an empty object in a scene with a
directional light and a camera looking at it (the valley is 48 × 48 m, from the object's position towards +x and +z)
and press Play. A spring at the head of the valley feeds a stream; sliders in the corner set the spring and the rain.
Try: turn the spring off and watch the stream thin, the falls stop and the pond come to rest (the counter of awake tiles
goes to zero); then rain on it. Pour glue on the bank: a grey film clings to the slope, only its excess runs down, the
rain does not touch it — and ten seconds after it was poured it sets and leaves the water (a game would make it solid).

## Use

```csharp
using Rill;

// Ground: one height per column (half a metre a column here), sealed (kind 0); 1 = soil, 3 = turf drink the rain.
var ground = new HeightGround(sizeX, sizeZ, (x, z) => MyHeight(x, z), (x, z) => (byte)0);
var water = ground.Field(cell: 0.5f);          // a LiquidField over it

// Draw it and keep it running: a component at the grid's zero corner.
var view = gameObject.AddComponent<LiquidView>();
view.Show(water);
view.RainMetersPerMinute = 0.05f;              // rain (0.33 is a cloudburst)

// Pour, pump, wade, ask.
water.Add(x, z, y, type: 1, volume: 0.2f);                       // m³ into the open space at height y of column (x, z)
water.Remove(water.SpanAt(water.Column(x, z), y), 0.1f);          // take some out
water.Disturb(x, z, y, dirX, dirZ, volume: 0.02f);                // a body moving through it pushes a bow wave
byte type = water.SampleAt(x, z, y, out float under, out float surface);   // is this point under water, and how deep

// The ground changed: tell it. The spans of those columns are rebuilt and their water carried over.
ground.SetHeight(x, z, newHeight);
water.MarkColumnsDirty(x, z, x, z);
```

Heights are metres above the grid's zero; column (x, z) is centred at the view's position + (x, 0, z) · cell.
`LiquidField.Step(dt, rain)` runs whole fixed ticks (60 a second); `StepTicks(n, rain)` runs exactly n — the
simulation is deterministic: the same ground, pours and ticks give the same water to the bit.

More than one liquid: give `Field(...)` a flow rate per type (`new[] { 1f, 0.3f }`: type 1 water, type 2 a sluggish
oil), and the view its optics (`view.Show(water, absorb, scatter)` — absorption per metre and turbidity, the colour
light picks up inside and a roughness boost, per type).

### Ground with caves: `BlockGround`

```csharp
var ground = new BlockGround(sizeX, sizeY, sizeZ, blockHeight: 0.5f, (x, y, z) => IsSolid(x, y, z));
var water = ground.Field(cell: 0.5f);
ground.Set(x, y, z, solid: false);             // dig a block out
water.MarkColumnsDirty(x, z, x, z);
```

Every run of open blocks in a column is a gap the water can be in (up to six a column): a pit under an overhang, a
tunnel, a pocket. Water poured into one shaft rises in another joined to it by a tunnel.

### Your own ground: `ILiquidGround`

The field never looks at the ground itself. Implement three methods and it stands on whatever you have:

```csharp
sealed class MyGround : ILiquidGround
{
    public int Reach => 0;   // columns around an edit whose heights also move (a smoothed mesh): asked about in FollowGround

    // Where the gaps of these columns are: Count[c], and for span s = c * LiquidField.MaxSpans + k (lowest first)
    // Floor[s], Ceil[s] (LiquidMath.Sky when open to the sky), Kind[s] (0 sealed, 1 soil, 2 loose soil, 3 turf).
    public void BuildSpans(NativeArray<int> columns, LiquidSpans spans, bool initial) { … }   // schedule a Burst job here

    public bool FollowGround(NativeArray<int> columns, LiquidSpans spans) => false;          // heights moved without the gaps changing
    public void LiquidChanged(NativeArray<int> columns, LiquidSpans spans) { }               // keep your own copy of the water, if you save one
}

var water = new LiquidField(new MyGround(), sizeX, sizeZ, cell: 0.5f, top: worldHeight);
```

The game this was written for stands it on smoothed voxel terrain this way: the floors follow the drawn mesh, and
the water is mirrored into the voxels' cells for saves.

### Drawing it yourself

`LiquidView` is small: it listens to `LiquidField.SurfaceChanged`, re-meshes the chunks that show the changed tiles
with `LiquidSheetJob` (any chunk size; chunks share their border vertices), and calls `LiquidMaps.Update` once a
frame. A host with its own chunks and frame order uses those two directly.

### Liquids of their own kind: `LiquidTraits`

Each type can behave its own way beyond its flow rate. A glue that clings, takes no rain, never soaks in or dries, and
sets six seconds after it was poured:

```csharp
field.SetTraits(glue, new LiquidTraits { Soaks = false, TakesRain = false, Evaporates = false,
                                         StickDepth = 0.003f, CureSeconds = 6f });
field.SetKindSlot(glue, 3);   // drawn in the which-liquid map's last channel, with its own optics

field.Step(dt, rain);
foreach (var c in field.Cured)   // what set during that Step: it has left the field
    MakeSolid(c.Column, c.Floor, c.Volume);
```

A film thinner than `StickDepth` holds on a wall; only what lies over it runs. A setting liquid's age travels with it
(a pour sets as one); a fresh portion makes a layer younger by its share; pumped out before it sets, nothing sets.

### The sun: evaporation

Give the field your sun and it dries: open water of a type that evaporates (`LiquidTraits.Evaporates` — water by
default) loses depth at the rate you set, so puddles dry and ponds sink, and soaked ground under the sky dries at half
that. Never while it rains, never under a roof. Left at 0 (the default) only thin films dry off, as before.

```csharp
// e.g. a few centimetres an hour of sunshine, scaled to your clock
field.EvaporationMetersPerMinute = peak * Mathf.Max(0f, sun.y) * (1f - cloudCover);
```

A ground shader can join in: include `Packages/dev.rill.water/Runtime/Shaders/RillWater.hlsl` and call
`RillGroundFilm` (the thinnest water is not a sheet but wet, glossy ground), `RillRainRipples`, `RillSkyExposure`
(what the sky reaches). Set `LiquidMaps.Rain` (0..1) for raindrop rings.

## How it works

**Columns and spans.** The ground is a grid of square columns. A column holds up to six *spans* — the open gaps
between solid ground, one above another: the open sky over the field, a pit, a cave, a pocket. A span has a floor, a
ceiling and a depth of liquid in metres (a float: no cell units, no thresholds).

**Pipes.** Spans of neighbouring columns exchange liquid through the window where their height ranges overlap,
through a virtual pipe as deep as the water over that window, driven by the difference of their heads. The flux has
momentum (waves travel at √(g·h), a pond sloshes, a breached pocket gushes), is braked by Manning's friction (so a
sheet on a slope settles at an open channel's speed) and capped at a Froude number of 1.2 (past ~1.5 a pipe model
breaks a steep sheet into growing pulses). The outflow of a span never exceeds what it holds: volume is exact to
float precision. A completely full, roofed span is slightly compressible — its head rises far above its ceiling —
which is what pushes liquid through a tunnel and up a shaft.

**Rain, soil, drying.** Rain lands in every span open to the sky. Floors soak liquid in at a rate and up to a
capacity by their kind (sealed, dense soil, loose soil, turf), and drain slowly. Films a few millimetres thin dry
off. All the numbers are in `LiquidTuning`.

**Activity.** The grid is cut into tiles of 16 × 16 columns. A tile whose water neither changes depth nor runs
falls asleep and costs nothing; flow over its border, an edit, rain or a pour wakes it.

**Edits.** When the ground of a column changes, its liquid is set aside, the ground says where the column's gaps
are now, and the liquid is carried into the new spans — each takes what stood within its own height, the displaced
rest rises. Ground poured into a pool raises its level; a ditch through a rim drains it.

**The surface.** Water open to the sky is one closed sheet on the dual grid: the vertex of a column is a function
of that column alone (its own surface where wet, the continued surface of its neighbours where dry — diving under
the bank), so every quad and every chunk meeting there uses the same vertex: no cracks, no overlaps. Where the
surface drops by more than 0.6 m between neighbours the sheet ends on the lip and a curtain of falling water is drawn
from the flow going over it. Water under a roof keeps simpler per-body quads.

**Shading.** The shader does not shade open water from vertices: per-column maps (coverage, surface height, flow,
slope, depth, white water, which liquid) are read through cubic filters, so outlines are curves and no cell, triangle
or chunk shows. Refraction and Beer–Lambert absorption by the real thickness of water along the view ray, Fresnel
reflection, a sun glint, detail waves carried along the flow, raindrop rings, foam where water lands, runs fast or
riffles over a shallow bed. A fall's curtain is a translucent sheet, glassy at the lip and whiter toward its foot, with
streaks carried by the time the water left the lip — so they run down it and stretch as it speeds up.

## What it costs

In the game it was written for (an Apple-silicon laptop, Burst): one tick of a 160 × 160 column field with all its
100 tiles awake in a cloudburst takes about 0.75 ms (measured in the Editor with Burst safety checks off); the usual
case — a few streams and ponds — a fraction of that; still water nothing. Ticks are 60 a second, two substeps each.

0.3.0 against 0.2.1, both in one run on the same 128 × 128 landscape (hills, two pits, three soils; ten seconds of a
cloudburst, then twenty dry), medians of nine rounds:

| ms a tick | 0.2.1 | 0.3.0 | |
|---|---|---|---|
| cloudburst | 0.311 | 0.293 | ×0.94 |
| dry, no sun | 0.226 | 0.209 | ×0.93, the same water to the bit |
| dry, a high sun | 0.226 | 0.199 | ×0.88 |

(The flux job takes the snapshot the apply job mixes from, and a tick's jobs wait for each other on the workers: three
waits a tick instead of seven.)

## Limits

- It is shallow water in layers: a height of water per gap. No breaking waves, splashes or spray of its own (the fall's
  curtain and the foam are drawn; add particles where `LiquidField.Falls` says water lands).
- At most six gaps one above another in a column; a fixed grid, made once.
- The tuning (`LiquidTuning`) is constants: change them in the source.
- Evaporation is one rate for the whole field (the sun is the host's): no shade of its own but a roof over the water.
- The maps for shaders are globals: one field is drawn at a time.
- The water shader is URP (Forward), with Opaque and Depth textures.

## Tests

`Tests/Editor/LiquidFieldTests.cs` measures the liquid on the package's own grounds: a bowl fills level and nothing
is lost but what dries off thin films; a sheet on three slopes runs at Manning's speed; water poured into one shaft
rises in the other; ground raised under a pond lifts it, a ditch drains it; rain stands on rock, soaks into soil,
turf drinks it; rain muddies groundwater; oil and water do not mix and oil runs slower; pumping and wading; still water
sleeps and wakes; a pond is drawn as one level sheet whatever the chunk size; a fall is drawn and churns, and every
ribbon of its curtain faces the way the water is thrown (three ledges); the shader
map shows water where it stands and gives a bank beside it the water's level; the same run twice is the same to the bit;
under the sun a pond sinks at the evaporation rate (three rates), without it keeps its water, oil does not evaporate,
nothing does while it rains, and the sun dries soaked ground.
`Tests/Editor/LiquidTraitsTests.cs` measures the traits: a glue film holds on three slopes and its excess runs, it does
not soak into three soils or take rain, an oil made to dry dries and water made not to does not, a liquid sets on time
and to the volume (also while the ground under it is rebuilt), a fresh pour makes it younger, pumped out it does not set,
water runs round it, each type is drawn in the map channel it was given, and without traits nothing changes to the bit.

## Working on it

Clone the repository into a Unity project's `Packages` folder (`Packages/dev.rill.water`): it is then an embedded
package, editable, and its tests show in the Test Runner.
