using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Rill
{
    /// <summary>Liquid surface vertex: position, smooth normal, (velocity x, velocity z, foam, liquid index), depth, muddiness.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LiquidVertex
    {
        public float3 Position;
        public float3 Normal;
        public float4 Data;
        /// <summary>
        /// x: liquid depth under this vertex (m) — 0 where the sheet runs under dry ground or past a drop; y: 1 on water
        /// open to the sky (the shader shades it per pixel from the smooth water maps), 0 under a roof.
        /// </summary>
        public float2 Edge;
        /// <summary>Share of rainwater (mud) in the liquid here.</summary>
        public float Mud;
    }

    /// <summary>
    /// Meshes the liquid of one chunk per job index as a heightfield on the <b>dual grid</b>: a vertex sits at every column
    /// centre, at the surface of that column's liquid; quads join four neighbouring columns. Positions are chunk-local, in
    /// metres.
    /// <para>
    /// <b>Water open to the sky</b> (<see cref="SkySheets"/>): the vertex of a column is a function of that column alone —
    /// its own surface where it is wet, the continued surface of the wet columns around it where it is dry (never above
    /// its own ground: there the sheet dives under and the shader cuts the outline from a smooth wetness map) — so every
    /// quad, and every chunk, that meets at a column uses the same vertex: one closed sheet, no cracks, no overlaps.
    /// Columns carry one sheet as long as the surface runs on between them (<see cref="LiquidMath.OneSheet"/>); at a
    /// ledge the sheet ends. Quads are fans around their centre, so no diagonal is chosen.
    /// </para>
    /// <para>
    /// <b>Water under a roof</b> (caves, pockets) keeps the per-body quads: surfaces of a 2×2 block within
    /// <see cref="SameBody"/> of each other are one body; a column whose ground stands above the liquid keeps the level
    /// (the terrain hides it), a drop gets a short droop with zero depth that the shader fades out.
    /// </para>
    /// </summary>
    [BurstCompile]
    public struct LiquidSheetJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Count, Type;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth, Mud;
        [ReadOnly] public NativeArray<float2> Vel;
        /// <summary>Outflow of each span through +x, −x, +z, −z (m³/s) and the spans it goes to: where water pours over a ledge.</summary>
        [ReadOnly] public NativeArray<float4> Flux;
        [ReadOnly] public NativeArray<int4> Target;
        [ReadOnly] public NativeArray<int3> ChunkOrigins;
        public int SizeX, SizeZ, ChunkSize;
        public float VoxelSize;
        public byte Water, Rain;
        public Mesh.MeshDataArray Output;
        [NativeDisableParallelForRestriction] public NativeArray<int> IndexCounts;
        [NativeDisableParallelForRestriction] public NativeArray<float3x2> Bounds;

        private const int MS = LiquidField.MaxSpans;
        /// <summary>Surfaces closer than this (m) are one body of liquid.</summary>
        private const float SameBody = 0.3f;
        /// <summary>How far (m) the sheet droops over a drop (its depth there is 0, so it fades out).</summary>
        private const float Droop = 0.12f;
        /// <summary>How far (m) the sheet passes under dry ground lower than the liquid beside it.</summary>
        private const float Sink = 0.12f;
        /// <summary>Depth (m) from which liquid is standing water, not a film: where the sky-water map starts to show it.</summary>
        private const float Standing = 0.006f;
        private const float MinFall = LiquidTuning.MinFall, FullFall = LiquidTuning.FullFall;

        private struct Corner
        {
            public float Height, Depth, Mud, Foam;
            public float2 Vel;
        }

        public void Execute(int index)
        {
            var o = ChunkOrigins[index];
            var vs = VoxelSize;
            var lo = (o.y - 0.5f) * vs;
            var hi = (o.y + ChunkSize - 0.5f) * vs;
            var verts = new NativeList<LiquidVertex>(512, Allocator.Temp);
            var tris = new NativeList<int>(768, Allocator.Temp);
            var x1 = math.min(o.x + ChunkSize, SizeX - 1);
            var z1 = math.min(o.z + ChunkSize, SizeZ - 1);
            var spans = new NativeList<int>(16, Allocator.Temp);
            var corner = new NativeList<int>(16, Allocator.Temp);
            var height = new NativeList<float>(16, Allocator.Temp);
            var group = new NativeList<int>(16, Allocator.Temp);
            for (var z = o.z; z < z1; z++)
            for (var x = o.x; x < x1; x++)
            {
                // The wet surfaces of this 2×2 block, grouped into bodies: surfaces of neighbouring columns within
                // SameBody of each other are one body (chained, so water running down a slope stays one sheet with
                // every corner at its own height — no steps, no seams). One quad per body.
                spans.Clear();
                corner.Clear();
                height.Clear();
                group.Clear();
                for (var k = 0; k < 4; k++)
                {
                    var ck = Col(x + (k & 1), z + (k >> 1));
                    int n = Count[ck];
                    for (var a = 0; a < n; a++)
                    {
                        var s = ck * MS + a;
                        var d = Depth[s];
                        if (d <= LiquidField.WetDepth || Full(s)) continue;
                        spans.Add(s);
                        corner.Add(k);
                        height.Add(LiquidMath.Surface(Floor[s], Ceil[s], d));
                        group.Add(group.Length);
                    }
                }

                var m = spans.Length;
                if (m == 0) continue;
                for (var i = 0; i < m; i++)
                for (var j = i + 1; j < m; j++)
                {
                    if (corner[i] == corner[j] || math.abs(height[i] - height[j]) >= SameBody) continue;
                    var gi = Root(group, i);
                    var gj = Root(group, j);
                    if (gi != gj) group[math.max(gi, gj)] = math.min(gi, gj);
                }

                for (var i = 0; i < m; i++)
                {
                    if (Root(group, i) != i) continue; // each body once, by its first surface
                    if (height[i] < lo || height[i] >= hi) continue; // the chunk this surface's height belongs to draws it
                    // Bodies with water open to the sky belong to the sky sheet (below).
                    var open = false;
                    for (var j = 0; j < m && !open; j++) open = Root(group, j) == i && IsSky(spans[j]);
                    if (!open) Quad(x, z, i, spans, corner, height, group, o, ref verts, ref tris);
                }
            }

            SkySheets(o, lo, hi, x1, z1, ref verts, ref tris);

            spans.Dispose();
            corner.Dispose();
            height.Dispose();
            group.Dispose();

            Write(index, verts, tris);
            verts.Dispose();
            tris.Dispose();
        }

        private int Col(int x, int z) => z * SizeX + x;

        /// <summary>
        /// A span under a roof that is full to it: the liquid there meets rock, not air — it has no surface to draw. (A
        /// flooded gallery, the chamber under a pit's neck, the water under a ledge: drawing a "surface" on each such roof,
        /// column by column at its own height, filled a flooded pit with squares of water seen from inside.)
        /// </summary>
        private bool Full(int s) => Ceil[s] < LiquidMath.Sky * 0.5f && Depth[s] >= Ceil[s] - Floor[s] - FullSlack;

        /// <summary>A roofed span counts as full from this close (m) to its roof.</summary>
        private const float FullSlack = 0.03f;

        // ------------------------------------------------------------------ water open to the sky

        /// <summary>The span of a column that is open to the sky, if it has one.</summary>
        private bool SkySpan(int col, out int s)
        {
            int n = Count[col];
            s = col * MS + n - 1;
            return n > 0 && Ceil[s] > LiquidMath.Sky * 0.5f;
        }

        private bool IsSky(int s)
        {
            var col = s / MS;
            return SkySpan(col, out var sky) && sky == s;
        }

        private float TypeIndex(byte type)
        {
            if (type == Rain && Rain != 0 && Water != 0) type = Water;
            return math.max(0, type - 1);
        }

        /// <summary>
        /// The sky sheet's vertex at column (x, z) — the same whichever quad or chunk asks. False where the column has no
        /// open span, or is dry with no water beside it on continuous ground.
        /// </summary>
        private bool SkyVertex(int x, int z, out float height, out float depth, out float mud, out float2 vel, out float type)
        {
            height = depth = mud = type = 0f;
            vel = float2.zero;
            if (!SkySpan(Col(x, z), out var s)) return false;
            var floor = Floor[s];
            var d = Depth[s];
            if (d > LiquidField.WetDepth)
            {
                height = floor + d;
                depth = d;
                mud = Mud[s];
                vel = Vel[s];
                type = TypeIndex(Type[s]);
                return true;
            }

            // Dry: the surface of the water around it, continued over this column — or, where that would hang above this
            // column's own ground, just under the ground (depth 0: the shader cuts the visible edge inside the wet columns).
            float sum = 0f, weight = 0f, mudSum = 0f;
            for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dz == 0) continue;
                int nx = x + dx, nz = z + dz;
                if (nx < 0 || nz < 0 || nx >= SizeX || nz >= SizeZ || !SkySpan(Col(nx, nz), out var sn)) continue;
                var dn = Depth[sn];
                var diagonal = dx != 0 && dz != 0;
                if (dn <= LiquidField.WetDepth
                    || !LiquidMath.OneSheet(Floor[sn], dn, floor, 0f, diagonal ? LiquidTuning.JoinDrop * 1.414f : LiquidTuning.JoinDrop)) continue;
                var wgt = diagonal ? 1f : 2f;
                sum += wgt * (Floor[sn] + dn);
                mudSum += wgt * Mud[sn];
                weight += wgt;
                type = TypeIndex(Type[sn]);
            }

            if (weight <= 0f) return false;
            height = math.min(sum / weight, floor - Sink);
            mud = mudSum / weight;
            return true;
        }

        /// <summary>
        /// The quads of the water open to the sky over this chunk's blocks. Vertices are shared through
        /// <paramref name="index"/> (one per column); a block cut by a ledge gets one quad per side that holds water.
        /// </summary>
        private void SkySheets(int3 o, float lo, float hi, int x1, int z1, ref NativeList<LiquidVertex> verts, ref NativeList<int> tris)
        {
            var w = ChunkSize + 1;
            var index = new NativeArray<int>(w * w, Allocator.Temp); // per column of the chunk (and its far edge): vertex + 1, −1 = none
            var has = new bool4();
            var wet = new bool4();
            var floor = float4.zero;
            var eta = float4.zero;
            var dep = float4.zero;
            var grp = new int4();
            var vi = new int4();
            for (var z = o.z; z < z1; z++)
            for (var x = o.x; x < x1; x++)
            {
                var anyWet = false;
                for (var k = 0; k < 4; k++)
                {
                    // Corner order: (x,z) (x+1,z) (x,z+1) (x+1,z+1).
                    has[k] = SkySpan(Col(x + (k & 1), z + (k >> 1)), out var s);
                    floor[k] = has[k] ? Floor[s] : 0f;
                    dep[k] = has[k] ? Depth[s] : 0f;
                    wet[k] = has[k] && dep[k] > LiquidField.WetDepth;
                    eta[k] = floor[k] + dep[k];
                    grp[k] = k;
                    anyWet |= wet[k];
                }

                if (!anyWet) continue;
                // Corners the surface runs on between carry one sheet (whatever the bed does under it).
                Join(ref grp, has, floor, dep, 0, 1, LiquidTuning.JoinDrop);
                Join(ref grp, has, floor, dep, 0, 2, LiquidTuning.JoinDrop);
                Join(ref grp, has, floor, dep, 1, 3, LiquidTuning.JoinDrop);
                Join(ref grp, has, floor, dep, 2, 3, LiquidTuning.JoinDrop);
                Join(ref grp, has, floor, dep, 0, 3, LiquidTuning.JoinDrop * 1.414f);
                Join(ref grp, has, floor, dep, 1, 2, LiquidTuning.JoinDrop * 1.414f);

                for (var r = 0; r < 4; r++)
                {
                    if (grp[r] != r) continue;
                    float level = 0f, deepest = 0f, mud = 0f, type = 0f;
                    var count = 0;
                    for (var k = 0; k < 4; k++)
                    {
                        if (grp[k] != r || !wet[k]) continue;
                        level += eta[k];
                        deepest = math.max(deepest, dep[k]);
                        count++;
                    }

                    if (count == 0) continue;
                    level /= count;
                    if (level < lo || level >= hi) continue; // the chunk this height belongs to draws it

                    // The block's corners that carry this sheet. A corner across a ledge on higher ground stays too (the
                    // terrain hides the sheet there; it keeps its level, opaque). A corner on lower ground is over the
                    // brink: the sheet does not reach it — it ends on the line half-way there.
                    var present = new bool4();
                    for (var k = 0; k < 4; k++)
                    {
                        int cx = x + (k & 1), cz = z + (k >> 1);
                        if (grp[k] == r && SkyVertex(cx, cz, out var h, out var d, out var m, out var vel, out var t))
                        {
                            if (wet[k])
                            {
                                mud = m;
                                type = t;
                            }

                            // One vertex per column, shared by every quad of this chunk that meets there.
                            var slot = (cz - o.z) * w + (cx - o.x);
                            if (index[slot] == 0)
                            {
                                verts.Add(Vertex(o, cx, cz, h, d, m, vel, t));
                                index[slot] = verts.Length;
                            }

                            vi[k] = index[slot] - 1;
                            present[k] = true;
                        }
                        else if (!has[k] || floor[k] > level)
                        {
                            var v = Vertex(o, cx, cz, level, deepest, 0f, float2.zero, 0f);
                            v.Mud = -1f; // filled in below
                            vi[k] = verts.Length;
                            verts.Add(v);
                            present[k] = true;
                        }
                    }

                    // Higher-ground corners take the sheet's own muddiness and liquid.
                    for (var k = 0; k < 4; k++)
                    {
                        if (!present[k]) continue;
                        var v = verts[vi[k]];
                        if (v.Mud >= 0f) continue;
                        v.Mud = mud;
                        v.Data.w = type;
                        verts[vi[k]] = v;
                    }

                    // The sheet's outline in this block, going round 0 → 2 → 3 → 1 (facing up): its corners, and on every
                    // edge that runs out over a brink the point half-way — a copy of the corner it comes from, so the
                    // neighbouring block and chunk put the same point there.
                    var outline = new FixedList64Bytes<int>();
                    var around = new int4(0, 2, 3, 1);
                    for (var i = 0; i < 4; i++)
                    {
                        int k = around[i], next = around[(i + 1) & 3];
                        if (present[k]) outline.Add(vi[k]);
                        if (present[k] == present[next]) continue;
                        var from = present[k] ? k : next;
                        var brink = verts[vi[from]];
                        // How far the sheet reaches out toward the brink depends on how much water goes over it: a stream
                        // runs up to the brink (where its curtain starts); a film, or a trickle of run-off, ends over its
                        // own column, where the ground under it is known. (A film carried to the half-way line at its
                        // own level was a flat square hanging off the side of every pit and off every step of a wall —
                        // the brink of the drawn ground is rounded, up to 40 cm lower than the column's floor.)
                        var over = present[k] ? next : k;
                        var reach = 0f;
                        if (grp[from] == r && SkySpan(Col(x + (from & 1), z + (from >> 1)), out var sf)
                            && SkySpan(Col(x + (over & 1), z + (over >> 1)), out var so))
                        {
                            int dxo = (over & 1) - (from & 1), dzo = (over >> 1) - (from >> 1);
                            var dir = dxo > 0 ? 0 : dxo < 0 ? 1 : dzo > 0 ? 2 : 3;
                            reach = Reach(Target[sf][dir] == so ? Flux[sf][dir] : 0f);
                        }

                        var step = new float3((next & 1) - (k & 1), 0f, (next >> 1) - (k >> 1)) * (present[k] ? 0.5f : -0.5f) * VoxelSize;
                        brink.Position += step * reach;
                        outline.Add(verts.Length);
                        verts.Add(brink);
                    }

                    if (outline.Length < 3) continue;
                    var centre = new LiquidVertex { Normal = new float3(0, 1, 0) };
                    var share = 1f / outline.Length;
                    for (var i = 0; i < outline.Length; i++)
                    {
                        var v = verts[outline[i]];
                        centre.Position += v.Position * share;
                        centre.Data += v.Data * share;
                        centre.Edge += v.Edge * share;
                        centre.Mud += v.Mud * share;
                    }

                    centre.Data.w = type;
                    centre.Edge.y = 1f;
                    var c = verts.Length;
                    verts.Add(centre);
                    // A fan around the centre: no diagonal to choose.
                    for (var i = 0; i < outline.Length; i++)
                    {
                        tris.Add(c);
                        tris.Add(outline[i]);
                        tris.Add(outline[(i + 1) % outline.Length]);
                    }
                }

                Curtains(o, x, z, lo, hi, has, wet, floor, eta, grp, ref verts, ref tris);
            }

            index.Dispose();
        }

        /// <summary>
        /// Water falling over a ledge that cuts through block (x, z): a curtain from the lip — the line half-way between
        /// the upper and the lower columns, where the upper sheet ends — down to the water or ground below, bowed out as
        /// far as the overfall throws it. Its top points on the block's edges depend only on the pair of columns there, so
        /// neighbouring blocks' curtains join; inside the block they meet at its centre.
        /// </summary>
        private void Curtains(int3 o, int x, int z, float lo, float hi, bool4 has, bool4 wet, float4 floor, float4 eta, int4 grp,
            ref NativeList<LiquidVertex> verts, ref NativeList<int> tris)
        {
            // The block's four edges as corner pairs, in perimeter order.
            var ea = new int4(0, 1, 3, 2);
            var eb = new int4(1, 3, 2, 0);
            float topSum = 0f, bottomSum = 0f, throwSum = 0f, mudSum = 0f, type = 0f, strengthSum = 0f;
            var outSum = float2.zero;
            var falls = 0;
            var lips = 0; // edges where a wet column stands above a ledge, pouring or not
            var edgeStrength = float4.zero;
            var edgeTop = float4.zero;
            var edgeBottom = float4.zero;
            var edgeThrow = float4.zero;
            var edgeOut = new float4x2();
            var edgeAt = new float4x2(); // where the sheet above ends on this edge (columns): the curtain starts there
            var atSum = float2.zero;
            var isLip = new bool4();
            for (var e = 0; e < 4; e++)
            {
                int a = ea[e], b = eb[e];
                if (!has[a] || !has[b] || grp[a] == grp[b]) continue;
                // The upper, wet column pours into the lower one.
                var u = floor[a] > floor[b] ? a : b;
                var l = u == a ? b : a;
                if (!wet[u]) continue;
                int ux = x + (u & 1), uz = z + (u >> 1), lx = x + (l & 1), lz = z + (l >> 1);
                if (!SkySpan(Col(ux, uz), out var su) || !SkySpan(Col(lx, lz), out var sl)) continue;
                // From where the sheet ends on the brink down to the water or ground below.
                var brink = eta[u];
                var drop = brink - eta[l];
                if (drop < 0.1f) continue; // the lower water stands up to the brink: nothing falls
                var dir = lx > ux ? 0 : lx < ux ? 1 : lz > uz ? 2 : 3;
                var q = Target[su][dir] == sl ? Flux[su][dir] : 0f;
                lips++;
                isLip[e] = true;
                // The same point the sheet's outline has on this edge (SkySheets): as far toward the lower column as the
                // flow over the brink carries it.
                var at = new float2(ux, uz) + new float2(lx - ux, lz - uz) * (0.5f * Reach(q));
                edgeAt[0][e] = at.x;
                edgeAt[1][e] = at.y;
                atSum += at;
                edgeTop[e] = brink;
                edgeBottom[e] = eta[l];
                var outward = math.normalize(new float2(lx - ux, lz - uz));
                edgeOut[0][e] = outward.x;
                edgeOut[1][e] = outward.y;
                topSum += brink;
                bottomSum += eta[l];
                outSum += outward;
                // A brink with nothing (or a trickle) going over it draws nothing itself, but the curtain of the stretch
                // next to it thins out to nothing here — a curtain never ends in a straight side.
                if (q < MinFall) continue;
                edgeStrength[e] = math.saturate((q - MinFall) / (FullFall - MinFall));
                strengthSum += edgeStrength[e];
                // Speed over the lip → how far out the water lands after falling the drop.
                var speed = math.min(q / (VoxelSize * math.max(Depth[su], 0.005f)), 3f);
                edgeThrow[e] = math.min(speed * math.sqrt(2f * drop / LiquidMath.G), 0.9f);
                throwSum += edgeThrow[e];
                mudSum += Mud[su];
                type = TypeIndex(Type[su]);
                falls++;
            }

            if (falls == 0) return;
            var top = topSum / lips;
            if (top < lo || top >= hi) return;
            var bottom = bottomSum / lips;
            var mud = mudSum / falls;
            var centreOut = math.lengthsq(outSum) > 1e-6f ? math.normalize(outSum) : float2.zero;
            // Between its brinks the sheet's edge runs straight through the block: the curtain's middle lies on that line
            // (through the block's centre it stood up to 18 cm off a sheet that ends on a slant).
            var centre = atSum / lips;
            var centreStrength = strengthSum / lips;
            var centreThrow = throwSum / lips;
            for (var e = 0; e < 4; e++)
            {
                if (!isLip[e]) continue;
                int a = ea[e], b = eb[e];
                // From where the sheet ends on this edge to the middle of the block's brink.
                var edge = new float2(edgeAt[0][e], edgeAt[1][e]);
                var edgeOutward = new float2(edgeOut[0][e], edgeOut[1][e]);
                const int rows = 4;
                var first = verts.Length;
                for (var r = 0; r <= rows; r++)
                {
                    // A falling body: out linearly with time, down with its square.
                    var t = r / (float)rows;
                    verts.Add(Falling(o, edge + edgeOutward * (edgeThrow[e] / VoxelSize * t), math.lerp(edgeTop[e], edgeBottom[e], t * t), edgeOutward, mud, type, t, edgeStrength[e]));
                    verts.Add(Falling(o, centre + centreOut * (centreThrow / VoxelSize * t), math.lerp(top, bottom, t * t), centreOut, mud, type, t, centreStrength));
                }

                // Every ribbon faces the way the water is thrown. Its strip runs from the edge to the centre or the other
                // way, depending on the side of the block: wound alike, every second ribbon showed its back to the eye,
                // the shader turned its normal away, and the curtain was drawn in alternate mirror-bright bands — a
                // corrugated texture that flickered as the water moved (0.3.0).
                var along = centre - edge;
                var faces = along.y * edgeOutward.x - along.x * edgeOutward.y >= 0f;
                for (var r = 0; r < rows; r++)
                {
                    var i = first + r * 2;
                    if (faces)
                    {
                        tris.Add(i); tris.Add(i + 1); tris.Add(i + 3);
                        tris.Add(i); tris.Add(i + 3); tris.Add(i + 2);
                    }
                    else
                    {
                        tris.Add(i); tris.Add(i + 3); tris.Add(i + 1);
                        tris.Add(i); tris.Add(i + 2); tris.Add(i + 3);
                    }
                }
            }
        }

        /// <summary>
        /// How far toward a brink (0 = not at all … 1 = to the line half-way to the lower column) a sheet reaches, by the
        /// flow going over it (m³/s per column): nothing for a trickle, all the way once it is a fall that is drawn.
        /// </summary>
        public static float Reach(float flow) => math.saturate((flow - 0.5f * MinFall) / MinFall);

        /// <summary>
        /// A vertex of falling water at (px, pz) columns: edge.y = 2 marks it for the shader; data.xy = the way it is thrown,
        /// data.z = how far down the fall it is (0 lip … 1 foot), edge.x = how much water falls here (0 a trickle … 1 a full sheet).
        /// </summary>
        private LiquidVertex Falling(int3 o, float2 p, float height, float2 outward, float mud, float type, float along, float strength) => new LiquidVertex
        {
            Position = new float3((p.x - o.x) * VoxelSize, height - o.y * VoxelSize, (p.y - o.z) * VoxelSize),
            Normal = math.normalize(new float3(outward.x, 0.35f, outward.y)),
            Data = new float4(outward.x, outward.y, along, type),
            Edge = new float2(strength, 2f),
            Mud = mud,
        };

        private static void Join(ref int4 grp, bool4 has, float4 floor, float4 dep, int a, int b, float limit)
        {
            if (!has[a] || !has[b] || !LiquidMath.OneSheet(floor[a], dep[a], floor[b], dep[b], limit)) return;
            int ga = grp[a], gb = grp[b];
            if (ga == gb) return;
            int keep = math.min(ga, gb), drop = math.max(ga, gb);
            for (var k = 0; k < 4; k++)
            {
                if (grp[k] == drop) grp[k] = keep;
            }
        }

        private LiquidVertex Vertex(int3 o, int cx, int cz, float height, float depth, float mud, float2 vel, float type) => new LiquidVertex
        {
            Position = new float3((cx - o.x) * VoxelSize, height - o.y * VoxelSize, (cz - o.z) * VoxelSize),
            Normal = new float3(0, 1, 0), // the shader takes the surface's slope from the water maps
            Data = new float4(vel.x, vel.y, LiquidMath.WhiteWater(vel, depth), type),
            Edge = new float2(depth, 1f),
            Mud = mud,
        };

        // ------------------------------------------------------------------ water under a roof

        private static int Root(NativeList<int> group, int i)
        {
            while (group[i] != i) i = group[i];
            return i;
        }

        /// <summary>What column (x,z) shows of a body of liquid at <paramref name="level"/> (m).</summary>
        private Corner At(int x, int z, float level, float bodyDepth, float bodyMud)
        {
            // Every corner of a body carries its muddiness (a dry or walled corner too), so the colour never flips.
            var c = new Corner { Height = level, Depth = bodyDepth, Mud = bodyMud };
            if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return c;
            var col = Col(x, z);
            int n = Count[col];
            var pick = -1;
            for (var a = 0; a < n; a++)
            {
                var s = col * MS + a;
                if (Ceil[s] < level - 0.05f || Floor[s] > level + SameBody) continue;
                if (pick < 0 || Floor[s] <= level) pick = s;
            }

            // Solid at this height: the terrain hides the sheet there; keep it level and opaque. The same where the column
            // is full to its roof: the liquid goes on under the rock, its surface does not.
            if (pick < 0 || Full(pick)) return c;
            var d = Depth[pick];
            var f = Floor[pick];
            if (d > LiquidField.WetDepth)
            {
                var h = LiquidMath.Surface(f, Ceil[pick], d);
                if (math.abs(h - level) < SameBody)
                {
                    c.Height = h;
                    c.Depth = math.min(d, h - f);
                    c.Vel = Vel[pick];
                    c.Mud = Mud[pick];
                    c.Foam = Foam(c.Vel, c.Depth);
                    return c;
                }

                if (h > level) return c; // a higher body: like a wall to this one
                if (bodyDepth < Standing)
                {
                    // A rain film on a slope (a spoil heap, a hillside) steps down between columns too, but nothing pours:
                    // the terrain shader draws a film. A "fall" here hung an opaque muddy tent over every wet heap.
                    c.Height = math.max(h - Sink, level - Droop);
                    c.Depth = 0f;
                    return c;
                }

                // Pours down into a lower body: the sheet falls all the way to its surface (a waterfall: white, and solid
                // enough to read as water — no gap over the bare wall between the two).
                c.Height = h + 0.02f;
                c.Depth = 0.08f;
                c.Foam = 1f;
                c.Mud = Mud[pick];
                return c;
            }

            if (f >= level) return c; // the ground stands above the liquid: the terrain cuts the shoreline
            // Dry ground below the level (the outside of a pit's rim on a hilltop, a slope going down): the sheet never
            // runs on flat over it — it dives just under that ground, or droops where the ground falls away, and the
            // shader cuts the visible edge inside the wet column's own area (it never hangs over the dry one).
            c.Height = math.max(f - Sink, level - Droop);
            c.Depth = 0f;
            return c;
        }

        private static float Foam(float2 vel, float depth) => LiquidMath.WhiteWater(vel, depth);

        private float3 NormalAt(int x, int z, float level, float bodyDepth, float h)
        {
            var hx0 = At(x - 1, z, level, bodyDepth, 0f).Height;
            var hx1 = At(x + 1, z, level, bodyDepth, 0f).Height;
            var hz0 = At(x, z - 1, level, bodyDepth, 0f).Height;
            var hz1 = At(x, z + 1, level, bodyDepth, 0f).Height;
            // One-sided where a neighbour drops away, so an edge doesn't tilt the whole corner.
            var gx = math.clamp((hx0 - hx1) / (2f * VoxelSize), -0.6f, 0.6f);
            var gz = math.clamp((hz0 - hz1) / (2f * VoxelSize), -0.6f, 0.6f);
            return math.normalize(new float3(gx, 1f, gz));
        }

        /// <summary>One body's quad over block (x,z): its own surfaces where it has them, <see cref="At"/> elsewhere.</summary>
        private void Quad(int x, int z, int first, NativeList<int> spans, NativeList<int> corner, NativeList<float> height,
            NativeList<int> group, int3 o, ref NativeList<LiquidVertex> verts, ref NativeList<int> tris)
        {
            var member = new int4(-1);
            var level = 0f;
            var count = 0;
            var bodyDepth = 0f; // the deepest of its surfaces here: a pond's shallow rim still pours like the pond
            for (var i = 0; i < spans.Length; i++)
            {
                if (Root(group, i) != first) continue;
                var k = corner[i];
                if (member[k] < 0 || height[i] > height[member[k]]) member[k] = i;
                level += height[i];
                count++;
                bodyDepth = math.max(bodyDepth, math.min(Depth[spans[i]], height[i] - Floor[spans[i]]));
            }

            level /= math.max(1, count);
            var s0 = spans[first];
            var bodyMud = Mud[s0];
            var type = Type[s0];
            var b = verts.Length;
            if (type == Rain && Rain != 0 && Water != 0) type = Water;
            var ti = math.max(0, type - 1);
            var hs = float4.zero;
            for (var k = 0; k < 4; k++)
            {
                // Corner order: (x,z) (x+1,z) (x,z+1) (x+1,z+1).
                int cx = x + (k & 1), cz = z + (k >> 1);
                Corner c;
                if (member[k] >= 0)
                {
                    var s = spans[member[k]];
                    var h = height[member[k]];
                    c = new Corner { Height = h, Depth = math.min(Depth[s], h - Floor[s]), Mud = Mud[s], Vel = Vel[s] };
                    c.Foam = Foam(c.Vel, c.Depth);
                }
                else c = At(cx, cz, level, bodyDepth, bodyMud);
                hs[k] = c.Height;
                var p = new float3((cx - o.x) * VoxelSize, c.Height - o.y * VoxelSize, (cz - o.z) * VoxelSize);
                verts.Add(new LiquidVertex
                {
                    Position = p,
                    Normal = NormalAt(cx, cz, c.Height, bodyDepth, c.Height),
                    Data = new float4(c.Vel.x, c.Vel.y, c.Foam, ti),
                    Edge = new float2(c.Depth, 0f),
                    Mud = c.Mud,
                });
            }

            // Split along the flatter diagonal.
            if (math.abs(hs[0] - hs[3]) <= math.abs(hs[1] - hs[2]))
            {
                tris.Add(b); tris.Add(b + 2); tris.Add(b + 3);
                tris.Add(b); tris.Add(b + 3); tris.Add(b + 1);
            }
            else
            {
                tris.Add(b); tris.Add(b + 2); tris.Add(b + 1);
                tris.Add(b + 1); tris.Add(b + 2); tris.Add(b + 3);
            }
        }

        private void Write(int index, NativeList<LiquidVertex> verts, NativeList<int> tris)
        {
            var md = Output[index];
            var attrs = new NativeArray<VertexAttributeDescriptor>(5, Allocator.Temp);
            attrs[0] = new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3);
            attrs[1] = new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3);
            attrs[2] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4);
            attrs[3] = new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2);
            attrs[4] = new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 1);
            var vertexCount = verts.Length;
            md.SetVertexBufferParams(vertexCount, attrs);
            md.SetIndexBufferParams(tris.Length, IndexFormat.UInt32);
            attrs.Dispose();
            if (vertexCount > 0)
            {
                md.GetVertexData<LiquidVertex>().CopyFrom(verts.AsArray());
                md.GetIndexData<int>().CopyFrom(tris.AsArray());
            }

            var bmin = new float3(float.MaxValue);
            var bmax = new float3(float.MinValue);
            for (var i = 0; i < vertexCount; i++)
            {
                bmin = math.min(bmin, verts[i].Position);
                bmax = math.max(bmax, verts[i].Position);
            }

            if (vertexCount == 0) bmin = bmax = float3.zero;
            md.subMeshCount = 1;
            md.SetSubMesh(0, new SubMeshDescriptor(0, tris.Length)
            {
                bounds = new Bounds((bmin + bmax) * 0.5f, bmax - bmin),
                vertexCount = vertexCount,
            }, MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontRecalculateBounds);
            IndexCounts[index] = tris.Length;
            Bounds[index] = new float3x2(bmin, bmax);
        }
    }
}
