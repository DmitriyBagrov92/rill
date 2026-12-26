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
- **Blasts and splashes.** A charge throws the pond into the air and drives a wave out of it; a body falling in raises a
  crown. What flies is the liquid itself, in lumps, and all of it comes back down.
- **Several liquids** that do not mix (water and oil, say), each with its own flow rate and optics; rainwater muddies groundwater.
- **Drawn as one sheet.** No cracks or seams between cells or chunks, puddle edges and waves that are curves, foam where
  water runs fast.
- **Lies on steep ground.** Down a bank or a ledge the water is a film on the ground's own mesh: it leaves through the low
  places of the lip, gathers in the hollows, winds round bends and clouds a little on its way. No air under it, from any side.
- **Still water costs nothing.** Tiles of the grid sleep when their water rests.

MIT licence. Unity 6 (6000.0+), Burst, Collections, Mathematics. The simulation is render-pipeline-agnostic; the water
shader is for URP.

| | |
|---|---|
| ![A stream down a valley, two waterfalls, a pond](Documentation~/images/valley.png) | The demo valley: a spring at its head, the stream finds its own way down, goes over a ledge in two falls and fills the hollow below. |
| ![The falls from closer](Documentation~/images/falls.png) | Where the stream goes over the ledge it is a film on the ledge's own mesh (`LiquidRuns`): it leaves through the low places of the lip, in threads that keep to the wall down to its foot, a little cloudier on the way. Nothing hangs in the air, from any side. |
| ![A blast in the pond](Documentation~/images/blast.png) | A blast in the pond (`LiquidField.Blast`), half a second later: part of the water is in the air, the rest is driven outward and closes over the hole. The lumps that fly are the pond's own water; the sample's `Spray` draws them as torn sheets and drops. |
| ![Waves on the pond](Documentation~/images/waves.png) | The waves a blast leaves behind, close to: each half-metre cell is drawn on a curve through its neighbours' heights (`Smooth`), so crests are round. |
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
goes to zero); then rain on it. Blast the pond, or throw a stone into it. Pour glue on the bank: a grey film clings to the slope, only its excess runs down, the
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
with `LiquidSheetJob` (any chunk size; chunks share their border vertices; `field.TraceFaces()` first, and
`Faces = field.Faces`), and calls `LiquidMaps.Update` once a frame. `Smooth` is how many steps a cell of a wave is drawn
in (1 to 4), `Eye` and `SmoothWithin` keep that near the camera. A host with its own chunks and frame order uses those two directly.

### Blasts and splashes

```csharp
// A charge going off in or beside water: up to 9 m/s upward within 2.5 m, the water out to twice as far driven away.
float thrown = field.Blast(at, radius: 2.5f, speed: 9f);            // m³ now in the air
// A body falling in: what it throws up, how fast it shoves the water aside, and the way it was going.
field.Splash(at, radius: 0.8f, speed: 4f, thrown: 0.15f, push: 1.5f, lean: velocity * 0.2f);

// Draw it: where lumps were thrown and where they landed since the last call (metres, grid-local).
foreach (var e in field.Thrown) Emit(e.Position, e.Velocity, e.Volume);
foreach (var e in field.Landed) Crown(e.Position, e.Velocity);
field.ClearDropEvents();
```

What it does, in order: the water over the charge goes up in lumps that fly their own arcs; the water round it is pushed
outward and leaves a hole; the hole closes, a wave runs out and comes back from the banks; the lumps rain down, each
putting its volume back where it lands. The package moves the water and tells you where the lumps are; drops, bubbles and
sound are yours (`Samples~/Valley/Spray.cs` is a small start). What is in the air is not in `TotalVolume()` but in
`AirborneVolume`: call `LandDrops()` before you save. A sluggish liquid (a low flow rate) heaves instead of splashing.

### Falls on your own ground: `ILiquidFace`

`HeightGround` tells the field where its rock is. For your own ground implement one method and set `field.Face`:

