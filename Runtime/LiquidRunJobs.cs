using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Rill
{
    /// <summary>
    /// A host's ground that can say how far a point is from its drawn surface: water on steep ground is then drawn as a film
    /// on that very surface (<see cref="LiquidRuns"/>).
    /// </summary>
    public interface ILiquidShape
    {
        /// <summary>For each point (grid-local metres) the distance to the ground's drawn surface: + in the air, − in the ground. Far from it only the sign matters.</summary>
        void Distance(NativeArray<float3> points, NativeArray<float> distance, int count);
    }

    /// <summary>Where water goes over from a calm sheet into a run down steep ground: one column's worth of a lip.</summary>
    public struct RunSource
    {
        public float3 At;
        public float2 Dir;
        /// <summary>m³/s; how fast it comes to the lip (m/s); the share of rainwater in it.</summary>
        public float Flow, Speed, Mud;
        public int Column;
        internal float Rank;
    }

    /// <summary>What is remembered of a lip from frame to frame: its flow, eased.</summary>
    internal struct RunLip
    {
        public float2 Dir; // × flow
        public float Flow, Speed, Mud;
        public float3 At;
        public byte Shown;
    }

    /// <summary>One point of a lane of water on its way down.</summary>
    public struct RunPoint
    {
        public float3 P;
        /// <summary>Where on the lip this water came from (x, z).</summary>
        public float2 Lip;
        public float Along, Speed, Flow, Air, Mud;
        /// <summary>1: it runs along x, its threads lie side by side along z; 0: the other way.</summary>
        public float AlongX;
        /// <summary>1: it has left the ground altogether, further than a film clings.</summary>
        public float Free;
    }

    /// <summary>The distance to the ground in bricks of 8³ points, 10 cm apart, kept only where water runs.</summary>
    internal struct RunShape
    {
        public const int Side = 8, Span = Side - 1, Volume = Side * Side * Side;
        public const float Step = 0.1f, Size = Span * Step;

        [ReadOnly] public NativeParallelHashMap<int3, int> Bricks;
        [ReadOnly] public NativeArray<float> Distance;

        private int3 _key;
        private int _slot;
        private bool _known;

        public static int3 KeyAt(float3 p) => (int3)math.floor(p / Size);

        /// <summary>Points to the brick a point is in; false: the ground there isn't known yet.</summary>
        public bool Enter(float3 p)
        {
            var key = KeyAt(p);
            if (_known && math.all(key == _key)) return true;
            if (!Bricks.TryGetValue(key, out var slot)) return false;
            _key = key;
            _slot = slot;
            _known = true;
            return true;
        }

        /// <summary>The distance at a point, from its own brick or, where that isn't known, the edge of the last one.</summary>
        public float At(float3 p)
        {
            Enter(p);
            var g = math.clamp(p / Step - (float3)(_key * Span), 0f, Span - 0.001f);
            var i = (int3)g;
            var f = g - i;
            var a = _slot * Volume + (i.y * Side + i.z) * Side + i.x;
            const int z = Side, y = Side * Side;
            var lo = math.lerp(math.lerp(Distance[a], Distance[a + 1], f.x), math.lerp(Distance[a + z], Distance[a + z + 1], f.x), f.z);
            var hi = math.lerp(math.lerp(Distance[a + y], Distance[a + y + 1], f.x), math.lerp(Distance[a + y + z], Distance[a + y + z + 1], f.x), f.z);
            return math.lerp(lo, hi, f.y);
        }

        public float3 Normal(float3 p)
        {
            const float e = Step * 0.95f;
            return math.normalizesafe(new float3(At(p + new float3(e, 0, 0)) - At(p - new float3(e, 0, 0)),
                At(p + new float3(0, e, 0)) - At(p - new float3(0, e, 0)), At(p + new float3(0, 0, e)) - At(p - new float3(0, 0, e))), new float3(0, 1, 0));
        }
    }

    /// <summary>
    /// Finds the lips: columns whose water drops steeply to a neighbour, and how much more leaves each than comes to it that
    /// way. Eased in time, and a trickle fades in and out by its flow — one that was cut off at a threshold blinked.
    /// </summary>
    [BurstCompile]
    internal struct RunSourcesJob : IJob
    {
        [ReadOnly] public NativeArray<byte> Count, Type;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth, Mud;
        [ReadOnly] public NativeArray<float4> Flux;
        [ReadOnly] public NativeArray<int4> Target;
        public NativeArray<float> Surface; // per column: the open water's height; −1e6 dry
        public NativeArray<byte> Run;      // per column: 1 = its water drops steeply away
        public NativeHashMap<int, RunLip> Lips;
        public NativeList<RunSource> Sources;
        public byte Water, Rain;
        public int SizeX, SizeZ, Most;
        public float Cell, Dt, Within;
        public float3 Eye;
        public bool Snap;

        private bool Wet(int s) => Depth[s] >= LiquidField.WetDepth && Ceil[s] > LiquidMath.Sky * 0.5f && (Type[s] == Water || Type[s] == Rain);

        public void Execute()
        {
            const int ms = LiquidField.MaxSpans;
            for (var i = 0; i < Surface.Length; i++) { Surface[i] = -1e6f; Run[i] = 0; }
            var steep = LiquidTuning.RunSlope * Cell;
            var net = new NativeHashMap<int, float3>(256, Allocator.Temp);
            // (A sleeping pond at a fall's foot counts too: every column round the eye is looked at, not only those awake.)
            var lo = math.clamp((int2)math.floor((Eye.xz - Within - 10f) / Cell), 0, new int2(SizeX, SizeZ));
            var hi = math.clamp((int2)math.ceil((Eye.xz + Within + 10f) / Cell), 0, new int2(SizeX, SizeZ));
            for (var cz = lo.y; cz < hi.y; cz++)
            for (var cx = lo.x; cx < hi.x; cx++)
            {
                var c = cz * SizeX + cx;
                if (Count[c] == 0) continue;
                var s = c * ms + Count[c] - 1;
                if (!Wet(s)) continue;
                var eta = Floor[s] + Depth[s];
                Surface[c] = eta;
                if (math.distancesq(new float2(c % SizeX, c / SizeX) * Cell, Eye.xz) > Within * Within) continue;
                for (var d = 0; d < 4; d++)
                {
                    var t = Target[s][d];
                    var q = Flux[s][d];
                    if (t < 0 || q < 0.0002f || eta - Floor[t] - Depth[t] < steep) continue;
                    Run[c] = 1;
                    net.TryGetValue(c, out var a);
                    net[c] = a + new float3(LiquidMath.Dx(d), LiquidMath.Dz(d), 1f) * q;
                    net.TryGetValue(t / ms, out var b);
                    net[t / ms] = b - new float3(0f, 0f, q);
                }
            }

            var known = Lips.GetKeyArray(Allocator.Temp);
            for (var i = 0; i < known.Length; i++) if (!net.ContainsKey(known[i])) net[known[i]] = 0f;
            var ease = Snap ? 1f : 1f - math.exp(-Dt * LiquidTuning.RunEase);
            Sources.Clear();
            var all = net.GetKeyArray(Allocator.Temp);
            all.Sort(); // (the same water, the same order: nothing hangs on how a hash map is walked)
            for (var i = 0; i < all.Length; i++)
            {
                var c = all[i];
                var n = net[c];
                var fresh = Run[c] != 0 ? math.max(n.z, 0f) : 0f;
                var was = Lips.TryGetValue(c, out var lip);
                if (!was && fresh < 0.0002f) continue;
                lip.Flow = math.lerp(lip.Flow, fresh, ease);
                lip.Dir = math.lerp(lip.Dir, math.normalizesafe(n.xy) * fresh, ease);
                if (lip.Flow < 0.0001f && fresh < 0.0002f) { Lips.Remove(c); continue; }
                var dir = math.normalizesafe(lip.Dir);
                if (Surface[c] > -1e5f)
                {
                    var s = c * ms + Count[c] - 1;
                    var at = new float3(c % SizeX * Cell, Surface[c] - math.min(Depth[s] * 0.4f, 0.06f), c / SizeX * Cell) - new float3(dir.x, 0f, dir.y) * 0.12f;
                    var speed = math.clamp(lip.Flow / (Cell * math.max(Depth[s], 0.02f)), 0.35f, 2.5f);
                    lip.At = was ? math.lerp(lip.At, at, ease) : at;
                    lip.Speed = was ? math.lerp(lip.Speed, speed, ease) : speed;
                    lip.Mud = was ? math.lerp(lip.Mud, Type[s] == Rain ? 1f : Mud[s], ease) : Type[s] == Rain ? 1f : Mud[s];
                }

                var flow = lip.Flow * math.smoothstep(LiquidTuning.RunTrickle * 0.4f, LiquidTuning.RunTrickle * 1.6f, lip.Flow);
                if (flow > 0f && math.any(dir != 0f))
                    Sources.Add(new RunSource
                    {
                        At = lip.At, Dir = dir, Flow = flow, Speed = lip.Speed, Mud = lip.Mud, Column = c,
                        Rank = -flow * (lip.Shown != 0 ? 2f : 1f) / (6f + math.distance(lip.At, Eye)),
                    });
                lip.Shown = 0;
                Lips[c] = lip;
            }

            // In a cloudburst every bank runs: the ones that matter most to the eye are drawn this way.
            if (Sources.Length > Most)
            {
                Sources.Sort(new ByRank());
                Sources.Resize(Most, NativeArrayOptions.UninitializedMemory);
                Sources.Sort(new ByColumn());
            }

            for (var i = 0; i < Sources.Length; i++)
            {
                var lip = Lips[Sources[i].Column];
                lip.Shown = 1;
                Lips[Sources[i].Column] = lip;
            }
        }

        private struct ByRank : System.Collections.Generic.IComparer<RunSource>
        {
            public int Compare(RunSource a, RunSource b) => a.Rank.CompareTo(b.Rank);
        }

        private struct ByColumn : System.Collections.Generic.IComparer<RunSource>
        {
            public int Compare(RunSource a, RunSource b) => a.Column.CompareTo(b.Column);
        }
    }

    /// <summary>
    /// The way the water of one lip takes down the ground, in lanes: most of it leaves through the lip's low places, each lane
    /// begins at its own spot, slides, gathers in the hollows and clings to the wall.
    /// </summary>
    [BurstCompile]
    internal struct RunTraceJob : IJobParallelFor
    {
        public const int Lanes = 12, Most = 160;
        public const float Dt = 1f / 120f, Every = 0.1f, Cling = 0.5f;

        [ReadOnly] public NativeArray<RunSource> Sources;
        [ReadOnly] public NativeArray<float> Surface;
        [ReadOnly] public NativeArray<byte> Run;
        public RunShape Shape;
        [NativeDisableParallelForRestriction] public NativeArray<RunPoint> Points;
        [NativeDisableParallelForRestriction] public NativeArray<int> Length;
        public NativeParallelHashSet<int3>.ParallelWriter Missing;
        public int SizeX, SizeZ;
        public float Cell;

        private static float Hash(int a, int b)
        {
            var h = math.hash(new int2(a, b));
            return (h & 0xffffff) / (float)0x1000000;
        }

        public void Execute(int i)
        {
            var s = Sources[i];
            var side = new float2(-s.Dir.y, s.Dir.x);
            var alongX = math.smoothstep(0.4f, 0.6f, math.abs(s.Dir.x) / (math.abs(s.Dir.x) + math.abs(s.Dir.y)));
            var share = new FixedList64Bytes<float>();
            Shares(s, side, ref share);
            for (var k = 0; k < Lanes; k++)
            {
                var lip = s.At.xz + side * (((k + 0.5f) / Lanes - 0.5f) * Cell);
                var back = s.Dir * (0.3f * Hash(s.Column + 11, k));
                Lane(i * Lanes + k, new float3(lip.x - back.x, s.At.y, lip.y - back.y), lip, s, share[k], 0.2f + 0.6f * Hash(s.Column + 23, k), alongX);
            }
        }

        /// <summary>How the lip's water is shared out among its lanes: the low places take most of it.</summary>
        private void Shares(RunSource s, float2 side, ref FixedList64Bytes<float> share)
        {
            var low = float.MaxValue;
            for (var j = 0; j < Lanes; j++)
            {
                var xz = s.At.xz + side * (((j + 0.5f) / Lanes - 0.5f) * Cell) + s.Dir * 0.15f;
                var p = new float3(xz.x, s.At.y + 0.25f, xz.y);
                for (var k = 0; k < 24; k++)
                {
                    if (!Shape.Enter(p)) { Missing.Add(RunShape.KeyAt(p)); break; }
                    var d = Shape.At(p);
                    if (d < 0.004f) break;
                    p.y -= math.max(d * 0.7f, 0.004f);
                }

                share.Add(p.y);
                low = math.min(low, p.y);
            }

            var all = 0f;
            for (var j = 0; j < Lanes; j++)
            {
                share[j] = math.exp(-math.min(share[j] - low, 0.2f) / 0.04f) * (0.3f + 1.4f * Hash(s.Column, j) * Hash(s.Column + 5, j));
                all += share[j];
            }

            for (var j = 0; j < Lanes; j++) share[j] /= all;
        }

        private void Lane(int lane, float3 p, float2 lip, RunSource s, float share, float grow, float alongX)
        {
            var v = new float3(s.Dir.x, 0f, s.Dir.y) * s.Speed;
            float t = 0f, len = 0f, since = 1f, air = 0f;
            int n = 0, first = lane * Most;
            for (var step = 0; step < 1200 && n < Most; step++)
            {
                if (!Shape.Enter(p)) { Missing.Add(RunShape.KeyAt(p)); break; }
                var d = Shape.At(p);
                var nor = Shape.Normal(p);
                v.y -= LiquidMath.G * Dt;
                var hold = math.saturate((nor.y + 0.7f) * 2.5f); // nothing hangs from the underside of an edge
                if (d < 0.05f)
                {
                    var into = math.dot(v, nor);
                    v -= nor * into * (into < 0f ? 1f : 0.12f * hold);
                    v -= v * math.min(math.length(v) * 0.9f * Dt, 0.5f); // the bed holds it back
                    if (d < 0.015f) p += nor * (0.015f - d) * 0.75f;
                }
                else if (d < Cling)
                {
                    v -= nor * math.max(math.dot(v, nor), 0f) * 0.44f * hold; // a film clings to the wall it runs down
                    p -= nor * (d - 0.03f) * 0.15f * hold;
                }

                air = math.lerp(air, math.saturate((d - 0.05f) * 8f), 0.1f);
                if (since >= Every)
                {
                    Points[first + n++] = new RunPoint
                    {
                        P = p, Lip = lip, Along = len, Speed = math.length(v), Air = air, Free = d >= Cling ? 1f : 0f, Mud = s.Mud, AlongX = alongX,
                        Flow = s.Flow * share * math.smoothstep(0f, grow, len),
                    };
                    since = 0f;
                }

                var ds = math.length(v) * Dt;
                p += v * Dt;
                t += Dt;
                len += ds;
                since += ds;
                if (t > 1.5f && math.lengthsq(v) < 0.0025f) break;
                var c = (int2)math.round(p.xz / Cell);
                if (c.x < 0 || c.y < 0 || c.x >= SizeX || c.y >= SizeZ) break;
                var column = c.y * SizeX + c.x;
                if (Run[column] == 0 && len > 0.45f && p.y < Surface[column] - 0.03f) break; // into calm water
            }

            Length[lane] = n;
        }
    }

    /// <summary>
    /// The lanes laid into the maps the shader reads: bricks of the space round them, in an atlas, and the table that finds
    /// them by place (one run of bricks, bottom up, per square of the ground plan).
    /// </summary>
    [BurstCompile]
    internal struct RunMapJob : IJob
    {
        public const int AcrossSlots = 16, LayerSlots = AcrossSlots * AcrossSlots, MostSlots = LayerSlots * 8;
        private const float Reach = 0.16f;

        [ReadOnly] public NativeArray<RunPoint> Points;
        [ReadOnly] public NativeArray<int> Length;
        public RunShape Shape;
        public NativeArray<half4> Lip, Look;   // the atlas: (from its lip x, z, metres along, amount), (speed, along x, mud — all × amount; distance to the ground)
        public NativeArray<half4> Table;       // per square: lowest brick, how many, the first one's slot
        [ReadOnly] public NativeArray<RunSource> Sources;
        public NativeHashSet<int> Covered;     // the columns the lanes pass
        public NativeHashSet<int> Flying;      // those where they leave the ground: the curtains stay there
        public NativeHashSet<int3> Used;       // the bricks they touch
        public NativeParallelHashSet<int3> Missing;
        public NativeList<float3x2> Boxes;     // what is drawn: one box a square
        public NativeReference<int> Slots;
        public int TableX, TableZ, SizeX, Columns;
        public float3 Eye;
        public float Cell;

        private static int FloorDiv(int a) => (int)math.floor(a / (float)RunShape.Span);

        public void Execute()
        {
            Covered.Clear();
            Flying.Clear();
            Used.Clear();
            Boxes.Clear();
            for (var i = 0; i < Table.Length; i++) Table[i] = default;
            var range = new NativeHashMap<int, int2>(128, Allocator.Temp);
            var order = new NativeList<int>(128, Allocator.Temp);
            for (var l = 0; l < Length.Length; l++)
            for (int k = 0, flown = 0; k < Length[l]; k++)
            {
                var p = Points[l * RunTraceJob.Most + k].P;
                var column = (int)math.round(p.z / Cell) * SizeX + (int)math.round(p.x / Cell);
                if (column >= 0 && column < Columns) Covered.Add(column);
                else continue;
                flown = Points[l * RunTraceJob.Most + k].Free > 0.5f ? flown + 1 : 0;
                if (flown * RunTraceJob.Every >= 0.5f)
                {
                    Flying.Add(column);
                    if (k < 12) Flying.Add(Sources[l / RunTraceJob.Lanes].Column); // (it leapt right off its lip)
                }

                int3 lo = RunShape.KeyAt(p - Reach), hi = RunShape.KeyAt(p + Reach);
                for (var z = math.max(lo.z, 0); z <= math.min(hi.z, TableZ - 1); z++)
                for (var x = math.max(lo.x, 0); x <= math.min(hi.x, TableX - 1); x++)
                {
                    var key = z * TableX + x;
                    if (!range.TryGetValue(key, out var r)) { r = new int2(lo.y, hi.y); order.Add(key); }
                    range[key] = new int2(math.min(r.x, lo.y), math.max(r.y, hi.y));
                }
            }

            order.Sort(new Nearest { Eye = (int2)math.floor(Eye.xz / RunShape.Size), TableX = TableX }); // (if there is no room for all, the far ones go without)
            var slots = 0;
            for (var i = 0; i < order.Length; i++)
            {
                var r = range[order[i]];
                var n = r.y - r.x + 1;
                if (slots + n > MostSlots) continue;
                Table[order[i]] = new half4((half)r.x, (half)n, (half)slots, (half)1f);
                slots += n;
                var at = new float3(order[i] % TableX, r.x, order[i] / TableX) * RunShape.Size;
                Spread(order[i], r);
                Boxes.Add(new float3x2(at, at + new float3(1f, n, 1f) * RunShape.Size));
            }

            Slots.Value = slots;
            var layers = (slots + LayerSlots - 1) / LayerSlots * LayerSlots * RunShape.Volume;
            for (var i = 0; i < layers; i++) { Lip[i] = default; Look[i] = default; }
            for (var l = 0; l < Length.Length; l++)
            for (var k = 0; k < Length[l]; k++) Lay(Points[l * RunTraceJob.Most + k]);
            for (var i = 0; i < order.Length; i++)
            {
                var t = Table[order[i]];
                for (var n = 0; n < (int)t.y; n++) Pack((int)t.z + n, new int3(order[i] % TableX, (int)t.x + n, order[i] / TableX));
            }
        }

        /// <summary>The table's second half: where water may be within two bricks — what is drawn at all goes by it.</summary>
        private void Spread(int key, int2 r)
        {
            const int by = 2;
            int x = key % TableX, z = key / TableX;
            for (var dz = math.max(z - by, 0); dz <= math.min(z + by, TableZ - 1); dz++)
            for (var dx = math.max(x - by, 0); dx <= math.min(x + by, TableX - 1); dx++)
            {
                var i = (TableZ + dz) * TableX + dx;
                float lo = r.x - by, hi = r.y + by + 1f;
                if (Table[i].y > 0f)
                {
                    lo = math.min(lo, Table[i].x);
                    hi = math.max(hi, (float)Table[i].x + Table[i].y);
                }

                Table[i] = new half4((half)lo, (half)(hi - lo), half.zero, half.zero);
            }
        }

        private struct Nearest : System.Collections.Generic.IComparer<int>
        {
            public int2 Eye;
            public int TableX;

            private int Off(int key)
            {
                var d = new int2(key % TableX, key / TableX) - Eye;
                return d.x * d.x + d.y * d.y;
            }

            public int Compare(int a, int b)
            {
                int x = Off(a), y = Off(b);
                return x != y ? x.CompareTo(y) : a.CompareTo(b);
            }
        }

        private void Lay(RunPoint q)
        {
            var speed = math.max(q.Speed, 0.4f);
            var a = q.Flow / speed * (1f - q.Air) * RunTraceJob.Every / (Reach * Reach * 1.05f) * LiquidTuning.RunAmount; // (scaled, or half floats would step)
            if (a <= 0f) return;
            var lo = (int3)math.ceil((q.P - Reach) / RunShape.Step);
            var hi = (int3)math.floor((q.P + Reach) / RunShape.Step);
            for (var bz = FloorDiv(lo.z - 1); bz <= FloorDiv(hi.z); bz++)
            for (var bx = FloorDiv(lo.x - 1); bx <= FloorDiv(hi.x); bx++)
            {
                if (bx < 0 || bz < 0 || bx >= TableX || bz >= TableZ) continue;
                var t = Table[bz * TableX + bx];
                for (var by = math.max(FloorDiv(lo.y - 1), (int)t.x); by <= math.min(FloorDiv(hi.y), (int)t.x + (int)t.y - 1); by++)
                {
                    var from = new int3(bx, by, bz) * RunShape.Span;
                    int3 i0 = math.max(lo - from, 0), i1 = math.min(hi - from, RunShape.Side - 1);
                    var first = Texel((int)t.z + by - (int)t.x);
                    for (var y = i0.y; y <= i1.y; y++)
                    for (var z = i0.z; z <= i1.z; z++)
                    for (var x = i0.x; x <= i1.x; x++)
                    {
                        var at = (float3)(from + new int3(x, y, z)) * RunShape.Step;
                        var d2 = math.lengthsq(at - q.P) / (Reach * Reach);
                        if (d2 >= 1f) continue;
                        var w = (1f - d2) * (1f - d2) * a;
                        var i = first + (z * Row + y) * Row + x;
                        Lip[i] = (half4)((float4)Lip[i] + new float4(q.Lip - at.xz, q.Along, 1f) * w); // (from here to the lip: small enough for half floats anywhere)
                        Look[i] = (half4)((float4)Look[i] + new float4(speed, q.AlongX, q.Mud, 0f) * w);
                    }
                }
            }
        }

        private void Pack(int slot, int3 key)
        {
            const int side = RunShape.Side;
            var known = Shape.Bricks.TryGetValue(key, out var from);
            Used.Add(key);
            if (!known) Missing.Add(key); // (a lane only brushes it, but its water shows there)
            var first = Texel(slot);
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
            for (var x = 0; x < side; x++)
            {
                var o = first + (z * Row + y) * Row + x;
                var look = Look[o];
                look.w = (half)(known ? Shape.Distance[from * RunShape.Volume + (y * side + z) * side + x] : 0.16f);
                Look[o] = look;
            }
        }

        private const int Row = AcrossSlots * RunShape.Side;

        /// <summary>A brick's first texel in the atlas (its height goes up the texture, its depth along z into the layers).</summary>
        private static int Texel(int slot) =>
            ((slot / LayerSlots * Row + slot / AcrossSlots % AcrossSlots) * Row + slot % AcrossSlots) * RunShape.Side;
    }
}
