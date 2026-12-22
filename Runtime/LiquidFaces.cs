using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Rill
{
    /// <summary>
    /// A host's ground that can say where its face is between two columns: water going over a ledge then runs down that face
    /// (<see cref="LiquidField.Face"/>). Without it a fall is thrown clear of the ledge.
    /// </summary>
    public interface ILiquidFace
    {
        /// <summary>
        /// For each lip and each of <see cref="LiquidFace.Samples"/> heights evenly from its Top down to its Bottom: how far
        /// (m) from its From along its Dir the ground reaches at that height (<paramref name="reach"/>[lip · Samples + k]).
        /// </summary>
        void Trace(NativeArray<LiquidLip> lips, NativeArray<float> reach);
    }

    /// <summary>A ledge between two neighbouring columns (grid-local metres).</summary>
    public struct LiquidLip
    {
        /// <summary>The upper column's centre (x, z), and the way to the lower one's.</summary>
        public float2 From, Dir;
        public float Top, Bottom;
        /// <summary>Upper column · 4 + direction.</summary>
        public int Key;
    }

    /// <summary>The face of the ground under one lip: how far it reaches out at each height.</summary>
    public struct LiquidFace
    {
        public const int Samples = 28;
        public float Top, Bottom;
        public FixedList64Bytes<half> Reach;

        public float At(float y)
        {
            var t = math.saturate((Top - y) / math.max(Top - Bottom, 1e-3f)) * (Samples - 1);
            var i = math.min((int)t, Samples - 2);
            return math.lerp(Reach[i], Reach[i + 1], t - i);
        }
    }

    /// <summary>Lists the ledges water goes over now whose face is not known yet.</summary>
    [BurstCompile]
    public struct LiquidLipJob : IJob
    {
        [ReadOnly] public NativeArray<int> Columns;
        [ReadOnly] public NativeArray<byte> Count;
        [ReadOnly] public NativeArray<float> Floor, Ceil, Depth;
        [ReadOnly] public NativeArray<float4> Flux;
        [ReadOnly] public NativeArray<int4> Target;
        [ReadOnly] public NativeParallelHashMap<int, LiquidFace> Known;
        public NativeList<LiquidLip> Lips;
        public int SizeX;
        public float Cell;

        public void Execute()
        {
            const int ms = LiquidField.MaxSpans;
            for (var i = 0; i < Columns.Length; i++)
            {
                var c = Columns[i];
                var s = c * ms + Count[c] - 1;
                if (Count[c] == 0 || Depth[s] <= LiquidField.WetDepth || Ceil[s] < LiquidMath.Sky * 0.5f) continue;
                for (var d = 0; d < 4; d++)
                {
                    var t = Target[s][d];
                    if (t < 0 || Flux[s][d] < LiquidTuning.MinTrickle) continue;
                    if (Floor[t] > Floor[s] - LiquidTuning.JoinDrop || LiquidMath.OneSheet(Floor[s], Depth[s], Floor[t], Depth[t], LiquidTuning.JoinDrop)) continue;
                    var key = c * 4 + d;
                    if (Known.ContainsKey(key)) continue;
                    Lips.Add(new LiquidLip
                    {
                        From = new float2(c % SizeX, c / SizeX) * Cell, Dir = new float2(LiquidMath.Dx(d), LiquidMath.Dz(d)), Top = Floor[s],
                        Bottom = Floor[t], Key = key,
                    });
                }
            }
        }
    }

    public sealed partial class LiquidField
    {
        private NativeParallelHashMap<int, LiquidFace> _faces;
        private NativeList<LiquidLip> _lips;

        /// <summary>Who knows the ground's faces (by default the ground itself, if it does).</summary>
        public ILiquidFace Face { get; set; }

        /// <summary>The faces falls run down, by lip (upper column · 4 + direction): <see cref="LiquidSheetJob.Faces"/>.</summary>
        public NativeParallelHashMap<int, LiquidFace> Faces
        {
            get
            {
                if (!_faces.IsCreated) _faces = new NativeParallelHashMap<int, LiquidFace>(64, Allocator.Persistent);
                return _faces;
            }
        }

        /// <summary>Looks at the ground under the ledges water has begun to go over. Call it before meshing (<see cref="LiquidSheetJob"/>).</summary>
        public void TraceFaces()
        {
            if (Face == null || _active.Length == 0) return;
            if (!_lips.IsCreated) _lips = new NativeList<LiquidLip>(64, Allocator.Persistent);
            _lips.Clear();
            var known = Faces;
            new LiquidLipJob
            {
                Columns = _active.AsArray(), Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Flux = _flux, Target = _target,
                Known = known, Lips = _lips, SizeX = _sx, Cell = _vs,
            }.Run();
            if (_lips.Length == 0) return;
            var reach = new NativeArray<float>(_lips.Length * LiquidFace.Samples, Allocator.TempJob);
            Face.Trace(_lips.AsArray(), reach);
            for (var i = 0; i < _lips.Length; i++)
            {
                var f = new LiquidFace { Top = _lips[i].Top, Bottom = _lips[i].Bottom };
                for (var k = 0; k < LiquidFace.Samples; k++) f.Reach.Add((half)reach[i * LiquidFace.Samples + k]);
                known.TryAdd(_lips[i].Key, f);
            }

            reach.Dispose();
        }

        private void ForgetFaces(int column)
        {
            if (!_faces.IsCreated || _faces.IsEmpty) return;
            // (The face of a lip is also shaped by the ground of the column below it.)
            for (var d = 0; d < 4; d++)
            {
                _faces.Remove(column * 4 + d);
                int x = column % _sx + LiquidMath.Dx(d), z = column / _sx + LiquidMath.Dz(d);
                if (x >= 0 && z >= 0 && x < _sx && z < _sz) _faces.Remove(Column(x, z) * 4 + (d ^ 1));
            }
        }
    }
}
