using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Rill
{
    /// <summary>A lump of liquid in the air: thrown out of the field by a splash, on its way back into it. Grid-local metres.</summary>
    public struct LiquidDrop
    {
        public float3 Position, Velocity;
        /// <summary>m³ of liquid it carries.</summary>
        public float Volume, Mud;
        public byte Type;
        /// <summary>1 = it has come down (at <see cref="Position"/>, in <see cref="Span"/>).</summary>
        public byte Landed;
        public int Span;
    }

    /// <summary>A lump that has just been thrown or has just landed, for whoever draws it.</summary>
    public struct LiquidDropEvent
    {
        public float3 Position, Velocity;
        public float Volume;
        public byte Type;
        /// <summary>It came down into standing liquid (else: onto the ground).</summary>
        public bool IntoLiquid;
    }

    /// <summary>
    /// Flies the lumps on by one tick: a ballistic arc until it meets the liquid's surface, the ground, or a wall (it
    /// comes down in the column it was in). Nothing is lost: every lump lands.
    /// </summary>
    [BurstCompile]
    public struct LiquidDropJob : IJob
    {
        public NativeArray<LiquidDrop> Drops;
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth;
        public int SizeX, SizeZ, N;
        public float Dt, Cell;

        public void Execute()
        {
            for (var i = 0; i < N; i++)
            {
                var p = Drops[i];
                p.Velocity.y -= LiquidMath.G * Dt;
                var next = p.Position + p.Velocity * Dt;
                var s = SpanOf(next);
                if (s < 0)
                {
                    // A wall, a roof or the end of the field: it runs down here.
                    p.Velocity.x = p.Velocity.z = 0f;
                    p.Velocity.y = math.min(p.Velocity.y, 0f);
                    next = new float3(p.Position.x, p.Position.y + p.Velocity.y * Dt, p.Position.z);
                    s = SpanOf(next);
                    if (s < 0)
                    {
                        s = p.Span;
                        next.y = Floor[s];
                    }
                }

                p.Span = s;
                p.Position = next;
                if (p.Velocity.y <= 0f && next.y <= Floor[s] + Depth[s]) p.Landed = 1;
                Drops[i] = p;
            }
        }

        /// <summary>The gap a point is in — or, just under a floor (it fell through it this tick), the gap over that floor. −1: in the ground.</summary>
        private int SpanOf(float3 p)
        {
            int x = (int)math.round(p.x / Cell), z = (int)math.round(p.z / Cell);
            if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return -1;
            var c = z * SizeX + x;
            for (var k = 0; k < Count[c]; k++)
            {
                var s = c * LiquidField.MaxSpans + k;
                if (p.y >= Floor[s] - 0.3f && p.y <= Ceil[s]) return s;
            }

            return -1;
        }
    }

    /// <summary>
    /// The ground moved, the water goes on: a rebuilt column's flow is put back into its new spans. Each new span takes the
    /// pipes and the velocity of the old one it overlaps most, and pipes pointing at rebuilt columns — their own and their
    /// neighbours' — are pointed at the spans' new places. A gap that closed takes its flow with it.
    /// <para>(Every edit used to stop the water of the columns it touched. After a blast the ground settles and clods land for
    /// seconds, a few times a second in the same columns: the water could never pick up speed and crept into the crater like
    /// glue. 0.4.0)</para>
    /// </summary>
    [BurstCompile]
    public struct LiquidMomentumJob : IJob
    {
        [ReadOnly] public NativeArray<int> Columns;
        [ReadOnly] public NativeArray<byte> Count, OldCount;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth, OldFloor, OldCeil;
        /// <summary>Per listed column and old span: the pipes and velocity they had.</summary>
        [ReadOnly] public NativeArray<float4> OldFlux;
        [ReadOnly] public NativeArray<int4> OldTarget;
        [ReadOnly] public NativeArray<float2> OldVel;
        public NativeArray<float4> Flux;
        public NativeArray<int4> Target;
        public NativeArray<float2> Vel;
        public int SizeX, SizeZ;

        private const int MS = LiquidField.MaxSpans;

        public void Execute()
        {
            var place = new NativeHashMap<int, int>(Columns.Length, Allocator.Temp); // column → its index in the list
            for (var i = 0; i < Columns.Length; i++) place.TryAdd(Columns[i], i);
            var map = new NativeArray<int>(Columns.Length * MS, Allocator.Temp); // old span → new span (−1: gone)
            for (var i = 0; i < Columns.Length; i++)
            {
                var c = Columns[i];
                for (var k = 0; k < MS; k++)
                {
                    map[i * MS + k] = -1;
                    if (k >= OldCount[c]) continue;
                    var best = LiquidMath.MinWindow;
                    for (var j = 0; j < Count[c]; j++)
                    {
                        var s = c * MS + j;
                        var over = math.min(OldCeil[c * MS + k], Ceil[s]) - math.max(OldFloor[c * MS + k], Floor[s]);
                        if (over <= best) continue;
                        best = over;
                        map[i * MS + k] = s;
                    }
                }
            }

            for (var i = 0; i < Columns.Length; i++)
            {
                var c = Columns[i];
                for (var k = 0; k < OldCount[c]; k++)
                {
                    var s = map[i * MS + k];
                    if (s < 0 || Depth[s] <= LiquidField.WetDepth) continue;
                    var f = OldFlux[i * MS + k];
                    var t = OldTarget[i * MS + k];
                    Remap(ref f, ref t, new bool4(true), place, map);
                    Flux[s] = f;
                    Target[s] = t;
                    Vel[s] = OldVel[i * MS + k];
                }

                // The neighbours that were not rebuilt: their pipes into this column.
                int x = c % SizeX, z = c / SizeX;
                for (var d = 0; d < 4; d++)
                {
                    int nx = x + LiquidMath.Dx(d), nz = z + LiquidMath.Dz(d);
                    if (nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ) continue;
                    var nc = nz * SizeX + nx;
                    if (place.ContainsKey(nc)) continue;
                    var only = new bool4 { [d ^ 1] = true };
                    for (var k = 0; k < Count[nc]; k++)
                    {
                        var f = Flux[nc * MS + k];
                        var t = Target[nc * MS + k];
                        if (t[d ^ 1] < 0) continue;
                        Remap(ref f, ref t, only, place, map);
                        Flux[nc * MS + k] = f;
                        Target[nc * MS + k] = t;
                    }
                }
            }
        }

        private static void Remap(ref float4 f, ref int4 t, bool4 which, NativeHashMap<int, int> place, NativeArray<int> map)
        {
            for (var d = 0; d < 4; d++)
            {
                if (!which[d] || t[d] < 0 || !place.TryGetValue(t[d] / MS, out var i)) continue;
                t[d] = map[i * MS + t[d] % MS];
                if (t[d] < 0) f[d] = 0f;
            }
        }
    }
}
