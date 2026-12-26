using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Rill
{
    /// <summary>
    /// Plain ground for a <see cref="LiquidField"/>: one height per column, everything above it open to the sky — a
    /// landscape, a Unity terrain, a height map. Change a height with <see cref="SetHeight"/> and tell the field
    /// (<see cref="LiquidField.MarkColumnsDirty"/>): ground raised under a pool lifts its water.
    /// </summary>
    public sealed class HeightGround : ILiquidGround, ILiquidFace, ILiquidShape, IDisposable
    {
        private NativeArray<float> _height;
        private NativeArray<byte> _kind;

        public int SizeX { get; }
        public int SizeZ { get; }

        /// <param name="height">The ground's height (m) at column (x, z); none = flat at 0.</param>
        /// <param name="kind">What the ground is made of there, for rain soaking in (<see cref="LiquidSpans.Kind"/>); none = sealed.</param>
        public HeightGround(int sizeX, int sizeZ, Func<int, int, float> height = null, Func<int, int, byte> kind = null)
        {
            SizeX = sizeX;
            SizeZ = sizeZ;
            _height = new NativeArray<float>(sizeX * sizeZ, Allocator.Persistent);
            _kind = new NativeArray<byte>(sizeX * sizeZ, Allocator.Persistent);
            for (var z = 0; z < sizeZ; z++)
            for (var x = 0; x < sizeX; x++)
            {
                if (height != null) _height[z * sizeX + x] = height(x, z);
                if (kind != null) _kind[z * sizeX + x] = kind(x, z);
            }
        }

        /// <summary>The heights of a Unity terrain, sampled at column centres <paramref name="cell"/> metres apart.</summary>
        public static HeightGround FromTerrain(Terrain terrain, float cell, byte kind = 1)
        {
            var size = terrain.terrainData.size;
            var origin = terrain.transform.position;
            return new HeightGround(Mathf.Max(2, Mathf.FloorToInt(size.x / cell) + 1), Mathf.Max(2, Mathf.FloorToInt(size.z / cell) + 1),
                (x, z) => terrain.SampleHeight(origin + new Vector3(x * cell, 0f, z * cell)), (x, z) => kind);
        }

        /// <summary>A field of liquid over this ground: columns <paramref name="cell"/> metres a side.</summary>
        public LiquidField Field(float cell, float[] flowRates = null, byte waterType = 1, byte rainType = 0)
        {
            _cell = cell;
            return new LiquidField(this, SizeX, SizeZ, cell, Highest() + 100f, flowRates, waterType, rainType);
        }

        private float _cell = 0.5f;

        public float Height(int x, int z) => _height[z * SizeX + x];

        /// <summary>Moves the ground of a column. Tell the field: <c>field.MarkColumnsDirty(x, z, x, z)</c> (one call for a whole box of them).</summary>
        public void SetHeight(int x, int z, float height) => _height[z * SizeX + x] = height;

        /// <summary>What the ground of a column is made of (<see cref="LiquidSpans.Kind"/>). Tell the field: <c>field.MarkColumnDirty(x, z)</c>.</summary>
        public void SetKind(int x, int z, byte kind) => _kind[z * SizeX + x] = kind;

        public float Highest()
        {
            var top = float.MinValue;
            for (var i = 0; i < _height.Length; i++) top = Mathf.Max(top, _height[i]);
            return top;
        }

        public int Reach => 0;

        public void BuildSpans(NativeArray<int> columns, LiquidSpans spans, bool initial)
        {
            new SpansJob { Columns = columns, Height = _height, KindOf = _kind, Count = spans.Count, Kind = spans.Kind, Floor = spans.Floor, Ceil = spans.Ceil }
                .Schedule(columns.Length, 256).Complete();
        }

        public bool FollowGround(NativeArray<int> columns, LiquidSpans spans) => false;

        public void LiquidChanged(NativeArray<int> columns, LiquidSpans spans)
        {
        }

        /// <summary>The ground runs straight from one column's height to the next one's.</summary>
        public void Trace(NativeArray<LiquidLip> lips, NativeArray<float> reach)
        {
            for (var i = 0; i < lips.Length; i++)
            for (var k = 0; k < LiquidFace.Samples; k++)
                reach[i * LiquidFace.Samples + k] = k / (LiquidFace.Samples - 1f) * _cell;
        }

        /// <summary>The ground is the mesh through its columns' heights, two triangles a cell.</summary>
        public void Distance(NativeArray<float3> points, NativeArray<float> distance, int count)
        {
            new DistanceJob { Points = points, Height = _height, SizeX = SizeX, SizeZ = SizeZ, Cell = _cell, Distance = distance }.Schedule(count, 256).Complete();
        }

        [BurstCompile]
        private struct DistanceJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> Points;
            [ReadOnly] public NativeArray<float> Height;
            public int SizeX, SizeZ;
            public float Cell;
            [WriteOnly] public NativeArray<float> Distance;

            // The nearest of the triangles round the point (each cell is two, split from its +x corner to its +z one). Told from the
            // slope of its own cell alone it jumped at the foot of a ledge, and the water on the wall broke there along a level line.
            public void Execute(int i)
            {
                var p = Points[i];
                var last = new int2(SizeX, SizeZ) - 2;
                var g = math.clamp(p.xz / Cell, 0f, new float2(SizeX, SizeZ) - 1.001f);
                var c = math.min((int2)g, last);
                var f = g - c;
                Corners(c, out var a, out var b, out var d, out var e);
                var h = f.x + f.y <= 1f ? a + (b - a) * f.x + (d - a) * f.y : e + (d - e) * (1f - f.x) + (b - e) * (1f - f.y);
                var by = math.clamp((int)math.ceil(Far / Cell), 1, 4);
                var near = Far * Far;
                int2 lo = math.max(c - by, 0), hi = math.min(c + by, last);
                for (var z = lo.y; z <= hi.y; z++)
                for (var x = lo.x; x <= hi.x; x++)
                {
                    Corners(new int2(x, z), out a, out b, out d, out e);
                    // (no nearer than its box)
                    float3 min = new float3(x * Cell, math.min(math.min(a, b), math.min(d, e)), z * Cell), max = new float3((x + 1) * Cell, math.max(math.max(a, b), math.max(d, e)), (z + 1) * Cell);
                    if (math.distancesq(p, math.clamp(p, min, max)) >= near) continue;
                    float3 pb = new float3(max.x, b, min.z), pd = new float3(min.x, d, max.z);
                    near = math.min(near, math.min(Off(p, new float3(min.x, a, min.z), pb, pd), Off(p, new float3(max.x, e, max.z), pb, pd)));
                }

                Distance[i] = p.y >= h ? math.sqrt(near) : -math.sqrt(near);
            }

            private const float Far = 0.6f; // past it only the sign matters

            private void Corners(int2 c, out float a, out float b, out float d, out float e)
            {
                var k = c.y * SizeX + c.x;
                a = Height[k];
                b = Height[k + 1];
                d = Height[k + SizeX];
                e = Height[k + SizeX + 1];
            }

            /// <summary>How far a point is from a triangle, squared.</summary>
            private static float Off(float3 p, float3 a, float3 b, float3 c)
            {
                float3 ab = b - a, bc = c - b, ca = a - c, pa = p - a, pb = p - b, pc = p - c, n = math.cross(ab, ca);
                if (math.dot(math.cross(ab, n), pa) >= 0f && math.dot(math.cross(bc, n), pb) >= 0f && math.dot(math.cross(ca, n), pc) >= 0f)
                    return math.dot(n, pa) * math.dot(n, pa) / math.lengthsq(n);
                return math.min(math.min(Edge(ab, pa), Edge(bc, pb)), Edge(ca, pc));
            }

            private static float Edge(float3 e, float3 p) => math.lengthsq(e * math.saturate(math.dot(e, p) / math.lengthsq(e)) - p);
        }

        public void Dispose()
        {
            if (!_height.IsCreated) return;
            _height.Dispose();
            _kind.Dispose();
        }

        [BurstCompile]
        private struct SpansJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Columns;
            [ReadOnly] public NativeArray<float> Height;
            [ReadOnly] public NativeArray<byte> KindOf;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Count, Kind;
            [NativeDisableParallelForRestriction] public NativeArray<float> Floor, Ceil;

            public void Execute(int index)
            {
                var c = Columns[index];
                var s = c * LiquidField.MaxSpans;
                Count[c] = 1;
                Floor[s] = Height[c];
                Ceil[s] = LiquidMath.Sky;
                Kind[s] = KindOf[c];
            }
        }
    }
}
