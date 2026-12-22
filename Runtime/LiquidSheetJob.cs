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
        /// <summary>The ground's faces falls run down (<see cref="LiquidField.Faces"/>).</summary>
        [ReadOnly] public NativeParallelHashMap<int, LiquidFace> Faces;
        [ReadOnly] public NativeArray<int3> ChunkOrigins;
        public int SizeX, SizeZ, ChunkSize;
        public float VoxelSize;
        public byte Water, Rain;
        /// <summary>
        /// Wavy water is drawn through this many steps between two columns, on a curve through their heights (0 or 1: straight
        /// from column to column). Still water keeps its one quad per block.
        /// </summary>
        public int Smooth;
        /// <summary>Where it is looked at from (grid-local), and how far (m) from there waves are drawn curved; 0: everywhere.</summary>
        public float3 Eye;
        public float SmoothWithin;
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
            var steps = math.clamp(Smooth, 1, 4);
            var wavy = new NativeArray<byte>((ChunkSize + 2) * (ChunkSize + 2), Allocator.Temp); // per block, one past each side: 1 no, 2 yes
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
                    if (steps > 1 && Wavy(o, x, z, wavy))
                    {
                        SmoothBlock(o, x, z, steps, ref verts, ref tris);
                        continue;
                    }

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
                    var outline = new FixedList128Bytes<int>();
                    var around = new int4(0, 2, 3, 1);
                    for (var i = 0; i < 4; i++)
                    {
                        int k = around[i], next = around[(i + 1) & 3];
                        if (present[k]) outline.Add(vi[k]);
                        if (present[k] && present[next])
                        {
                            // The block across this edge is a wavy one: its points along the edge are this sheet's too.
                            if (steps > 1 && wet[k] && wet[next] && Wavy(o, x + (i == 0 ? -1 : i == 2 ? 1 : 0), z + (i == 1 ? 1 : i == 3 ? -1 : 0), wavy))
                            {
                                for (var j = 1; j < steps; j++)
                                {
                                    outline.Add(verts.Length);
                                    verts.Add(EdgePoint(o, x, z, k, next, j / (float)steps));
                                }
                            }

                            continue;
                        }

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
                            reach = LipAt(sf, dir, Target[sf][dir] == so ? Flux[sf][dir] : 0f) / (0.5f * VoxelSize);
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
            float mudSum = 0f, type = 0f, topSum = 0f;
            var falls = 0;
            var lips = 0; // edges where a wet column stands above a ledge, pouring or not
            var isLip = new bool4();
            var strength = float4.zero;
            var outward = new float4x2();
            // (Most blocks of a sheet have no ledge: nothing is set up for them.)
            if (grp[0] == grp[1] && grp[0] == grp[2] && grp[0] == grp[3]) return;
            var paths = new NativeArray<float4>(5 * (Rows + 1), Allocator.Temp); // xz (columns), height, seconds since the lip; [4] = the middle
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
                if (eta[u] - eta[l] < 0.1f) continue; // the lower water stands up to the brink: nothing falls
                var dir = lx > ux ? 0 : lx < ux ? 1 : lz > uz ? 2 : 3;
                var q = Target[su][dir] == sl ? Flux[su][dir] : 0f;
                var known = Faces.TryGetValue(su / MS * 4 + dir, out var face);
                var least = known ? LiquidTuning.MinTrickle : MinFall;
                lips++;
                isLip[e] = true;
                var o2 = new float2(lx - ux, lz - uz);
                outward[0][e] = o2.x;
                outward[1][e] = o2.y;
                topSum += eta[u];
                var speed = math.min(q / (VoxelSize * math.max(Depth[su], 0.005f)), 3f);
                Fall(paths.GetSubArray(e * (Rows + 1), Rows + 1), new float2(ux, uz), o2, LipAt(su, dir, q), eta[u], eta[l], speed, q / VoxelSize, known, face);
                // A brink with nothing going over it draws nothing itself, but the curtain of the stretch next to it thins
                // out to nothing here — a curtain never ends in a straight side.
                if (q < least) continue;
                strength[e] = math.saturate((q - least) / (FullFall - least)) * 0.97f + 0.03f;
                mudSum += Mud[su];
                type = TypeIndex(Type[su]);
                falls++;
            }

            if (falls == 0) return;
            var top = topSum / lips;
            if (top < lo || top >= hi) return;
            var mud = mudSum / falls;
            // The middle of the block's brink falls as its sides do.
            var outSum = float2.zero;
            var centreStrength = 0f;
            for (var e = 0; e < 4; e++)
            {
                if (!isLip[e]) continue;
                for (var r = 0; r <= Rows; r++) paths[4 * (Rows + 1) + r] += paths[e * (Rows + 1) + r] / lips;
                outSum += new float2(outward[0][e], outward[1][e]);
                centreStrength += strength[e] / lips;
            }

            var centreOut = math.lengthsq(outSum) > 1e-6f ? math.normalize(outSum) : float2.zero;
            for (var e = 0; e < 4; e++)
            {
                if (!isLip[e]) continue;
                // From where the sheet ends on this edge to the middle of the block's brink.
                var edgeOutward = new float2(outward[0][e], outward[1][e]);
                var side = paths.GetSubArray(e * (Rows + 1), Rows + 1);
                var middle = paths.GetSubArray(4 * (Rows + 1), Rows + 1);
                var first = verts.Length;
                for (var r = 0; r <= Rows; r++)
                {
                    verts.Add(Falling(o, side, r, edgeOutward, mud, type, strength[e]));
                    verts.Add(Falling(o, middle, r, centreOut, mud, type, centreStrength));
                }

                // Every ribbon faces the way the water is thrown. Its strip runs from the edge to the centre or the other
                // way, depending on the side of the block: wound alike, every second ribbon showed its back to the eye,
                // the shader turned its normal away, and the curtain was drawn in alternate mirror-bright bands — a
                // corrugated texture that flickered as the water moved (0.3.0).
                var along = middle[0].xy - side[0].xy;
                var faces = along.y * edgeOutward.x - along.x * edgeOutward.y >= 0f;
                for (var r = 0; r < Rows; r++)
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

            paths.Dispose();
        }

        /// <summary>Rows of a curtain, lip to foot.</summary>
        private const int Rows = 12;

        /// <summary>
        /// How far (m) from its column's centre the sheet runs toward a brink: to where the ground bends away under it, where
        /// the ground's face is known; else as far as the flow over the brink carries it.
        /// </summary>
        private float LipAt(int upper, int dir, float q) =>
            Faces.TryGetValue(upper / MS * 4 + dir, out var face)
                ? math.clamp(face.At(Floor[upper] - 0.05f), 0f, VoxelSize)
                : 0.5f * VoxelSize * Reach(q);

        /// <summary>
        /// The way water takes over a brink: down the ground's face a film's width off it, or — the more of it there is —
        /// thrown clear, until it meets the face again (a ledge sticking out turns it outward).
        /// </summary>
        private void Fall(NativeArray<float4> path, float2 from, float2 dir, float start, float top, float bottom, float speed, float flow, bool known, in LiquidFace face)
        {
            var cling = known ? 1f - math.smoothstep(LiquidTuning.ClingFlow, LiquidTuning.LeapFlow, flow) : 0f;
            var film = 0.02f + math.min(flow * 0.4f, 0.04f);
            float x = start, y = top, vy = 0.4f, t = 0f, vx = speed * (1f - cling);
            path[0] = new float4(from + dir * (x / VoxelSize), top, 0f);
            for (var r = 1; r <= Rows; r++)
            {
                var k = r / (float)Rows;
                var y1 = math.lerp(top, bottom, k * k);
                var dy = math.max(y - y1, 1e-4f);
                var v1 = math.sqrt(vy * vy + 2f * LiquidMath.G * dy);
                var dt = 2f * dy / (vy + v1);
                var free = x + vx * dt;
                if (known)
                {
                    var wall = math.min(face.At(y1), VoxelSize) + film;
                    if (free <= wall)
                    {
                        // On the face. Where it juts out the water is turned outward, and leaves it with some of that.
                        vx = math.clamp((wall - x) / dt * 0.3f, 0f, 1.2f) * (1f - cling * 0.7f);
                        v1 *= 0.85f;
                        free = wall;
                    }
                    else free = math.lerp(free, wall, cling * 0.8f);
                }
                else free = math.min(free, start + 0.9f);

                x = free;
                y = y1;
                vy = v1;
                t += dt;
                path[r] = new float4(from + dir * (x / VoxelSize), y, t);
            }
        }

        // -------------------------------------------------------------- waves

        /// <summary>Bend of the surface between two columns (m, at the middle) from which it is drawn curved.</summary>
        private const float WavyBend = 0.002f;

        private bool WetSky(int x, int z, out int s)
        {
            s = -1;
            return x >= 0 && z >= 0 && x < SizeX && z < SizeZ && SkySpan(Col(x, z), out s) && Depth[s] > LiquidField.WetDepth;
        }

        private bool Runs(int a, int b) => LiquidMath.OneSheet(Floor[a], Depth[a], Floor[b], Depth[b], LiquidTuning.JoinDrop);

        /// <summary>Whether a block is open water whose surface bends (a function of the columns alone, so every chunk agrees).</summary>
        private bool Wavy(int3 o, int x, int z, NativeArray<byte> known)
        {
            var at = (z - o.z + 1) * (ChunkSize + 2) + x - o.x + 1;
            if (known[at] != 0) return known[at] == 2;
            var yes = false;
            var away = new float2((x + 0.5f) * VoxelSize - Eye.x, (z + 0.5f) * VoxelSize - Eye.z);
            if ((SmoothWithin <= 0f || math.lengthsq(away) < SmoothWithin * SmoothWithin) && WetSky(x, z, out var a) && WetSky(x + 1, z, out var b) && WetSky(x, z + 1, out var c) && WetSky(x + 1, z + 1, out var d)
                && Runs(a, b) && Runs(a, c) && Runs(b, d) && Runs(c, d))
            {
                float ha = Floor[a] + Depth[a], hb = Floor[b] + Depth[b], hc = Floor[c] + Depth[c], hd = Floor[d] + Depth[d];
                yes = math.abs(ha + hd - hb - hc) > WavyBend * 4f || Bend(x, z, 1, 0) > WavyBend || Bend(x, z + 1, 1, 0) > WavyBend
                      || Bend(x, z, 0, 1) > WavyBend || Bend(x + 1, z, 0, 1) > WavyBend;
            }

            known[at] = (byte)(yes ? 2 : 1);
            return yes;
        }

        private float Bend(int x, int z, int dx, int dz)
        {
            var p = Line(x, z, dx, dz);
            return math.abs(Curve(p, 0.5f) - (p.y + p.z) * 0.5f);
        }

        /// <summary>
        /// The surface at four columns in a row, the edge from (x, z) to its next one in the middle. Where the sheet does not
        /// run on past an end, the line goes on straight.
        /// </summary>
        private float4 Line(int x, int z, int dx, int dz)
        {
            WetSky(x, z, out var a);
            WetSky(x + dx, z + dz, out var b);
            float ha = Floor[a] + Depth[a], hb = Floor[b] + Depth[b];
            var before = WetSky(x - dx, z - dz, out var p) && Runs(p, a) ? Floor[p] + Depth[p] : 2f * ha - hb;
            var after = WetSky(x + 2 * dx, z + 2 * dz, out var n) && Runs(b, n) ? Floor[n] + Depth[n] : 2f * hb - ha;
            return new float4(before, ha, hb, after);
        }

        /// <summary>The curve through four heights (Catmull–Rom), between the middle two.</summary>
        private static float Curve(float4 p, float t) =>
            p.y + 0.5f * t * (p.z - p.x + t * (2f * p.x - 5f * p.y + 4f * p.z - p.w + t * (3f * (p.y - p.z) + p.w - p.x)));

        private LiquidVertex Column(int3 o, int x, int z)
        {
            SkyVertex(x, z, out var h, out var d, out var m, out var vel, out var t);
            return Vertex(o, x, z, h, d, m, vel, t);
        }

        private static LiquidVertex Between(in LiquidVertex a, in LiquidVertex b, float t) => new LiquidVertex
        {
            Position = math.lerp(a.Position, b.Position, t), Normal = new float3(0, 1, 0),
            Data = new float4(math.lerp(a.Data.xyz, b.Data.xyz, t), a.Data.w), Edge = math.lerp(a.Edge, b.Edge, t), Mud = math.lerp(a.Mud, b.Mud, t),
        };

        /// <summary>A point on the edge between two corners of a block: reckoned from the lower column up, whoever asks.</summary>
        private LiquidVertex EdgePoint(int3 o, int x, int z, int from, int to, float t)
        {
            if (from > to)
            {
                (from, to) = (to, from);
                t = 1f - t;
            }

            int ax = x + (from & 1), az = z + (from >> 1), bx = x + (to & 1), bz = z + (to >> 1);
            return OnEdge(o, Column(o, ax, az), Column(o, bx, bz), Line(ax, az, bx - ax, bz - az), t);
        }

        private LiquidVertex OnEdge(int3 o, in LiquidVertex a, in LiquidVertex b, float4 line, float t)
        {
            var v = Between(a, b, t);
            v.Position.y = Curve(line, t) - o.y * VoxelSize;
            return v;
        }

        private void SmoothBlock(int3 o, int x, int z, int n, ref NativeList<LiquidVertex> verts, ref NativeList<int> tris)
        {
            LiquidVertex a = Column(o, x, z), b = Column(o, x + 1, z), c = Column(o, x, z + 1), d = Column(o, x + 1, z + 1);
            // The rows over and under the block, for the curve across it.
            var over = WetSky(x, z - 1, out var pa) && WetSky(x + 1, z - 1, out var pb) && Runs(pa, pb) && WetSky(x, z, out var sa) && Runs(pa, sa);
            var past = WetSky(x, z + 2, out var na) && WetSky(x + 1, z + 2, out var nb) && Runs(na, nb) && WetSky(x, z + 1, out var sc) && Runs(na, sc);
            float4 m1 = Line(x, z, 0, 1), m2 = Line(x + 1, z, 0, 1);
            float4 l0 = over ? Line(x, z - 1, 1, 0) : default, l1 = Line(x, z, 1, 0), l2 = Line(x, z + 1, 1, 0), l3 = past ? Line(x, z + 2, 1, 0) : default;
            var first = verts.Length;
            for (var j = 0; j <= n; j++)
            for (var i = 0; i <= n; i++)
            {
                float t = i / (float)n, u = j / (float)n;
                if (j == 0 || j == n)
                {
                    if (i == 0 || i == n) verts.Add(j == 0 ? i == 0 ? a : b : i == 0 ? c : d);
                    else verts.Add(j == 0 ? OnEdge(o, a, b, l1, t) : OnEdge(o, c, d, l2, t));
                    continue;
                }

                if (i == 0 || i == n)
                {
                    verts.Add(i == 0 ? OnEdge(o, a, c, m1, u) : OnEdge(o, b, d, m2, u));
                    continue;
                }

                var v = Between(Between(a, b, t), Between(c, d, t), u);
                float h1 = Curve(l1, t), h2 = Curve(l2, t);
                v.Position.y = Curve(new float4(over ? Curve(l0, t) : 2f * h1 - h2, h1, h2, past ? Curve(l3, t) : 2f * h2 - h1), u) - o.y * VoxelSize;
                verts.Add(v);
            }

            for (var j = 0; j < n; j++)
            for (var i = 0; i < n; i++)
            {
                var k = first + j * (n + 1) + i;
                tris.Add(k); tris.Add(k + n + 1); tris.Add(k + 1);
                tris.Add(k + 1); tris.Add(k + n + 1); tris.Add(k + n + 2);
            }
        }

        /// <summary>
        /// How far toward a brink (0 = not at all … 1 = to the line half-way to the lower column) a sheet reaches, by the
        /// flow going over it (m³/s per column): nothing for a trickle, all the way once it is a fall that is drawn.
        /// </summary>
        public static float Reach(float flow) => math.saturate((flow - 0.5f * MinFall) / MinFall);

        /// <summary>
        /// A vertex of falling water: edge.y = 2 + the seconds since it left the lip marks it for the shader; data.xy = the way
        /// it is thrown, data.z = how far down the fall it is (0 lip … 1 foot), edge.x = how much water falls here (0 none … 1 a
        /// full sheet).
        /// </summary>
        private LiquidVertex Falling(int3 o, NativeArray<float4> path, int row, float2 outward, float mud, float type, float strength)
        {
            var p = path[row];
            float4 a = path[math.max(row - 1, 0)], b = path[math.min(row + 1, Rows)];
            var run = math.dot(b.xy - a.xy, outward) * VoxelSize;
            var drop = math.max(a.z - b.z, 1e-3f);
            return new LiquidVertex
            {
                Position = new float3((p.x - o.x) * VoxelSize, p.z - o.y * VoxelSize, (p.y - o.z) * VoxelSize),
                Normal = math.normalizesafe(new float3(outward.x * drop, math.max(run, 0f), outward.y * drop), new float3(0f, 1f, 0f)),
                Data = new float4(outward.x, outward.y, row / (float)Rows, type),
                Edge = new float2(strength, 2f + p.w),
                Mud = mud,
            };
        }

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