```csharp
// For each lip: how far the ground reaches out from From along Dir (m), at LiquidFace.Samples heights from Top down to Bottom.
public void Trace(NativeArray<LiquidLip> lips, NativeArray<float> reach) { … }
```

It is asked only about ledges that water goes over, once each until the ground there changes. A trickle is then drawn
on the face, and a stream leaps off it the farther the more it carries. Without it falls are drawn from the columns'
heights alone.

### Water on steep ground: `LiquidRuns`

Give `LiquidView` the ground's meshes and the water on its slopes is drawn on them:

```csharp
view.Ground = new[] { groundMeshFilter };
```

With ground of your own, say how far a point is from its drawn surface, and use `LiquidRuns` directly:

```csharp
// ILiquidShape: + in the air, − in the ground, in metres. Far from the surface only the sign matters.
public void Distance(NativeArray<float3> points, NativeArray<float> distance, int count) { … }

runs = new LiquidRuns(field, origin, shape);
runs.GroundChanged(min, max);                 // the drawn ground changed in this box
runs.Update(Time.deltaTime, camera.position); // once a drawn frame, after the field's step
foreach (var chunk in chunks)
    if (runs.Touches(chunk.bounds)) runs.Draw(chunk.mesh, chunk.matrix, chunk.bounds);
```

If your ground shader draws the ground wet (`RillGroundFilm`), set `runs.Bed` to about 0.8, so that it is as dark under the
film as round it.

It is asked about 12 bricks of 8 × 8 × 8 points a frame at most (`BakePerFrame`), only where water runs, once each
until `GroundChanged`. Without it steep water is drawn as sheets and curtains, as before.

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
rest rises. Ground poured into a pool raises its level; a ditch through a rim drains it. Flow and speed are carried over
too wherever the gap to the neighbour is still there, so water runs on over ground that is being dug or is settling.

**The surface.** Water open to the sky is one closed sheet on the dual grid: the vertex of a column is a function
of that column alone (its own surface where wet, the continued surface of its neighbours where dry — diving under
the bank), so every quad and every chunk meeting there uses the same vertex: no cracks, no overlaps. Where the
surface drops by more than 0.6 m between neighbours the sheet ends on the lip and falling water is drawn from the flow
going over it, down the face of the ledge. Where the sheet bends, a cell is cut into up to 4 × 4 on Catmull–Rom curves; the
points on an edge depend on that edge alone, so fine and coarse cells meet without a crack. Water under a roof keeps simpler per-body quads.

**Steep ground.** Where the surface falls by more than 48 cm a metre the sheet is no good: it hangs between column centres
over ground that is drawn finer. There each lip's water is followed down the drawn ground in twelve lanes: more of it
through the lip's low places, sliding, clinging to the wall, leaving it under an overhang (there the curtain stays). The
lanes are laid into a sparse 3-D map (bricks of 0.7 m, only where water runs), and the ground's mesh is drawn once more
with a shader that reads it: how much water, how fast, and which place on the lip it came from. Threads keep that place all
the way down, round every bend. Whether a point is wet is the steady flow's word; lumps running down only swell it, so
a trickle does not blink. The lanes are followed on worker threads, and only when a lip or the ground has changed.

**Shading.** The shader does not shade open water from vertices: per-column maps (coverage, surface height, flow,
slope, depth, white water, which liquid) are read through cubic filters, so outlines are curves and no cell, triangle
or chunk shows. Refraction and Beer–Lambert absorption by the real thickness of water along the view ray, Fresnel
reflection, a sun glint, detail waves carried along the flow, raindrop rings, foam where water lands, runs fast or
riffles over a shallow bed; the bed shows through the foam. A run is glassy at the lip and only clouds on its way down, each thread at
its own place. A curtain (under an overhang, or without `LiquidRuns`) is strands of two sizes over wetted rock, whiter toward its foot,
carried by the time the water left the lip — so they run down it and stretch as it speeds up.

## What it costs

