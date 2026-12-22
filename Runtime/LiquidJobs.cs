using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Rill
{
    /// <summary>
    /// Virtual pipes: each wet span accelerates its outflow toward the neighbour span (per direction) with the lowest head
    /// it can reach through their shared window. A pipe is as deep as the water over that window, so the flow follows the
    /// shallow-water rules: waves travel at √(g·h), a sheet on a slope settles at Manning's speed h^⅔·√slope / n, a pond
    /// levels and sloshes. Flux keeps momentum, fades with friction, and the total outflow never exceeds what the span
    /// holds. Columns also wake a neighbouring tile whose water stands higher than theirs.
    /// </summary>
    [BurstCompile]
    public struct LiquidFluxJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> Columns;
        [ReadOnly] public NativeArray<byte> Count, Type;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth, FlowRates;
        [ReadOnly] public NativeArray<LiquidTraitsData> Traits;
        [NativeDisableParallelForRestriction] public NativeArray<float4> Flux;
        [NativeDisableParallelForRestriction] public NativeArray<int4> Target;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Wake;
        public int SizeX, SizeZ, TilesX, TileSize;
        public float Dt, VoxelSize;
        public byte Water, Rain;
        /// <summary>
        /// The snapshot the apply job mixes from (<see cref="LiquidSnapshotJob"/>), taken here for the column on the way:
        /// the fluxes leave mud, type and age as they are, and a pass of its own over every column cost a tenth of a tick.
        /// </summary>
        [ReadOnly] public NativeArray<float> Mud, Age;
        [NativeDisableParallelForRestriction] public NativeArray<float> MudPrev, AgePrev;
        [NativeDisableParallelForRestriction] public NativeArray<byte> TypePrev;
        /// <summary>Some liquid sets: ages travel with the liquid too.</summary>
        public bool Cures;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int index)
        {
            var c = Columns[index];
            var x = c % SizeX;
            var z = c / SizeX;
            int n = Count[c];
            for (var k = 0; k < n; k++)
            {
                MudPrev[c * MS + k] = Mud[c * MS + k];
                TypePrev[c * MS + k] = Type[c * MS + k];
            }

            if (Cures)
                for (var k = 0; k < n; k++)
                    AgePrev[c * MS + k] = Age[c * MS + k];

            var area = VoxelSize * VoxelSize;
            var tile = z / LiquidField.TileSize * TilesX + x / LiquidField.TileSize;
            // Only a column at its tile's edge has neighbours in another tile, which may sleep.
            int ix = x % LiquidField.TileSize, iz = z % LiquidField.TileSize;
            var edge = ix == 0 || iz == 0 || ix == LiquidField.TileSize - 1 || iz == LiquidField.TileSize - 1;
            for (var k = 0; k < n; k++)
            {
                var s = c * MS + k;
                var d = Depth[s];
                var wet = d > LiquidField.WetDepth;
                if (!wet && !edge)
                {
                    // Dry, and nobody to wake: nothing leaves it. (Its neighbours used to be looked over all the same — most
                    // columns of a field with a stream in it.)
                    Flux[s] = float4.zero;
                    Target[s] = new int4(-1);
                    continue;
                }

                var fs = Floor[s];
                var cs = Ceil[s];
                var h = wet ? LiquidMath.Head(fs, cs, d) : fs;
                var t = Type[s];
                var rate = t > 0 && t <= FlowRates.Length ? FlowRates[t - 1] : 1f;
                // What lies over the liquid's yield depth runs; the rest clings to the ground (LiquidTraits.StickDepth).
                var stick = t > 0 ? Traits[t - 1].StickDepth : 0f;
                if (n == 1 && !edge && wet && stick <= 0f && Open(c, s, x, z, fs, cs, d, h, t, rate, area)) continue;
                var mobile = d - stick;
                var oldF = Flux[s];
                var oldT = Target[s];
                var f = float4.zero;
                var tg = new int4(-1);
                for (var dir = 0; dir < 4; dir++)
                {
                    var nx = x + LiquidMath.Dx(dir);
                    var nz = z + LiquidMath.Dz(dir);
                    if (nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ) continue;
                    var nc = nz * SizeX + nx;
                    int nn = Count[nc];
                    var ntile = nz / LiquidField.TileSize * TilesX + nx / LiquidField.TileSize;
                    var best = -1;
                    var bestDrive = float.NegativeInfinity;
                    var bestWb = 0f;
                    for (var m = 0; m < nn; m++)
                    {
                        var sn = nc * MS + m;
                        var wb = math.max(fs, Floor[sn]);
                        var wt = math.min(cs, Ceil[sn]);
                        if (wt - wb < LiquidMath.MinWindow) continue;
                        var dn = Depth[sn];
                        var hn = dn > 0f ? LiquidMath.Head(Floor[sn], Ceil[sn], dn) : Floor[sn];
                        // A neighbour in another tile may be asleep: if its water stands above ours (or above our dry floor)
                        // it has to flow here, so its tile wakes. Sleep is not a wall.
                        if (ntile != tile && dn > LiquidField.WetDepth && hn > math.max(h, wb) + LiquidTuning.PullMargin) Wake[ntile] = 1;
                        if (!wet || mobile <= LiquidField.WetDepth || h <= wb + LiquidField.WetDepth) continue; // dry, held, or the liquid doesn't reach this window
                        if (dn > 0f && !LiquidMath.Compatible(t, Type[sn], Water, Rain)) continue;
                        // The whole drop of the surface drives the flow, also where the neighbour's water lies below this
                        // floor: the ground between two column centres is a slope, not a step (a sheet 2 cm deep on a bed
                        // falling 5 cm per column would otherwise be driven by its own 2 cm only). On a real ledge the
                        // Froude cap below holds the outflow at the speed of an overfall.
                        var drive = h - hn;
                        if (drive > bestDrive)
                        {
                            bestDrive = drive;
                            best = sn;
                            bestWb = wb;
                        }
                    }

                    if (best < 0) continue;
                    var prev = oldT[dir] == best ? oldF[dir] : 0f;
                    // The pipe is as deep as the water standing over the window on this (the upstream) side: its flow
                    // accelerates by g · depth · drive (cross-section depth × width over a pipe one column long), so a thin
                    // sheet carries little and a deep pond a lot.
                    var film = math.max(0f, math.min(h, cs) - bestWb);
                    if (stick > 0f) film = math.min(film, mobile); // (only then: rounding may put the film a hair over the depth)
                    var pipe = math.clamp(film, 1e-4f, LiquidTuning.MaxPipeDepth);
                    var q = prev + Dt * LiquidMath.G * pipe * rate * bestDrive;
                    // Friction, implicit: wave damping, the viscous drag of a film, and the ground's roughness (Manning:
                    // g·n²·|u| / h^(4/3) with u = q / (width · depth)).
                    var u = math.abs(q) / (VoxelSize * pipe);
                    var rough = LiquidMath.G * LiquidTuning.Manning * LiquidTuning.Manning * u / LiquidMath.Pow43(pipe);
                    var damp = LiquidTuning.Damp * math.saturate(1f - bestDrive / (LiquidTuning.RunningSlope * VoxelSize));
                    q = math.max(0f, q / (1f + Dt * (damp + LiquidTuning.FilmDrag / (film * film + 1e-6f) + rough)));
                    q = math.min(q, LiquidTuning.MaxFroude * math.sqrt(LiquidMath.G * pipe) * VoxelSize * pipe);
                    if (q <= 0f) continue;
                    if (ntile != tile)
                    {
                        if (q * Dt < area * LiquidTuning.BorderTrickle) continue;
                        Wake[ntile] = 1; // it flows into another tile: that one takes part (or the liquid would vanish)
                    }

                    f[dir] = q;
                    tg[dir] = best;
                }

                var outflow = (f.x + f.y + f.z + f.w) * Dt;
                var have = stick > 0f ? math.max(0f, mobile) * area : d * area;
                if (outflow > have) f *= have / outflow;
                Flux[s] = f;
                Target[s] = tg;
            }
        }

        /// <summary>
        /// The common case — one gap in this column and in the four beside it (open country) — with the four pipes reckoned
        /// at once. The same sums in the same order as below: the same water to the bit. False: not that case.
        /// </summary>
        private bool Open(int c, int s, int x, int z, float fs, float cs, float d, float h, byte t, float rate, float area)
        {
            if (x == 0 || z == 0 || x == SizeX - 1 || z == SizeZ - 1) return false;
            if ((Count[c + 1] | Count[c - 1] | Count[c + SizeX] | Count[c - SizeX]) != 1) return false;
            if (Count[c + 1] + Count[c - 1] + Count[c + SizeX] + Count[c - SizeX] != 4) return false;
            var sn = new int4(c + 1, c - 1, c + SizeX, c - SizeX) * MS;
            var floor = new float4(Floor[sn.x], Floor[sn.y], Floor[sn.z], Floor[sn.w]);
            var ceil = new float4(Ceil[sn.x], Ceil[sn.y], Ceil[sn.z], Ceil[sn.w]);
            if (math.any(ceil < LiquidMath.Sky)) return false;
            var dn = new float4(Depth[sn.x], Depth[sn.y], Depth[sn.z], Depth[sn.w]);
            var hn = math.select(floor, floor + dn, dn > 0f);
            var wb = math.max(fs, floor);
            var runs = (math.min(cs, ceil) - wb >= LiquidMath.MinWindow) & (h > wb + LiquidField.WetDepth);
            for (var k = 0; k < 4; k++)
                if (dn[k] > 0f && Type[sn[k]] != t && !LiquidMath.Compatible(t, Type[sn[k]], Water, Rain)) runs[k] = false;
            if (!math.any(runs))
            {
                Flux[s] = float4.zero;
                Target[s] = new int4(-1);
                return true;
            }

            var drive = h - hn;
            var prev = math.select(float4.zero, Flux[s], Target[s] == sn);
            var film = math.max(0f, math.min(h, cs) - wb);
            var pipe = math.clamp(film, 1e-4f, LiquidTuning.MaxPipeDepth);
            var q = prev + Dt * LiquidMath.G * pipe * rate * drive;
            var u = math.abs(q) / (VoxelSize * pipe);
            var rough = LiquidMath.G * LiquidTuning.Manning * LiquidTuning.Manning * u / LiquidMath.Pow43(pipe);
            var damp = LiquidTuning.Damp * math.saturate(1f - drive / (LiquidTuning.RunningSlope * VoxelSize));
            q = math.max(0f, q / (1f + Dt * (damp + LiquidTuning.FilmDrag / (film * film + 1e-6f) + rough)));
            q = math.min(q, LiquidTuning.MaxFroude * math.sqrt(LiquidMath.G * pipe) * VoxelSize * pipe);
            runs &= q > 0f;
            var f = math.select(float4.zero, q, runs);
            var outflow = (f.x + f.y + f.z + f.w) * Dt;
            var have = d * area;
            if (outflow > have) f *= have / outflow;
            Flux[s] = f;
            Target[s] = math.select(new int4(-1), sn, runs);
            return true;
        }
    }

    /// <summary>
    /// Keeps what the listed columns' spans held before a step (muddiness, type): the apply step reads its neighbours'
    /// previous values while it writes the new ones. Only spans that can pass liquid matter — those of active columns
    /// (a sleeping column's pipes are shut).
    /// </summary>
    [BurstCompile]
    public struct LiquidSnapshotJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> Columns;
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Mud, Age;
        [ReadOnly] public NativeArray<byte> Type;
        [NativeDisableParallelForRestriction] public NativeArray<float> MudPrev, AgePrev;
        [NativeDisableParallelForRestriction] public NativeArray<byte> TypePrev;
        /// <summary>Some liquid sets: ages travel with the liquid too.</summary>
        public bool Cures;

        public void Execute(int index)
        {
            // Only the spans the column has: slots past its count never pass liquid (rebuilt columns clear all their
            // pipes, and the flux job sets only real spans'), so nothing reads theirs.
            var c = Columns[index];
            var s0 = c * LiquidField.MaxSpans;
            int n = Count[c];
            for (var k = 0; k < n; k++)
            {
                MudPrev[s0 + k] = Mud[s0 + k];
                TypePrev[s0 + k] = Type[s0 + k];
            }

            if (!Cures) return;
            for (var k = 0; k < n; k++) AgePrev[s0 + k] = Age[s0 + k];
        }
    }

    /// <summary>
    /// Applies the pipes: each span loses its outflow and gathers what its neighbours' pipes point into it (with their
    /// muddiness); its velocity is the net flow through its faces over its cross-section.
    /// </summary>
    [BurstCompile]
    public struct LiquidApplyJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> Columns;
        [ReadOnly] public NativeArray<byte> Count, TypePrev;
        [ReadOnly] public NativeArray<float> Floor, Ceil, MudPrev, AgePrev;
        [ReadOnly] public NativeArray<float4> Flux;
        [ReadOnly] public NativeArray<int4> Target;
        [NativeDisableParallelForRestriction] public NativeArray<float> Depth, Mud, Activity, Speed, Age;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Type;
        [NativeDisableParallelForRestriction] public NativeArray<float2> Vel;
        public int SizeX, SizeZ;
        public float Dt, VoxelSize;
        /// <summary>Some liquid sets (<see cref="LiquidTraits.CureSeconds"/>): its age travels with it, as its muddiness does.</summary>
        public bool Cures;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int index)
        {
            var c = Columns[index];
            var x = c % SizeX;
            var z = c / SizeX;
            int n = Count[c];
            var area = VoxelSize * VoxelSize;
            var activity = Activity[c];
            var speed = Speed[c];
            for (var k = 0; k < n; k++)
            {
                var s = c * MS + k;
                var inflow = 0f;
                var mudIn = 0f;
                var ageIn = 0f;
                byte inType = 0;
                var dirIn = float4.zero; // inflow arriving from the neighbour in direction d
                for (var d = 0; d < 4; d++)
                {
                    var nx = x + LiquidMath.Dx(d);
                    var nz = z + LiquidMath.Dz(d);
                    if (nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ) continue;
                    var nc = nz * SizeX + nx;
                    var opp = d ^ 1;
                    int nn = Count[nc]; // (slots past a column's count have no pipes)
                    for (var m = 0; m < nn; m++)
                    {
                        var sm = nc * MS + m;
                        if (Target[sm][opp] != s) continue;
                        var q = Flux[sm][opp] * Dt;
                        if (q <= 0f) continue;
                        inflow += q;
                        dirIn[d] += q;
                        mudIn += q * MudPrev[sm];
                        if (Cures) ageIn += q * AgePrev[sm];
                        inType = TypePrev[sm];
                    }
                }

                var f = Flux[s];
                var outflow = (f.x + f.y + f.z + f.w) * Dt;
                var v0 = Depth[s] * area;
                var kept = math.max(0f, v0 - outflow);
                var v1 = kept + inflow;
                if (v1 <= 1e-9f)
                {
                    Depth[s] = 0f;
                    Mud[s] = 0f;
                    Type[s] = 0;
                    Vel[s] = float2.zero;
                    Age[s] = 0f;
                }
                else
                {
                    Mud[s] = (MudPrev[s] * kept + mudIn) / v1;
                    Depth[s] = v1 / area;
                    if (TypePrev[s] == 0 || v0 <= 1e-9f) Type[s] = inType != 0 ? inType : TypePrev[s];
                    // A setting liquid keeps its age wherever it runs (mixed by volume): a pour sets as one.
                    if (Cures) Age[s] = (AgePrev[s] * kept + ageIn) / v1;
                    // Net flow through the faces (m³ per step) over the wet cross-section → m/s.
                    var h = math.max(math.min(v1 / area, Ceil[s] - Floor[s]), LiquidTuning.VelocityDepth);
                    var fx = (f.x - f.y) * Dt + dirIn[1] - dirIn[0];
                    var fz = (f.z - f.w) * Dt + dirIn[3] - dirIn[2];
                    Vel[s] = new float2(fx, fz) / (2f * Dt * VoxelSize * h);
                    // How fast liquid passes through the span whatever its net direction (a steady stream changes no
                    // depth but is not at rest).
                    if (v1 >= LiquidTuning.RunningDepth * area) speed = math.max(speed, (inflow + outflow) / (2f * Dt * VoxelSize * h));
                }

                activity = math.max(activity, math.abs(v1 - v0) / area);
            }

            Activity[c] = activity;
            Speed[c] = speed;
        }
    }

    /// <summary>
    /// Rain into every span open to the sky, soaking into turf / spoil / soil floors (up to what the ground holds; it drains
    /// slowly), thin films drying off, and — at the host's <see cref="Evaporation"/> — open water evaporating, pools too,
    /// and the ground under the sky drying. Wakes the tiles whose liquid changed.
    /// </summary>
    [BurstCompile]
    public struct LiquidSoakJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Count, Kind;
        [ReadOnly] public NativeArray<float> Ceil;
        [NativeDisableParallelForRestriction] public NativeArray<float> Depth, Mud, Moist, Activity, Debt;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Type, Wake;
        public int SizeX, TilesX, TileSize;
        public float Dt;
        /// <summary>Rain now (m of water per second on open ground).</summary>
        public float Rain;
        /// <summary>Evaporation now (m of water per second from open water under the sky; 0: films only).</summary>
        public float Evaporation;
        public byte Water;
        [ReadOnly] public NativeArray<LiquidTraitsData> Traits;

        private const int MS = LiquidField.MaxSpans;

        private static float Rate(int kind) =>
            kind == 3 ? LiquidTuning.TurfSoakRate : kind == 2 ? LiquidTuning.SpoilSoakRate : kind == 1 ? LiquidTuning.SoilSoakRate : 0f;

        private static float Capacity(int kind) =>
            kind == 3 ? LiquidTuning.TurfCapacity : kind == 2 ? LiquidTuning.SpoilCapacity : kind == 1 ? LiquidTuning.SoilCapacity : 0f;

        public void Execute(int c)
        {
            int n = Count[c];
            if (n == 0) return;
            var moist = Moist[c];
            var changed = 0f;
            var top = c * MS + n - 1;
            var sky = Ceil[top] > LiquidMath.Sky * 0.5f;
            // Rain lands on what is there; a liquid that takes none lets it run off (it is lost).
            var takesRain = Depth[top] <= 0f || Type[top] == 0 || Traits[Type[top] - 1].TakesRain != 0;
            if (sky && Rain > 0f && takesRain)
            {
                var add = Rain * Dt;
                var d = Depth[top];
                Mud[top] = (Mud[top] * d + add) / (d + add);
                if (d <= 0f || Type[top] == 0) Type[top] = Water;
                Depth[top] = d + add;
            }

            for (var k = 0; k < n; k++)
            {
                var s = c * MS + k;
                var d = Depth[s];
                if (d <= 0f) continue;
                int kind = Kind[s];
                var take = 0f;
                var traits = Type[s] != 0 ? Traits[Type[s] - 1] : default;
                if (kind != 0 && (Type[s] == 0 || traits.Soaks != 0))
                    take = math.min(d, math.min(Rate(kind) * Dt, math.max(0f, Capacity(kind) - moist)));
                // Only a film dries off (a pond's loss would be invisible, and the liquid's mass stays exact).
                if (k == n - 1 && sky && Rain <= 0f && d < LiquidTuning.DryingFilm && Type[s] != 0 && traits.Evaporates != 0)
                    take += math.min(d - take, LiquidTuning.Evaporation * Dt);
                // The host's sun on open water: a pond sinks, a puddle dries (a liquid that evaporates, under the sky, dry weather).
                if (k == n - 1 && sky && Rain <= 0f && Evaporation > 0f && Type[s] != 0 && traits.Evaporates != 0)
                    take += math.min(d - take, Evaporation * Dt);
                if (take <= 0f) continue;
                moist += kind != 0 ? math.min(take, Rate(kind) * Dt) : 0f;
                d -= take;
                if (d <= 1e-6f)
                {
                    d = 0f;
                    Type[s] = 0;
                    Mud[s] = 0f;
                }

                Depth[s] = d;
                changed = math.max(changed, take);
            }

            var drying = sky && Rain <= 0f ? Evaporation * LiquidTuning.GroundEvaporationShare : 0f; // the sun dries the soaked ground too
            Moist[c] = math.max(0f, moist - (LiquidTuning.GroundDrainRate + drying) * Dt);
            if (sky && Rain > 0f && takesRain && Depth[top] > LiquidField.WetDepth) changed = math.max(changed, Rain * Dt);
            // Slow changes (a pond sinking into soil, drizzle) add up per column; once they amount to something the tile
            // wakes for a moment, so the surface, the cells and the sky map follow instead of going stale.
            if (changed <= 0f) return;
            var debt = Debt[c] + changed;
            if (debt < LiquidTuning.SoakWake)
            {
                Debt[c] = debt;
                return;
            }

            Debt[c] = 0f;
            Activity[c] = math.max(Activity[c], debt);
            var x = c % SizeX;
            var z = c / SizeX;
            Wake[z / TileSize * TilesX + x / TileSize] = 1;
        }
    }

    /// <summary>
    /// The water open to the sky as a per-column map for the shaders (read through a smooth B-spline, so every outline drawn
    /// from it is a curve, never the cells'): x = standing water (0 below ~6 mm … 1 from ~1.8 cm — the water shader draws a
    /// sheet there), y = its surface (or, dry, the ground) height (m, world; a dry bank counted as covered gets the level of
    /// the water it borders), z = a film of water on the ground (0 dry … 1
    /// from ~4 mm — the terrain shader makes it dark and glossy, so thin rain films read as wet ground, not as tiles).
    /// </summary>
    [BurstCompile]
    public struct LiquidSkyMapJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth, Mud;
        [ReadOnly] public NativeArray<float4> Flux;
        [ReadOnly] public NativeArray<int4> Target;
        [WriteOnly] public NativeArray<half4> Map;
        public float OriginY, VoxelSize;
        public int SizeX, SizeZ;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int c)
        {
            int n = Count[c];
            var s = c * MS + n - 1;
            if (n == 0 || Ceil[s] < LiquidMath.Sky * 0.5f)
            {
                Map[c] = new half4(half.zero, (half)(-1000f), half.zero, half.zero);
                return;
            }

            var d = Depth[s] > LiquidField.WetDepth ? Depth[s] : 0f;
            var film = math.saturate(d / LiquidTuning.FullFilm);
            var x = c % SizeX;
            var z = c / SizeX;
            var standing = d > 0f ? Sheet(x, z, s, d) : 0f;
            var surface = Floor[s] + d;
            // Dry ground that stands above water next to it (a bank, a pit wall) counts as covered: the sheet runs level
            // into it and the terrain itself cuts the waterline. Without this the smooth outline would end the water half a
            // column short of every wall.
            // Dry ground next to water has that water's level for its height, not its own ground's: a ground shader soaks
            // what lies under the height it reads here (bilinearly, so this column is mixed into the ground beside the
            // water), and with the bank's top there a pit wall was soaked well above the water, in a stripe at every row
            // of columns.
            if (d <= 0f)
            {
                var bordered = false;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, nz = z + dz;
                    if ((dx == 0 && dz == 0) || nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ) continue;
                    var nc = nz * SizeX + nx;
                    int nn = Count[nc];
                    var sn = nc * MS + nn - 1;
                    if (nn == 0 || Ceil[sn] < LiquidMath.Sky * 0.5f) continue;
                    var dn = Depth[sn];
                    if (dn <= LiquidField.WetDepth || Floor[sn] + dn > Floor[s]) continue; // dry, or its water stands above this ground
                    var eta = Floor[sn] + dn;
                    if (!bordered || eta > surface) surface = eta;
                    bordered = true;
                    standing = math.max(standing, Sheet(nx, nz, sn, dn));
                }
            }

            // w = muddiness × film: the shader divides the smoothed w by the smoothed film (normalised convolution), so the
            // colour blends only between wet columns and never fades toward "clear" at an edge.
            Map[c] = new half4((half)standing, (half)(OriginY + surface), (half)film, (half)(Mud[s] * film));
        }

        /// <summary>
        /// How much of a wet column is drawn as a sheet of water, 0..1 (the rest is wet ground). Water has a surface to
        /// draw where it stands or runs deep enough to hide the ground's relief:
        /// <list type="bullet">
        /// <item>by depth: from <see cref="LiquidTuning.StandingFrom"/>;</item>
        /// <item>not where its surface is steep — a film draped over rubble, or running down a wall, lies on the ground
        /// column by column: drawn as a sheet it was a patchwork of tilted panes cutting through the stones. Water
        /// <see cref="LiquidTuning.DeepSheet"/> deep keeps its sheet at any slope;</item>
        /// <item>on the brink of a ledge only when it goes over as a fall (the mesh ends there, in a curtain).</item>
        /// </list>
        /// </summary>
        private float Sheet(int x, int z, int s, float d)
        {
            var standing = math.saturate((d - LiquidTuning.StandingFrom) / LiquidTuning.StandingRange);
            var eta = Floor[s] + d;
            var steep = 0f;
            var over = 1f;
            var ledge = false;
            for (var dir = 0; dir < 4; dir++)
            {
                int nx = x + LiquidMath.Dx(dir), nz = z + LiquidMath.Dz(dir);
                if (nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ) continue;
                var nc = nz * SizeX + nx;
                int nn = Count[nc];
                var sn = nc * MS + nn - 1;
                if (nn == 0 || Ceil[sn] < LiquidMath.Sky * 0.5f) continue;
                var dn = Depth[sn];
                if (LiquidMath.OneSheet(Floor[s], d, Floor[sn], dn, LiquidTuning.JoinDrop))
                {
                    if (dn > LiquidField.WetDepth) steep = math.max(steep, math.abs(Floor[sn] + dn - eta));
                    continue;
                }

                if (Floor[sn] >= Floor[s]) continue;
                var reach = LiquidSheetJob.Reach(Target[s][dir] == sn ? Flux[s][dir] : 0f);
                over = ledge ? math.max(over, reach) : reach;
                ledge = true;
            }

            // (Water going over as a fall is a sheet however shallow it runs at the lip.)
            if (ledge) return over;
            var level = 1f - math.smoothstep(LiquidTuning.SheetSlope, LiquidTuning.SheetSlope * 2f, steep / VoxelSize);
            var deep = math.smoothstep(LiquidTuning.DeepSheet * 0.5f, LiquidTuning.DeepSheet, d);
            return standing * math.max(level, deep);
        }
    }

    /// <summary>
    /// The open-sky water's motion and shape per column, for shading per pixel. The water shader reads both maps through
    /// a cubic B-spline (C², so nothing it shades from has a kink along a column line, a triangle edge or a chunk border —
    /// flow and normals that were per-vertex attributes showed all three):
    /// <para><b>Flow</b>: xy = velocity (m/s), z = white water 0..1, each × w; w = how much water the column has to speak
    /// for (0 dry … 1 from a 4 mm film).</para>
    /// <para><b>Shape</b>: xy = slope of the surface (∂height/∂x, ∂height/∂z), z = depth (m), each × w.</para>
    /// <para><b>Kind</b>: w in the channel of the column's liquid (index 0..3 of the world's liquids).</para>
    /// The shader divides the filtered values by the filtered w (a normalised convolution): dry and roofed columns add
    /// nothing, so a bank never drags the flow beside it toward zero and nothing is blended across unrelated bodies.
    /// Slopes are taken only between columns whose ground is continuous (<see cref="LiquidTuning.JoinDrop"/>): at a ledge
    /// the surface ends, it does not tilt.
    /// </summary>
    [BurstCompile]
    public struct LiquidWaterMapsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth;
        [ReadOnly] public NativeArray<float2> Vel;
        /// <summary>White water per column (<see cref="LiquidFoamJob"/>).</summary>
        [ReadOnly] public NativeArray<float> Foam;
        [ReadOnly] public NativeArray<byte> Type;
        [WriteOnly] public NativeArray<half4> Flow, Shape, Kind;
        /// <summary>Per type (index = type − 1): its channel of the kind map (<see cref="LiquidField.SetKindSlot"/>).</summary>
        [ReadOnly] public NativeArray<byte> Slots;
        public int SizeX, SizeZ;
        public float VoxelSize;
        public byte Water, Rain;

        /// <summary>Liquids the kind map tells apart: the first four of the world's list (rainwater counts as water).</summary>
        public const int Kinds = 4;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int c)
        {
            if (!Sky(c, out var s, out var d))
            {
                Flow[c] = default;
                Shape[c] = default;
                Kind[c] = default;
                return;
            }

            var x = c % SizeX;
            var z = c / SizeX;
            var w = math.saturate(d / LiquidTuning.FullFilm);
            var v = Vel[s];
            var foam = Foam[c];
            var sx = Slope(x - 1, z, x + 1, z, Floor[s], d);
            var sz = Slope(x, z - 1, x, z + 1, Floor[s], d);
            Flow[c] = new half4((half)(v.x * w), (half)(v.y * w), (half)(foam * w), (half)w);
            Shape[c] = new half4((half)(sx * w), (half)(sz * w), (half)(d * w), half.zero);
            // Which liquid: w in its own channel. Filtered like the rest, the border between two liquids standing side by
            // side is where their shares are equal — a smooth line, not the mesh's triangles.
            var type = Type[s];
            if (type == Rain && Rain != 0 && Water != 0) type = Water;
            var kind = float4.zero;
            kind[type > 0 ? Slots[type - 1] : 0] = w;
            Kind[c] = (half4)kind;
        }

        /// <summary>The column's span open to the sky, if it holds liquid.</summary>
        private bool Sky(int c, out int s, out float depth)
        {
            int n = Count[c];
            s = c * MS + n - 1;
            depth = 0f;
            if (n == 0 || Ceil[s] < LiquidMath.Sky * 0.5f) return false;
            depth = Depth[s];
            return depth > LiquidField.WetDepth;
        }

        /// <summary>Surface slope along one axis from the neighbours on either side that belong to the same sheet.</summary>
        private float Slope(int xa, int za, int xb, int zb, float floor, float depth)
        {
            var eta = floor + depth;
            var hasA = Joined(xa, za, floor, depth, out var a);
            var hasB = Joined(xb, zb, floor, depth, out var b);
            float slope;
            if (hasA && hasB) slope = (b - a) / (2f * VoxelSize);
            else if (hasB) slope = (b - eta) / VoxelSize;
            else if (hasA) slope = (eta - a) / VoxelSize;
            else return 0f;
            return math.clamp(slope, -1.5f, 1.5f);
        }

        private bool Joined(int x, int z, float floor, float depth, out float eta)
        {
            eta = 0f;
            if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return false;
            if (!Sky(z * SizeX + x, out var s, out var d) || !LiquidMath.OneSheet(floor, depth, Floor[s], d, LiquidTuning.JoinDrop)) return false;
            eta = Floor[s] + d;
            return true;
        }
    }

    /// <summary>Lists the columns of the active tiles that have open space (tile by tile, row by row): what a tick works on.</summary>
    [BurstCompile]
    public struct LiquidActiveListJob : IJob
    {
        [ReadOnly] public NativeArray<byte> TileActive, Count;
        public NativeList<int> Active;
        public int SizeX, SizeZ, TilesX, TileSize;

        public void Execute()
        {
            Active.Clear();
            for (var t = 0; t < TileActive.Length; t++)
            {
                if (TileActive[t] == 0) continue;
                int tx = t % TilesX, tz = t / TilesX;
                int x1 = math.min(SizeX, (tx + 1) * TileSize), z1 = math.min(SizeZ, (tz + 1) * TileSize);
                for (var z = tz * TileSize; z < z1; z++)
                for (var x = tx * TileSize; x < x1; x++)
                {
                    var c = z * SizeX + x;
                    if (Count[c] > 0) Active.Add(c);
                }
            }
        }
    }

    /// <summary>
    /// After a tick, per active tile: how much its surface changed (kept as the largest since it was last reported), how
    /// fast its water runs, the sum of its columns' changes, and the height range its liquid spans (what a report of the
    /// tile re-meshes) — and the per-column records are cleared for the next tick.
    /// </summary>
    [BurstCompile]
    public struct LiquidTileStatsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> TileActive, Count;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth;
        [NativeDisableParallelForRestriction] public NativeArray<float> Activity, Speed;
        public NativeArray<float> TileChange, TileSpeed, TileMoved, TileLo, TileHi;
        public int SizeX, SizeZ, TilesX;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int t)
        {
            TileSpeed[t] = 0f;
            TileMoved[t] = 0f;
            if (TileActive[t] == 0) return;
            int tx = t % TilesX, tz = t / TilesX;
            int x1 = math.min(SizeX, (tx + 1) * LiquidField.TileSize), z1 = math.min(SizeZ, (tz + 1) * LiquidField.TileSize);
            float change = TileChange[t], speed = 0f, moved = 0f, lo = float.MaxValue, hi = float.MinValue;
            for (var z = tz * LiquidField.TileSize; z < z1; z++)
            for (var x = tx * LiquidField.TileSize; x < x1; x++)
            {
                var c = z * SizeX + x;
                int n = Count[c];
                if (n == 0) continue;
                var a = Activity[c];
                var v = Speed[c];
                if (a > 0f || v > 0f)
                {
                    moved += a;
                    change = math.max(change, a);
                    speed = math.max(speed, v);
                    Activity[c] = 0f;
                    Speed[c] = 0f;
                }

                for (var k = 0; k < n; k++)
                {
                    var s = c * MS + k;
                    var d = Depth[s];
                    if (d <= 0f) continue;
                    lo = math.min(lo, Floor[s]);
                    hi = math.max(hi, LiquidMath.Surface(Floor[s], Ceil[s], d));
                }
            }

            TileChange[t] = change;
            TileSpeed[t] = speed;
            TileMoved[t] = moved;
            TileLo[t] = lo;
            TileHi[t] = hi;
        }
    }

    /// <summary>
    /// White water. Three things make it — water churning where it runs fast and deep, riffles on a fast shallow run,
    /// and water landing from a ledge in the water below — and the flow carries it on while it fades
    /// (<see cref="LiquidTuning.FoamLife"/>): a fall leaves a tail of foam down the stream, not a white square at its foot.
    /// <para><b>Next</b>: foam 0..1 of each column's water open to the sky (the shader map). <b>Impact</b> / <b>ImpactY</b>:
    /// how hard water lands in the column, in whichever span, and the height of the surface it lands on (spray is thrown
    /// from there).</para>
    /// </summary>
    [BurstCompile]
    public struct LiquidFoamJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth, Prev;
        [ReadOnly] public NativeArray<float2> Vel;
        [ReadOnly] public NativeArray<float4> Flux;
        [ReadOnly] public NativeArray<int4> Target;
        [WriteOnly] public NativeArray<float> Next, Impact, ImpactY;
        public int SizeX, SizeZ;
        public float VoxelSize, Dt;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int c)
        {
            int n = Count[c];
            var x = c % SizeX;
            var z = c / SizeX;
            float impact = 0f, impactY = 0f, skyImpact = 0f;
            for (var k = 0; k < n; k++)
            {
                var s = c * MS + k;
                var d = Depth[s];
                if (d <= LiquidField.WetDepth) continue;
                var surface = LiquidMath.Surface(Floor[s], Ceil[s], d);
                var hit = 0f;
                for (var dir = 0; dir < 4; dir++)
                {
                    int nx = x + LiquidMath.Dx(dir), nz = z + LiquidMath.Dz(dir);
                    if (nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ) continue;
                    var cn = nz * SizeX + nx;
                    var back = dir ^ 1;
                    for (var j = 0; j < Count[cn]; j++)
                    {
                        var sn = cn * MS + j;
                        if (Target[sn][back] != s) continue;
                        var q = Flux[sn][back];
                        if (q < LiquidTuning.MinFall) continue;
                        // A fall is what the mesher draws as one: over a ledge — not down a slope the sheet stays joined on,
                        // nor across a step that lies under one surface.
                        if (LiquidMath.OneSheet(Floor[sn], Depth[sn], Floor[s], d, LiquidTuning.JoinDrop)) continue;
                        var drop = LiquidMath.Surface(Floor[sn], Ceil[sn], Depth[sn]) - surface;
                        hit += math.saturate(q / LiquidTuning.FullFall) * math.saturate(drop / LiquidTuning.FullDrop);
                    }
                }

                hit = math.saturate(hit);
                if (hit > impact)
                {
                    impact = hit;
                    impactY = surface;
                }

                if (k == n - 1 && Ceil[s] > LiquidMath.Sky * 0.5f) skyImpact = hit;
            }

            Impact[c] = impact;
            ImpactY[c] = impactY;

            var top = c * MS + n - 1;
            if (n == 0 || Ceil[top] < LiquidMath.Sky * 0.5f || Depth[top] <= LiquidField.WetDepth)
            {
                Next[c] = 0f;
                return;
            }

            var v = Vel[top];
            var made = math.max(skyImpact, math.max(LiquidMath.WhiteWater(v, Depth[top]), LiquidMath.Riffle(v, Depth[top])));
            // What the flow brings here: the foam that was upstream a moment ago, a little older.
            var from = new float2(x, z) - v * (Dt / VoxelSize);
            var carried = Sample(from) * math.exp(-Dt / LiquidTuning.FoamLife);
            if (carried < 0.01f) carried = 0f;
            Next[c] = math.max(made, carried);
        }

        private float Sample(float2 p)
        {
            p = math.clamp(p, 0f, new float2(SizeX - 1, SizeZ - 1));
            var i = (int2)math.floor(p);
            var f = p - i;
            int x1 = math.min(i.x + 1, SizeX - 1), z1 = math.min(i.y + 1, SizeZ - 1);
            return math.lerp(math.lerp(Prev[i.y * SizeX + i.x], Prev[i.y * SizeX + x1], f.x),
                math.lerp(Prev[z1 * SizeX + i.x], Prev[z1 * SizeX + x1], f.x), f.y);
        }
    }

    /// <summary>Lists the columns water is falling into, and tells whether any foam is left anywhere.</summary>
    [BurstCompile]
    public struct LiquidFallListJob : IJob
    {
        [ReadOnly] public NativeArray<float> Impact, Foam;
        public NativeList<int> Falls;
        /// <summary>[0] = 1 when some column still has foam.</summary>
        public NativeArray<int> AnyFoam;

        public void Execute()
        {
            Falls.Clear();
            var any = 0;
            for (var c = 0; c < Impact.Length; c++)
            {
                if (Impact[c] > 0.05f) Falls.Add(c);
                if (Foam[c] > 0f) any = 1;
            }

            AnyFoam[0] = any;
        }
    }

    /// <summary>Eases a shader map toward its target (flow that jumps from tick to tick would make the waves it carries jitter).</summary>
    [BurstCompile]
    public struct LiquidMapEaseJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<half4> Target;
        public NativeArray<half4> Shown;
        public float K;

        public void Execute(int i)
        {
            float4 shown = Shown[i], target = Target[i];
            // Small steps are eased (rain, a sheet creeping); a wave or a splash is followed nearly at once, or the light on it
            // lags behind its shape.
            var far = math.saturate(math.cmax(math.abs(target - shown)) * 2f - 0.3f);
            Shown[i] = (half4)math.lerp(shown, target, math.lerp(K, math.min(1f, K * 5f), far));
        }
    }

    /// <summary>
    /// Eases the map the shaders see toward the simulated one (wetness, film and muddiness over ~0.6 s): rain and soaking change thin
    /// water in small steps several times a second, and a threshold over a jumping field makes a puddle's edge flicker.
    /// The surface height follows at once (it only tells which body a fragment belongs to). Sets Moving[0] while anything
    /// is still easing.
    /// </summary>
    [BurstCompile]
    public struct LiquidSkySmoothJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<half4> Target;
        public NativeArray<half4> Shown;
        [NativeDisableParallelForRestriction] public NativeArray<int> Moving;
        public float K;

        public void Execute(int i)
        {
            var t = (float4)Target[i];
            var s = (float4)Shown[i];
            var x = math.lerp(s.x, t.x, K);
            var z = math.lerp(s.z, t.z, K);
            var w = math.lerp(s.w, t.w, K);
            if (math.abs(t.x - x) < 0.004f) x = t.x;
            if (math.abs(t.z - z) < 0.004f) z = t.z;
            if (math.abs(t.w - w) < 0.004f) w = t.w;
            if (x != t.x || z != t.z || w != t.w) Moving[0] = 1;
            Shown[i] = new half4((half)x, (half)t.y, (half)z, (half)w);
        }
    }

    /// <summary>
    /// A column whose ground changed: its spans and their liquid are set aside, and the column is left empty for the
    /// ground to say where its gaps are now (<see cref="ILiquidGround.BuildSpans"/>).
    /// </summary>
    [BurstCompile]
    public struct LiquidStashJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> Columns;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Count, Type, OldCount, OldType;
        [NativeDisableParallelForRestriction] public NativeArray<float> Floor, Ceil, Depth, Mud, OldFloor, OldCeil, OldDepth, OldMud;
        [NativeDisableParallelForRestriction] public NativeArray<float4> Flux;
        [NativeDisableParallelForRestriction] public NativeArray<int4> Target;
        [NativeDisableParallelForRestriction] public NativeArray<float2> Vel;
        /// <summary>Per listed column (index · MaxSpans + k): the flow it had (<see cref="LiquidMomentumJob"/> puts it back).</summary>
        [NativeDisableParallelForRestriction] public NativeArray<float4> OldFlux;
        [NativeDisableParallelForRestriction] public NativeArray<int4> OldTarget;
        [NativeDisableParallelForRestriction] public NativeArray<float2> OldVel;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int index)
        {
            var c = Columns[index];
            int n0 = Count[c];
            OldCount[c] = (byte)n0;
            for (var k = 0; k < MS; k++)
            {
                var s = c * MS + k;
                if (k < n0)
                {
                    OldFloor[s] = Floor[s]; OldCeil[s] = Ceil[s]; OldDepth[s] = Depth[s]; OldMud[s] = Mud[s]; OldType[s] = Type[s];
                }

                OldFlux[index * MS + k] = Flux[s];
                OldTarget[index * MS + k] = Target[s];
                OldVel[index * MS + k] = Vel[s];
                Depth[s] = 0f;
                Type[s] = 0;
                Mud[s] = 0f;
                Flux[s] = float4.zero;
                Target[s] = new int4(-1);
                Vel[s] = float2.zero;
            }

            Count[c] = 0;
        }
    }

    /// <summary>
    /// Carries a rebuilt column's old liquid into its new spans. Each takes the liquid that stood within its own
    /// height, as far as it has room — so a span split by new ground (a cave-in into a flooded gallery, soil sliding
    /// into a pool) keeps the liquid on either side of it. What the new ground displaced rises into the parts of the
    /// old gap that still have room; only liquid with nowhere to go is pressed in where most of it stood.
    /// </summary>
    [BurstCompile]
    public struct LiquidCarryJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> Columns;
        [ReadOnly] public NativeArray<byte> Count, OldCount, OldType;
        [ReadOnly] public NativeArray<float> Floor, Ceil, OldFloor, OldCeil, OldDepth, OldMud;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Type;
        [NativeDisableParallelForRestriction] public NativeArray<float> Depth, Mud;
        public byte Water, Rain;

        private const int MS = LiquidField.MaxSpans;

        public void Execute(int index)
        {
            var c = Columns[index];
            int n = Count[c];
            if (n == 0) return;
            int old = OldCount[c];
            for (var k = 0; k < old; k++)
            {
                var o = c * MS + k;
                var left = OldDepth[o];
                if (left <= 0f) continue;
                var lo = OldFloor[o];
                var top = OldCeil[o];
                var hi = lo + math.max(math.min(left, top - lo), 0.001f);
                var pick = -1;
                var bestOverlap = 0f;
                for (var j = 0; j < n && left > 0f; j++)
                {
                    var s = c * MS + j;
                    var t = Type[s];
                    if (t != 0 && !LiquidMath.Compatible(t, OldType[o], Water, Rain)) continue;
                    var overlap = math.min(hi, Ceil[s]) - math.max(lo, Floor[s]);
                    if (overlap <= 0f) continue;
                    if (overlap > bestOverlap)
                    {
                        bestOverlap = overlap;
                        pick = j;
                    }

                    var take = math.min(left, math.min(overlap, Ceil[s] - Floor[s] - Depth[s]));
                    if (take <= 0f) continue;
                    Give(s, take, OldMud[o], OldType[o]);
                    left -= take;
                }

                for (var j = 0; j < n && left > 0f; j++)
                {
                    var s = c * MS + j;
                    var t = Type[s];
                    if (t != 0 && !LiquidMath.Compatible(t, OldType[o], Water, Rain)) continue;
                    if (Ceil[s] <= lo || Floor[s] >= top) continue; // not a part of the old gap
                    var take = math.min(left, Ceil[s] - Floor[s] - Depth[s]);
                    if (take <= 0f) continue;
                    Give(s, take, OldMud[o], OldType[o]);
                    left -= take;
                }

                if (left <= 0f) continue;
                for (var j = 0; j < n && pick < 0; j++)
                {
                    if (Floor[c * MS + j] >= lo) pick = j;
                }

                if (pick < 0) pick = n - 1;
                Give(c * MS + pick, left, OldMud[o], OldType[o]);
            }
        }

        /// <summary>Adds liquid to a span, mixing its mud in.</summary>
        private void Give(int s, float depth, float mud, byte type)
        {
            var was = Depth[s];
            Mud[s] = was + depth > 0f ? (Mud[s] * was + mud * depth) / (was + depth) : mud;
            Depth[s] = was + depth;
            if (Type[s] == 0) Type[s] = type;
        }
    }

    /// <summary>
    /// Liquids that set (<see cref="LiquidTraits.CureSeconds"/>): every layer of such a liquid ages; one that has lain long
    /// enough leaves the field and is reported, for the host to make solid. Wakes the tiles it changed.
    /// </summary>
    [BurstCompile]
    public struct LiquidCureJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Floor;
        [ReadOnly] public NativeArray<LiquidTraitsData> Traits;
        [NativeDisableParallelForRestriction] public NativeArray<float> Depth, Mud, Age, Activity;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Type, Wake;
        public NativeList<LiquidCured>.ParallelWriter Cured;
        public int SizeX, TilesX, TileSize;
        public float Dt, VoxelSize;

        public void Execute(int c)
        {
            int n = Count[c];
            for (var k = 0; k < n; k++)
            {
                var s = c * LiquidField.MaxSpans + k;
                var d = Depth[s];
                var t = Type[s];
                if (d <= 0f || t == 0) continue; // a film too thin to flow sets too
                var cure = Traits[t - 1].CureSeconds;
                if (cure <= 0f) continue;
                var age = Age[s] + Dt;
                if (age < cure)
                {
                    Age[s] = age;
                    continue;
                }

                Cured.AddNoResize(new LiquidCured { Column = c, Floor = Floor[s], Volume = d * VoxelSize * VoxelSize, Type = t });
                Depth[s] = 0f;
                Mud[s] = 0f;
                Type[s] = 0;
                Age[s] = 0f;
                Activity[c] = math.max(Activity[c], d);
                var x = c % SizeX;
                var z = c / SizeX;
                Wake[z / TileSize * TilesX + x / TileSize] = 1;
            }
        }
    }
}
