using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Rill
{
    /// <summary>
    /// Every number the liquid is tuned by, in one place (metres, seconds; rates per second unless said otherwise).
    /// </summary>
    public static class LiquidTuning
    {
        // ---- flow (LiquidFluxJob)
        /// <summary>
        /// Wave damping (1/s): how fast a pond stops sloshing. It acts on still water only — it fades out as the head
        /// drop along a pipe approaches <see cref="RunningSlope"/>, so water running downhill is held back by the ground's
        /// roughness alone.
        /// </summary>
        public const float Damp = 0.6f;
        public const float RunningSlope = 0.03f;
        /// <summary>
        /// A flow into another tile thinner than this (m of depth per substep) does not cross: two pools at rest on either
        /// side of a tile border would otherwise keep each other awake with rounding-error trickles.
        /// </summary>
        public const float BorderTrickle = 1e-6f;
        /// <summary>Viscous drag of thin films (m²/s over depth²): below a few millimetres water creeps.</summary>
        public const float FilmDrag = 2e-5f;
        /// <summary>
        /// Manning's roughness of the ground (s/m^⅓): the friction of running water grows with its speed and falls with
        /// its depth, so a sheet on a slope settles at h^⅔·√slope / n — 0.05 is a rough natural bed (dug ground, grass).
        /// </summary>
        public const float Manning = 0.05f;
        /// <summary>
        /// Water never runs faster than this many times √(g·depth) (its Froude number). Past ~1.5 a uniform sheet is
        /// unstable — it breaks into roll waves, which in a pipe model (no shocks to spend their energy) grow into
        /// pulses several times the stream's depth. Capped, the steepest slopes carry a steady, slightly deeper sheet.
        /// </summary>
        public const float MaxFroude = 1.2f;
        /// <summary>Deepest water (m) a pipe's cross-section counts: caps the wave speed √(g·h) the time step must resolve.</summary>
        public const float MaxPipeDepth = 2f;
        /// <summary>A sleeping tile is woken by a lower active neighbour when its water stands this much (m) higher.</summary>
        public const float PullMargin = 2e-4f;
        /// <summary>Shallowest depth (m) the velocity for shading is taken over (thinner water would read as racing).</summary>
        public const float VelocityDepth = 0.005f;

        // ---- rain, soaking, drying (LiquidSoakJob); floor kinds: 1 dense soil, 2 loose spoil, 3 turf, 0 rock (takes nothing)
        /// <summary>Ticks between soak passes.</summary>
        public const int SoakEvery = 6;
        /// <summary>
        /// Turf drinks 0.29 m a minute: all of any rain short of a full downpour (0.33 m/min), and seven eighths of that.
        /// The eighth it can't take runs off over the grass — a thin sheet on the slopes, puddles in the hollows — and soaks
        /// away within minutes once the rain eases. (The game's downpour is ~100× a real one so that pits fill in minutes;
        /// shedding more than this would turn every hollow of the field into a lake.)
        /// </summary>
        public const float SoilSoakRate = 0.05f / 60f, SpoilSoakRate = 0.2f / 60f, TurfSoakRate = 0.29f / 60f;
        /// <summary>How much water (m) the ground under a column takes in before it is full (turf: more than any one storm brings).</summary>
        public const float SoilCapacity = 0.06f, SpoilCapacity = 0.3f, TurfCapacity = 3f;
        /// <summary>Soaked ground drains (and so takes in more) at this rate.</summary>
        public const float GroundDrainRate = 0.01f / 60f;
        /// <summary>Films thinner than <see cref="DryingFilm"/> dry off at this rate under a clear sky.</summary>
        public const float Evaporation = 0.0006f / 60f;
        public const float DryingFilm = 0.005f;
        /// <summary>Of <see cref="LiquidField.EvaporationMetersPerMinute"/>, the share soaked ground under the sky loses (it
        /// dries slower than open water).</summary>
        public const float GroundEvaporationShare = 0.5f;
        /// <summary>Soaking, drying and rain wake a column's tile (and are reported) once they have changed it by this much (m) in all.</summary>
        public const float SoakWake = 0.001f;

        // ---- activity (LiquidField)
        /// <summary>Surface change (m per tick) from which a tile's sheet is re-meshed at once.</summary>
        public const float MeshEpsilon = 0.0007f;
        /// <summary>Below this share of <see cref="MeshEpsilon"/> per tick a tile counts as quiet.</summary>
        public const float QuietShare = 0.02f;
        /// <summary>…and its water must run slower than this (m/s): a steady stream changes no depth, yet must not be frozen.</summary>
        public const float QuietSpeed = 0.004f;
        /// <summary>
        /// Water thinner than this (m) doesn't count as running: a film creeping off a bump for minutes is not seen (it is
        /// drawn as wet ground) and must not keep its tile awake; if it still changes a depth noticeably, that does.
        /// </summary>
        public const float RunningDepth = 0.003f;
        /// <summary>Quiet ticks before a tile sleeps.</summary>
        public const int QuietTicksToSleep = 45;
        /// <summary>Ticks between re-meshes of a tile that changes only slowly.</summary>
        public const int SlowReportEvery = 15;

        // ---- the sky-water map (LiquidSkyMapJob): what the shaders see of water open to the sky
        /// <summary>
        /// Depth at which water starts to be drawn as a sheet, and over which it comes in fully (1.5 → 3.5 cm). Under it
        /// the ground is drawn wet and glossy instead. The sheet needs more depth than the drawn ground has relief (bumps
        /// of 3 cm and more): a film a centimetre deep crossed every bump — contour stripes along its edge — and showed
        /// its mesh wherever the ground stepped.
        /// </summary>
        public const float StandingFrom = 0.015f, StandingRange = 0.02f;
        /// <summary>
        /// Slope of the water's own surface between neighbouring columns from which it stops being drawn as a sheet
        /// (gone at twice that): 0.3 ≈ 17°. Still water is level and a stream down a dug channel falls 0.15; a film over
        /// rubble follows the stones at 0.4 – 1.2.
        /// </summary>
        public const float SheetSlope = 0.3f;
        /// <summary>Water this deep (m) is drawn as a sheet however steep its surface.</summary>
        public const float DeepSheet = 0.16f;
        /// <summary>Depth of a full film (the terrain shader's wet, glossy ground).</summary>
        public const float FullFilm = 0.004f;
        /// <summary>
        /// Neighbouring columns whose surfaces (or floors) differ by no more than this (m) carry one sheet of water (a slope
        /// up to ~50°); a bigger drop is a ledge: the sheet ends there and the water falls. See <see cref="LiquidMath.OneSheet"/>.
        /// </summary>
        public const float JoinDrop = 0.6f;
        /// <summary>Speed (m/s) from which running water turns white, and the depth (m) it needs to churn.</summary>
        public const float WhiteWaterSpeed = 1f, WhiteWaterDepth = 0.08f;
        /// <summary>
        /// A shallow run breaks into riffles: flecks of white from this speed (m/s), full at <see cref="RiffleFullSpeed"/>,
        /// once the sheet is <see cref="RiffleDepth"/> deep (a film has nothing to break), never more than
        /// <see cref="RiffleFoam"/> of full white water.
        /// </summary>
        public const float RiffleSpeed = 0.5f, RiffleFullSpeed = 1.3f, RiffleDepth = 0.015f, RiffleFoam = 0.45f;
        /// <summary>
        /// Flow over a ledge (m³/s per column) below which nothing is drawn falling — a trickle runs down the face, it does
        /// not leave it (6 L/s per metre: rain running into a pit stays under it) — and from which it is a full sheet
        /// (24 L/s per metre).
        /// </summary>
        public const float MinFall = 0.003f, FullFall = 0.012f;
        /// <summary>
        /// Where the ground's face is known (<see cref="ILiquidFace"/>) a flow under <see cref="MinFall"/> is drawn too, as
        /// rivulets down the face: from this much (m³/s per column).
        /// </summary>
        public const float MinTrickle = 0.0004f;
        /// <summary>
        /// Flow over a ledge (m²/s: m³/s per metre of lip) up to which the water clings to the face, and from which it leaps
        /// clear of it.
        /// </summary>
        public const float ClingFlow = 0.035f, LeapFlow = 0.14f;
        /// <summary>Water landing from a ledge churns the water it lands in: all white from this drop (m).</summary>
        public const float FullDrop = 1f;
        /// <summary>Seconds foam lives once nothing makes it any more (it rides the flow meanwhile).</summary>
        public const float FoamLife = 2.5f;

        // ---- runs down steep ground (LiquidRuns)
        /// <summary>The surface falling this steeply from a column to the next (m a metre) is a run: drawn on the ground itself.</summary>
        public const float RunSlope = 0.48f;
        /// <summary>A lip's flow (m³/s) around which its run fades in: well under it nothing is drawn, well over it all of it.</summary>
        public const float RunTrickle = 0.0008f;
        /// <summary>How fast (1/s) a run follows its lip's flow.</summary>
        public const float RunEase = 3.6f;
        /// <summary>What the amounts of water in the runs' maps are multiplied by (the shader divides by it).</summary>
        public const float RunAmount = 64f;
    }

    /// <summary>Shared rules of the layered liquid (Burst-safe statics). Heights are metres, grid-local.</summary>
    public static class LiquidMath
    {
        /// <summary>Ceiling of a span open to the sky.</summary>
        public const float Sky = 1e7f;
        public const float G = 9.81f;
        /// <summary>A full, confined span is this much stiffer than open water: pressure builds fast and pushes liquid out.</summary>
        public const float Compressibility = 8f;
        /// <summary>Overlap (m) two spans need to pass liquid.</summary>
        public const float MinWindow = 0.02f;

        // Directions: 0 +x, 1 −x, 2 +z, 3 −z (opposite = d ^ 1).
        public static int Dx(int d) => d == 0 ? 1 : d == 1 ? -1 : 0;
        public static int Dz(int d) => d == 2 ? 1 : d == 3 ? -1 : 0;

        /// <summary>Head (m) of a span: its surface, or — when it's full — its ceiling plus the pressure of what's pressed in.</summary>
        public static float Head(float floor, float ceil, float depth)
        {
            var room = ceil - floor;
            return depth <= room ? floor + depth : ceil + (depth - room) * Compressibility;
        }

        /// <summary>
        /// x^(4/3) for x &gt; 0 (Manning's depth term), to a few parts in a million: a cube root from a bit-level first guess
        /// and two Newton steps. The flux job takes it for every pipe of every wet column twice a tick — the library pow
        /// was most of that job's time.
        /// </summary>
        public static float Pow43(float x)
        {
            var y = math.asfloat(math.asint(x) / 3 + 709921077);
            y = (2f * y + x / (y * y)) * (1f / 3f);
            y = (2f * y + x / (y * y)) * (1f / 3f);
            return x * y;
        }

        /// <summary>The same, four at once.</summary>
        public static float4 Pow43(float4 x)
        {
            var y = math.asfloat(math.asint(x) / 3 + 709921077);
            y = (2f * y + x / (y * y)) * (1f / 3f);
            y = (2f * y + x / (y * y)) * (1f / 3f);
            return x * y;
        }

        /// <summary>
        /// Do two neighbouring columns' open spans carry one sheet of liquid? They do where the surface runs on from one
        /// to the other — whatever the ground does under it:
        /// <list type="bullet">
        /// <item>both wet: their surfaces (or their floors — a thin sheet down a steep slope) are within
        /// <paramref name="limit"/> of each other. A pond over rubble or over a shaft in its bed is one sheet; a pool
        /// below a ledge is another sheet than the one pouring into it;</item>
        /// <item>one dry: its ground is not a ledge below the other's surface (a bank or a wall of any height is where
        /// the sheet ends in the ground; a drop of more than <paramref name="limit"/> is where it falls);</item>
        /// <item>both dry: continuous ground.</item>
        /// </list>
        /// </summary>
        public static bool OneSheet(float floorA, float depthA, float floorB, float depthB, float limit)
        {
            var wetA = depthA > LiquidField.WetDepth;
            var wetB = depthB > LiquidField.WetDepth;
            if (math.abs(floorA - floorB) <= limit) return true;
            if (wetA && wetB) return math.abs(floorA + depthA - floorB - depthB) <= limit;
            if (wetA) return floorB >= floorA + depthA - limit;
            if (wetB) return floorA >= floorB + depthB - limit;
            return false;
        }

        /// <summary>Visible surface (m): the liquid's top, never above the span's ceiling.</summary>
        public static float Surface(float floor, float ceil, float depth) => math.min(floor + depth, ceil);

        /// <summary>White water 0..1: only where it runs fast and deep enough to churn (a creeping film stays clear).</summary>
        public static float WhiteWater(float2 velocity, float depth) =>
            math.saturate((math.length(velocity) - LiquidTuning.WhiteWaterSpeed) * 0.5f) * math.saturate(depth / LiquidTuning.WhiteWaterDepth);

        /// <summary>Riffles 0..<see cref="LiquidTuning.RiffleFoam"/>: a shallow sheet running fast over its bed.</summary>
        public static float Riffle(float2 velocity, float depth) =>
            LiquidTuning.RiffleFoam * math.saturate((math.length(velocity) - LiquidTuning.RiffleSpeed) / (LiquidTuning.RiffleFullSpeed - LiquidTuning.RiffleSpeed))
            * math.saturate(depth / LiquidTuning.RiffleDepth);

        public static bool Family(byte t, byte water, byte rain) => t != 0 && (t == water || t == rain);

        public static bool Compatible(byte a, byte b, byte water, byte rain) =>
            a == 0 || b == 0 || a == b || (Family(a, water, rain) && Family(b, water, rain));
    }
}
