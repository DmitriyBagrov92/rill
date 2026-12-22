using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace Rill
{
    /// <summary>
    /// Plain ground for a <see cref="LiquidField"/>: one height per column, everything above it open to the sky — a
    /// landscape, a Unity terrain, a height map. Change a height with <see cref="SetHeight"/> and tell the field
    /// (<see cref="LiquidField.MarkColumnsDirty"/>): ground raised under a pool lifts its water.
    /// </summary>
    public sealed class HeightGround : ILiquidGround, ILiquidFace, IDisposable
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
