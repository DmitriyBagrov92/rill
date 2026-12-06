using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace Rill
{
    /// <summary>
    /// Ground made of blocks, for a <see cref="LiquidField"/>: a grid of cells, each solid or open — so it can have
    /// pits with overhangs, tunnels, caves, pockets: every run of open cells in a column is a gap the liquid can be
    /// in. Change a cell with <see cref="Set"/> and tell the field (<see cref="LiquidField.MarkColumnsDirty"/>).
    /// </summary>
    public sealed class BlockGround : ILiquidGround, IDisposable
    {
        private NativeArray<byte> _solid, _kind;
        private readonly float _blockHeight;

        public int SizeX { get; }
        public int SizeY { get; }
        public int SizeZ { get; }

        /// <param name="blockHeight">Height of a block (m).</param>
        /// <param name="solid">Whether block (x, y, z) is ground; none = all open (the grid's bottom is a floor).</param>
        /// <param name="kind">What the ground of column (x, z) is made of, for rain soaking in (<see cref="LiquidSpans.Kind"/>); none = sealed.</param>
        public BlockGround(int sizeX, int sizeY, int sizeZ, float blockHeight, Func<int, int, int, bool> solid = null, Func<int, int, byte> kind = null)
        {
            SizeX = sizeX;
            SizeY = sizeY;
            SizeZ = sizeZ;
            _blockHeight = blockHeight;
            _solid = new NativeArray<byte>(sizeX * sizeY * sizeZ, Allocator.Persistent);
            _kind = new NativeArray<byte>(sizeX * sizeZ, Allocator.Persistent);
            for (var z = 0; z < sizeZ; z++)
            for (var x = 0; x < sizeX; x++)
            {
                if (kind != null) _kind[z * sizeX + x] = kind(x, z);
                for (var y = 0; y < sizeY && solid != null; y++) _solid[Index(x, y, z)] = (byte)(solid(x, y, z) ? 1 : 0);
            }
        }

        /// <summary>A field of liquid over this ground: columns <paramref name="cell"/> metres a side.</summary>
        public LiquidField Field(float cell, float[] flowRates = null, byte waterType = 1, byte rainType = 0) =>
            new LiquidField(this, SizeX, SizeZ, cell, SizeY * _blockHeight, flowRates, waterType, rainType);

        private int Index(int x, int y, int z) => (y * SizeZ + z) * SizeX + x;

        public bool Solid(int x, int y, int z) => _solid[Index(x, y, z)] != 0;

        /// <summary>Makes a block ground or open. Tell the field: <c>field.MarkColumnsDirty(x, z, x, z)</c> (one call for a whole box of them).</summary>
        public void Set(int x, int y, int z, bool solid) => _solid[Index(x, y, z)] = (byte)(solid ? 1 : 0);

        /// <summary>What the ground of a column is made of (<see cref="LiquidSpans.Kind"/>). Tell the field: <c>field.MarkColumnDirty(x, z)</c>.</summary>
        public void SetKind(int x, int z, byte kind) => _kind[z * SizeX + x] = kind;

        public int Reach => 0;

        public void BuildSpans(NativeArray<int> columns, LiquidSpans spans, bool initial)
        {
            new SpansJob
            {
                Columns = columns, Solid = _solid, KindOf = _kind, Count = spans.Count, Kind = spans.Kind, Floor = spans.Floor, Ceil = spans.Ceil,
                SizeX = SizeX, SizeY = SizeY, SizeZ = SizeZ, BlockHeight = _blockHeight,
            }.Schedule(columns.Length, 64).Complete();
        }

        public bool FollowGround(NativeArray<int> columns, LiquidSpans spans) => false;

        public void LiquidChanged(NativeArray<int> columns, LiquidSpans spans)
        {
        }

        public void Dispose()
        {
            if (!_solid.IsCreated) return;
            _solid.Dispose();
            _kind.Dispose();
        }

        [BurstCompile]
        private struct SpansJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Columns;
            [ReadOnly] public NativeArray<byte> Solid, KindOf;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Count, Kind;
            [NativeDisableParallelForRestriction] public NativeArray<float> Floor, Ceil;
            public int SizeX, SizeY, SizeZ;
            public float BlockHeight;

            public void Execute(int index)
            {
                const int ms = LiquidField.MaxSpans;
                var c = Columns[index];
                int x = c % SizeX, z = c / SizeX;
                var n = 0;
                var y = 0;
                while (y < SizeY)
                {
                    if (Solid[(y * SizeZ + z) * SizeX + x] != 0)
                    {
                        y++;
                        continue;
                    }

                    var a = y;
                    while (y < SizeY && Solid[(y * SizeZ + z) * SizeX + x] == 0) y++;
                    // More gaps than spans: the highest takes the last span, so the open sky always has one.
                    var s = c * ms + (n >= ms ? ms - 1 : n);
                    Floor[s] = a * BlockHeight;
                    Ceil[s] = y == SizeY ? LiquidMath.Sky : y * BlockHeight;
                    Kind[s] = KindOf[c];
                    if (n < ms) n++;
                }

                Count[c] = (byte)n;
            }
        }
    }
}
