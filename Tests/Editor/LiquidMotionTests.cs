using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Rill.Tests
{
    /// <summary>
    /// Water that moves: it keeps its way when the ground under it changes, a blast throws it up and all of it comes back,
    /// a fall runs down the face of its ledge, and waves are drawn as curves, not facets.
    /// </summary>
    public class LiquidMotionTests
    {
        private const byte Water = 1, Oil = 2, Rain = 3;
        private const float Cell = 0.5f;
        private static readonly float[] Rates = { 1f, 0.3f, 1f };

        private static float Energy(LiquidField f)
        {
            var e = 0f;
            for (var s = 0; s < f.Depth.Length; s++) e += f.Depth[s] * math.lengthsq(f.Velocity[s]);
            return e;
        }

        // ------------------------------------------------------------------ the ground moves, the water goes on

        /// <summary>
        /// The same water twice, once with the ground under it rebuilt every few ticks to the very same heights (what falling
        /// clods and settling soil do to it for seconds after a blast): it must run on as if nothing had been touched.
        /// </summary>
        [TestCase("stream")]
        [TestCase("pond")]
        [TestCase("breach")]
        public void WaterKeepsItsWay_WhileTheGroundUnderItIsRebuilt(string what)
        {
            float Run(bool edits)
            {
                float H(int x, int z) => what switch
                {
                    "stream" => 6f - x * 0.06f + Mathf.Abs(z - 7.5f) * 0.4f,
                    _ => x == 0 || z == 0 || x == 47 || z == 15 ? 6f : 1f,
                };
                using var g = new HeightGround(48, 16, H);
                using var f = g.Field(Cell, Rates, Water, Rain);
                if (what == "pond")
                    for (var z = 1; z < 15; z++) for (var x = 1; x < 47; x++) f.Add(x, z, 1.1f, Water, (0.8f + 0.012f * x) * Cell * Cell);
                if (what == "breach")
                    for (var z = 1; z < 15; z++) for (var x = 1; x < 12; x++) f.Add(x, z, 1.1f, Water, 2f * Cell * Cell);
                var ticks = what == "stream" ? 600 : what == "pond" ? 150 : 90;
                for (var t = 0; t < ticks; t++)
                {
                    if (what == "stream") for (var z = 6; z <= 9; z++) f.Add(2, z, H(2, z) + 0.01f, Water, 0.02f / LiquidField.TickRate);
                    if (edits && t % 6 == 0) f.MarkColumnsDirty(10, 0, 36, 15);
                    f.StepTicks(1, 0f);
                }

                return Energy(f);
            }

            float still = Run(false), touched = Run(true);
            Assert.Greater(still, 0.01f, "it moves");
            Assert.That(touched, Is.EqualTo(still).Within(still * 0.05f), $"energy {still:0.000} untouched, {touched:0.000} with the ground rebuilt ten times a second");
        }

        [Test]
        public void AGapThatCloses_TakesItsFlowWithIt()
        {
            using var g = new HeightGround(32, 8, (x, z) => x == 0 || z == 0 || x == 31 || z == 7 ? 6f : 1f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            for (var z = 1; z < 7; z++) for (var x = 1; x < 12; x++) f.Add(x, z, 1.1f, Water, 1.5f * Cell * Cell);
            f.StepTicks(40, 0f);
            var lifted = 0f; // the water the wall comes up through is carried up on it and runs off, either way
            for (var z = 1; z < 7; z++)
            {
                lifted += f.Depth[f.Column(14, z) * LiquidField.MaxSpans];
                g.SetHeight(14, z, 6f); // a wall across the flood
            }

            f.MarkColumnsDirty(14, 1, 14, 6);
            f.StepTicks(1, 0f);
            float Beyond()
            {
                var v = 0f;
                for (var z = 1; z < 7; z++) for (var x = 15; x < 31; x++) v += f.Depth[f.Column(x, z) * LiquidField.MaxSpans];
                return v;
            }

            var then = Beyond();
            f.StepTicks(300, 0f);
            Assert.LessOrEqual(Beyond(), then + lifted, "nothing goes through the new wall but what it lifted");
        }

        // ------------------------------------------------------------------ splashes

        [TestCase(20, 1.2f)]
        [TestCase(12, 1.2f)]
        [TestCase(8, 2.5f)]
        public void ABlast_ThrowsTheWaterOutward_AndAllOfItComesBack(int x, float y)
        {
            // A pond from column 11 to 30 (at its middle, at its bank, from the ground beside it).
            using var g = new HeightGround(40, 40, (cx, cz) => cx > 10 && cx < 31 && cz > 10 && cz < 31 ? 1f : 3.2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            for (var z = 11; z < 31; z++) for (var cx = 11; cx < 31; cx++) f.Add(cx, z, 1.1f, Water, 1.8f * Cell * Cell);
            f.StepTicks(5, 0f);
            var was = f.TotalVolume();
            var at = new float3(x * Cell, y, 20 * Cell);
            var thrown = f.Blast(at, 2.5f, 9f);
            Assert.Greater(thrown, 0.1f, "water goes up");
            Assert.Greater(f.DropCount, 10);
            Assert.That(f.TotalVolume() + f.AirborneVolume, Is.EqualTo(was).Within(was * 1e-4f), "what is in the air is what left the pond");
            f.StepTicks(2, 0f);
            float outward = 0f, weight = 0f;
            for (var z = 11; z < 31; z++)
            for (var cx = 11; cx < 31; cx++)
            {
                var s = f.Column(cx, z) * LiquidField.MaxSpans;
                var off = new float2(cx, z) * Cell - at.xz;
                var r = math.length(off);
                if (r < 0.6f || r > 4f) continue;
                outward += math.dot(f.Velocity[s], off / r) * f.Depth[s];
                weight += f.Depth[s];
            }

            Assert.Greater(outward / weight, 0.3f, "the water round it is driven away from it");
            f.StepTicks(60 * 6, 0f);
            Assert.AreEqual(0, f.DropCount, "everything has come down");
            Assert.That(f.TotalVolume(), Is.EqualTo(was).Within(was * 2e-3f), "and nothing is lost but films that dried on the bank");
            f.EvaporationMetersPerMinute = 0.01f; // the sun dries the films on the bank (they would trickle for minutes)
            f.StepTicks(60 * 90, 0f);
            f.EvaporationMetersPerMinute = 0f;
            f.StepTicks(60 * 60, 0f);
            Assert.AreEqual(0, f.ActiveCount, "the pond comes to rest");
        }

        [Test]
        public void ASluggishLiquid_HeavesWhereWaterSplashes()
        {
            float Highest(byte type)
            {
                using var g = new HeightGround(24, 24, (x, z) => x > 3 && x < 20 && z > 3 && z < 20 ? 1f : 3.2f);
                using var f = g.Field(Cell, new[] { 1f, 0.1f, 1f }, Water, Rain);
                for (var z = 4; z < 20; z++) for (var x = 4; x < 20; x++) f.Add(x, z, 1.1f, type, 1f * Cell * Cell);
                f.Blast(new float3(6f, 1.2f, 6f), 2f, 9f);
                var top = 0f;
                for (var t = 0; t < 60; t++)
                {
                    f.StepTicks(1, 0f);
                    for (var i = 0; i < f.DropCount; i++) top = Mathf.Max(top, f.Drops[i].Position.y);
                }

                return top - 2f;
            }

            Assert.Less(Highest(Oil), Highest(Water) * 0.4f);
        }

        [TestCase(2)]
        [TestCase(20)]
        [TestCase(45)]
        public void LandedForASave_ASplashLosesNothing(int ticks)
        {
            using var g = new HeightGround(32, 32, (x, z) => x > 5 && x < 26 && z > 5 && z < 26 ? 1f : 3.2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            for (var z = 6; z < 26; z++) for (var x = 6; x < 26; x++) f.Add(x, z, 1.1f, Water, 1.5f * Cell * Cell);
            var was = f.TotalVolume();
            f.Blast(new float3(8f, 1.2f, 8f), 2.5f, 9f);
            f.StepTicks(ticks, 0f);
            Assert.Greater(f.DropCount, 0, "some of it is still in the air");
            f.LandDrops();
            Assert.AreEqual(0, f.DropCount);
            Assert.That(f.TotalVolume(), Is.EqualTo(was).Within(was * 1e-3f));
        }

        // ------------------------------------------------------------------ falls

        private sealed class Cliff : ILiquidFace
        {
            public Func<float, float> Reach;

            public void Trace(NativeArray<LiquidLip> lips, NativeArray<float> reach)
            {
                for (var i = 0; i < lips.Length; i++)
                for (var k = 0; k < LiquidFace.Samples; k++)
                    reach[i * LiquidFace.Samples + k] = Reach(math.lerp(lips[i].Top, lips[i].Bottom, k / (LiquidFace.Samples - 1f)));
            }
        }

        private static float Face(string cliff, float y) => cliff switch
        {
            "sheer" => 0.25f,
            "sloped" => Mathf.Lerp(0.45f, 0.1f, y / 3f),
            _ => y < 1.5f ? 0.42f : 0.15f, // a ledge sticking out half-way down
        };

        /// <summary>A terrace 3 m over a floor, <paramref name="flow"/> m³/s going over each metre of its lip: how far each
        /// drawn point of the fall stands off the cliff (m), under the rounding of the lip.</summary>
        private static List<float> Gaps(string cliff, float flow)
        {
            using var g = new HeightGround(32, 14, (x, z) => x < 14 ? 3f + (13 - x) * 0.02f : 0f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Face = new Cliff { Reach = y => Face(cliff, y) };
            for (var t = 0; t < 60 * 15; t++)
            {
                for (var z = 0; z < 14; z++) f.Add(3, z, g.Height(3, z) + 0.01f, Water, flow * Cell / LiquidField.TickRate);
                f.StepTicks(1, 0f);
            }

            f.TraceFaces();
            var gaps = new List<float>();
            foreach (var v in Mesh(f, 16, 1).Vertices)
                if (v.Edge.y > 1.5f && v.Position.y < 2.8f) gaps.Add(v.Position.x - 13 * Cell - Face(cliff, v.Position.y));
            return gaps;
        }

        [TestCase("sheer")]
        [TestCase("sloped")]
        [TestCase("ledge")]
        public void ALittleWater_RunsDownTheFace_NotInTheAir_NorInTheRock(string cliff)
        {
            var gaps = Gaps(cliff, 0.012f);
            Assert.Greater(gaps.Count, 20, "a fall is drawn");
            // (Over an edge it is off the rock for a hand's breadth.)
            var off = 0;
            foreach (var gap in gaps)
            {
                Assert.Greater(gap, -0.02f, "never in the rock");
                if (gap > 0.1f) off++;
            }

            Assert.LessOrEqual(off, gaps.Count / 6, "it lies on the face");
        }

        [Test]
        public void TheMoreWater_TheFartherItLeaps()
        {
            float Far(float flow) => Mathf.Max(Gaps("sheer", flow).ToArray());
            float little = Far(0.012f), more = Far(0.09f), much = Far(0.25f);
            Assert.Less(little, 0.1f);
            Assert.Greater(more, little);
            Assert.Greater(much, more);
            Assert.Greater(much, 0.2f, "a full stream is thrown clear of the rock");
        }

        // ------------------------------------------------------------------ waves

        private sealed class Drawn
        {
            public readonly List<LiquidVertex> Vertices = new List<LiquidVertex>();
            public readonly List<int> Triangles = new List<int>();
        }

        private static Drawn Mesh(LiquidField f, int chunk, int smooth)
        {
            var list = new List<int3>();
            for (var oy = -chunk; oy < 32; oy += chunk)
            for (var oz = 0; oz < f.SizeZ; oz += chunk)
            for (var ox = 0; ox < f.SizeX; ox += chunk)
                list.Add(new int3(ox, oy, oz));
            var origins = new NativeArray<int3>(list.ToArray(), Allocator.TempJob);
            var counts = new NativeArray<int>(list.Count, Allocator.TempJob);
            var bounds = new NativeArray<float3x2>(list.Count, Allocator.TempJob);
            var data = UnityEngine.Mesh.AllocateWritableMeshData(list.Count);
            new LiquidSheetJob
            {
                Faces = f.Faces, Smooth = smooth,
                Count = f.Count, Type = f.Type, Floor = f.Floor, Ceil = f.Ceil, Depth = f.Depth, Mud = f.Mud, Vel = f.Velocity,
                Flux = f.Flux, Target = f.Target, ChunkOrigins = origins, SizeX = f.SizeX, SizeZ = f.SizeZ, ChunkSize = chunk,
                VoxelSize = f.Cell, Water = f.WaterType, Rain = f.RainType, Output = data, IndexCounts = counts, Bounds = bounds,
            }.Schedule(list.Count, 1).Complete();
            var drawn = new Drawn();
            for (var i = 0; i < list.Count; i++)
            {
                var verts = data[i].GetVertexData<LiquidVertex>();
                var tris = data[i].GetIndexData<int>();
                var first = drawn.Vertices.Count;
                for (var k = 0; k < verts.Length; k++)
                {
                    var v = verts[k];
                    v.Position += (float3)list[i] * f.Cell;
                    drawn.Vertices.Add(v);
                }

                for (var k = 0; k < counts[i]; k++) drawn.Triangles.Add(first + tris[k]);
            }

            data.Dispose();
            origins.Dispose();
            counts.Dispose();
            bounds.Dispose();
            return drawn;
        }

        /// <summary>A walled pond, 2 m deep, with waves standing on it: rollers along x, the same aslant, one hump in still water.</summary>
        private static LiquidField Waves(string what, out HeightGround g)
        {
            g = new HeightGround(40, 40, (x, z) => x > 3 && x < 36 && z > 3 && z < 36 ? 1f : 5f);
            var f = g.Field(Cell, Rates, Water, Rain);
            for (var z = 4; z < 36; z++)
            for (var x = 4; x < 36; x++)
            {
                var h = what switch
                {
                    "rollers" => 0.2f * Mathf.Cos(x * 2f * Mathf.PI / 7f),
                    "aslant" => 0.2f * Mathf.Cos((x + z) * 2f * Mathf.PI / 9f),
                    _ => 0.5f * Mathf.Exp(-(new Vector2(x - 16f, z - 16f).sqrMagnitude) / 6f), // on a corner of four chunks
                };
                f.Add(x, z, 1.1f, Water, (2f + h) * Cell * Cell);
            }

            return f;
        }

        private static long Key(float3 p) => ((long)math.round(p.x * 500f) & 0xFFFFF) << 40 | ((long)math.round(p.y * 500f) & 0xFFFFF) << 20 | ((long)math.round(p.z * 500f) & 0xFFFFF);

        private static Dictionary<(long, long), List<int>> Edges(Drawn d)
        {
            var edges = new Dictionary<(long, long), List<int>>();
            for (var t = 0; t < d.Triangles.Count; t += 3)
            for (var k = 0; k < 3; k++)
            {
                long a = Key(d.Vertices[d.Triangles[t + k]].Position), b = Key(d.Vertices[d.Triangles[t + (k + 1) % 3]].Position);
                if (a == b) continue;
                var key = a < b ? (a, b) : (b, a);
                if (!edges.TryGetValue(key, out var list)) edges[key] = list = new List<int>();
                list.Add(t);
            }

            return edges;
        }

        private static bool Inside(float3 p) => p.x > 5 * Cell && p.x < 34 * Cell && p.z > 5 * Cell && p.z < 34 * Cell;

        /// <summary>The sharpest fold (degrees) between two triangles of the open water.</summary>
        private static float Fold(Drawn d)
        {
            Vector3 Normal(int t)
            {
                Vector3 a = d.Vertices[d.Triangles[t]].Position, b = d.Vertices[d.Triangles[t + 1]].Position, c = d.Vertices[d.Triangles[t + 2]].Position;
                return Vector3.Cross(b - a, c - a).normalized;
            }

            var worst = 0f;
            foreach (var e in Edges(d))
                if (e.Value.Count == 2 && Inside(d.Vertices[d.Triangles[e.Value[0]]].Position)) worst = Mathf.Max(worst, Vector3.Angle(Normal(e.Value[0]), Normal(e.Value[1])));
            return worst;
        }

        [TestCase("rollers")]
        [TestCase("aslant")]
        [TestCase("hump")]
        public void AWave_IsDrawnAsACurve_NotAsFacets(string what)
        {
            using var f = Waves(what, out var g);
            using var ground = g;
            float flat = Fold(Mesh(f, 16, 1)), curved = Fold(Mesh(f, 16, 4));
            Assert.Greater(flat, 10f, "drawn from column to column it folds");
            Assert.Less(curved, flat * 0.5f, $"sharpest fold {flat:0.0}° straight, {curved:0.0}° curved");
        }

        [Test]
        public void TheCurvedSheet_HasNoCracks([Values("rollers", "aslant", "hump")] string what, [Values(2, 3, 4)] int steps)
        {
            using var f = Waves(what, out var g);
            using var ground = g;
            var d = Mesh(f, 16, steps);
            var open = 0;
            foreach (var e in Edges(d))
            {
                var t = e.Value[0];
                if (e.Value.Count != 2 && Inside(d.Vertices[d.Triangles[t]].Position) && Inside(d.Vertices[d.Triangles[t + 1]].Position) && Inside(d.Vertices[d.Triangles[t + 2]].Position)) open++;
            }

            Assert.AreEqual(0, open, "every edge of the open water is shared by two triangles, fine blocks beside coarse ones too");
        }

        [Test]
        public void StillWater_KeepsItsCoarseMesh()
        {
            using var g = new HeightGround(40, 40, (x, z) => x > 3 && x < 36 && z > 3 && z < 36 ? 1f : 5f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            for (var z = 4; z < 36; z++) for (var x = 4; x < 36; x++) f.Add(x, z, 1.1f, Water, 2f * Cell * Cell);
            Assert.AreEqual(Mesh(f, 16, 1).Triangles.Count, Mesh(f, 16, 4).Triangles.Count);
        }
    }
}