In the game it was written for (an Apple-silicon laptop, Burst): one tick of a 160 × 160 column field with all its
100 tiles awake in a cloudburst takes about 0.75 ms (measured in the Editor with Burst safety checks off); the usual
case — a few streams and ponds — a fraction of that; still water nothing. Ticks are 60 a second, two substeps each.

0.4.0 against 0.3.0, both in one run on the same 128 × 128 landscape (hills, two pits, three soils; ten seconds of a
cloudburst, then twenty dry), medians of nine rounds:

| ms a tick | 0.3.0 | 0.4.0 | |
|---|---|---|---|
| cloudburst | 0.312 | 0.288 | ×0.92, the same water to the bit |
| dry | 0.287 | 0.255 | ×0.89, the same water to the bit |
| cloudburst, ground edited ten times a second | 0.330 | 0.304 | ×0.92 |
| dry, ground edited ten times a second | 0.300 | 0.271 | ×0.90 |

The mesh is re-made only where water moves. All 64 chunks of a 128 × 128 pond at once:

| ms | 0.3.0 | 0.4.0, `Smooth` 1 | 0.4.0, `Smooth` 4 |
|---|---|---|---|
| level water | 0.33 | 0.36 | 0.48 |
| waves everywhere | 0.33 | 0.35 | 1.55 |

Runs, in a game that uses the package (a development build on a Mac, no vertical sync, the whole frame, the same view by
turns with the runs and with the sheets and curtains of before):

| ms a frame, mean (worst) | sheets and curtains | runs | |
|---|---|---|---|
| a wide fall into a pool | 19.18 (20.6) | 18.76 (20.4) | −2 % |
| a cloudburst, 128 lips | 30.39 (32.9) | 29.59 (35.0) | −3 % |
| a stream down a stepped ravine | 17.12 (19.2) | 17.55 (18.9) | +3 % |

A run covers more of the wall than a curtain did: where a stream was a few narrow curtains it costs a little more.

Round waves are what costs more: use `Smooth` 2, or a shorter `SmoothWithin`, on weak devices.

## Limits

- It is shallow water in layers: a height of water per gap. Crests do not curl over; what leaves the surface is lumps
  (512 at once), and drawing them is the host's (`Thrown`, `Landed`; `Falls` says where falls land).
- Runs are for water and rainwater open to the sky; other liquids, and water under a roof, keep their sheets and curtains.
  128 lips at once (the ones that matter most to the eye), within 45 m of it (`LiquidRuns.Within`).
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
`Tests/Editor/LiquidMotionTests.cs` measures water that moves: a stream, a pond's wave and a flood keep their energy while
the ground under them is rebuilt; a gap that closes stops its flow; a blast (in the middle, at the bank, on the ground
beside) drives the water outward and all of it comes back; a sluggish liquid heaves; a save in mid-splash loses nothing
(three moments); a trickle lies on a sheer face, a sloping one and one with a ledge, and a stream leaps the farther the
more it carries; waves (along the grid, aslant, a hump on a corner of four chunks) are drawn without facets or cracks; still
water keeps its coarse mesh.

`Tests/Editor/LiquidRunsTests.cs` measures water on steep ground (a bank, a ledge, a winding stepped gully): a run lies on
the ground from its lip to the foot; all the ground under it gets looked at, also where the water only brushes it; a trickle
that wavers round the least flow does not blink (three flows); sheets and curtains give way where a run has taken over and
come back; water that leaves an overhang (three depths) keeps its curtain; a steady fall is not followed again; after digging
(three depths) the run lies on the new ground; oil keeps its sheet; a cloudburst stays within its room, and
none of the falls on a hill's every side (three sizes) is left to a curtain; the ground is wet under a run and not away
from it; plain ground knows how far its ledge is from the columns beside (three drops); a wall between two columns is soaked without stripes (three drops, asked of the shader itself).

## Working on it

Clone the repository into a Unity project's `Packages` folder (`Packages/dev.rill.water`): it is then an embedded
package, editable, and its tests show in the Test Runner.
