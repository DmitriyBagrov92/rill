using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Rill.Tests
{
    /// <summary>
    /// Water running down steep ground: it lies on that ground all the way, a trickle doesn't blink, the sheet gives way only
    /// where a run has taken over, and a steady fall is not worked out again.
    /// </summary>
    public class LiquidRunsTests
    {
        private const byte Water = 1, Oil = 2, Rain = 3;
        private const float Cell = 0.5f, Dt = 1f / 60f;
        private const int W = 48, D = 24;
        private static readonly float[] Rates = { 1f, 0.3f, 1f };
        private static readonly string[] Shapes = { "bank", "ledge", "gully" };

        /// <summary>Down along x, from 9 m to a basin at 2 m: an even bank, a sheer ledge, a winding gully with steps.</summary>
        private static float Ground(string shape, int x, int z)
        {
            if (x == 0 || z == 0 || x == W - 1 || z == D - 1) return 12f;
            var t = (x - 12) * Cell;
            var bend = 11.5f + (shape == "gully" ? 3f * Mathf.Sin(x * 0.35f) : 0f);
            var side = Mathf.Min(Mathf.Abs(z - bend) * 0.25f, 2f);
            return shape switch
            {
                "bank" => Mathf.Clamp(9f - Mathf.Max(t, 0f) * 1.3f, 2f, 9f) + (t < 5.5f ? side : 0f),
                "ledge" => (t < 0f ? 9f : t < 0.4f ? 6f : 2f) + (t < 0.4f ? side : 0f),
                _ => Mathf.Clamp(9f - Mathf.Floor(Mathf.Max(t, 0f)) * 1.4f, 2f, 9f) + (t < 5f ? side * 1.5f : 0f),
            };
        }

        private sealed class Scene : System.IDisposable
        {
            public readonly HeightGround Ground;
            public readonly LiquidField Field;
            public readonly LiquidRuns Runs;
            public Vector3 Eye = new Vector3(10.1f, 8f, 6.1f);
            private readonly byte _type;
            public int From = 4;

            public Scene(string shape, byte type = Water, ILiquidShape by = null)
            {
                _type = type;
                Ground = new HeightGround(W, D, (x, z) => LiquidRunsTests.Ground(shape, x, z));
                Field = Ground.Field(Cell, Rates, Water, Rain);
                Runs = new LiquidRuns(Field, Vector3.zero, by);
            }

            public void Pour(float seconds, float litres, System.Action<int> each = null, float pulse = 0f)
            {
                for (var t = 0; t < seconds * 60f; t++)
                {
                    each?.Invoke(t);
                    for (var z = 10; z <= 13; z++) Field.Add(From, z, Ground.Height(From, z) + 0.01f, _type, litres * 0.001f / 4f * Dt * (1f + pulse * Mathf.Sin(t * 0.03f)));
                    Field.StepTicks(1, 0f);
                }
            }

            public void Dispose()
            {
                Runs.Dispose();
                Field.Dispose();
                Ground.Dispose();
            }
        }

        private static float Off(HeightGround g, IReadOnlyList<float3> points, float quantile)
        {
            using var p = new NativeArray<float3>(points.ToArray(), Allocator.TempJob);
            using var d = new NativeArray<float>(points.Count, Allocator.TempJob);
            g.Distance(p, d, points.Count);
            var all = d.ToArray().Select(Mathf.Abs).OrderBy(v => v).ToArray();
            return all[(int)((all.Length - 1) * quantile)];
        }

        [Test]
        public void ARun_LiesOnTheGround_FromItsLipToTheFoot([ValueSource(nameof(Shapes))] string shape)
        {
            using var s = new Scene(shape);
            s.Pour(20f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            var lanes = s.Runs.Lanes().Where(l => l.Length > 0).ToList();
            Assert.Greater(lanes.Count, 11, "a lip's lanes");
            Assert.Less(Off(s.Ground, lanes.SelectMany(l => l.Select(p => p.P)).ToList(), 0.9f), 0.12f, "m off the ground, nine points in ten");
            Assert.Less(lanes.Min(l => l[l.Length - 1].P.y), 3.2f, "it comes down to the basin");
            Assert.IsTrue(s.Runs.Any);
        }

        [Test]
        public void AllTheGroundUnderARun_IsKnown_OnceItHasSettled([ValueSource(nameof(Shapes))] string shape)
        {
            using var s = new Scene(shape);
            s.Pour(20f, 60f);
            for (var i = 0; i < 240; i++)
            {
                s.Runs.Update(Dt, s.Eye);
                System.Threading.Thread.Sleep(1);
            }

            Assert.IsTrue(s.Runs.Any);
            Assert.AreEqual(0, s.Runs.Unknown, "a brick the water only brushes is looked at too (it was cut off along its side)");
        }

        [Test]
        public void ATrickle_ThatWaversAroundTheLeastFlow_DoesNotBlink([Values(2.6f, 2.8f, 3f)] float litres)
        {
            using var s = new Scene("bank") { From = 11 };
            var total = new List<float>();
            float was = 0f, most = 0f, low = 1f, high = 0f;
            s.Pour(25f, litres, t =>
            {
                s.Runs.Update(Dt, s.Eye);
                most = Mathf.Max(most, s.Runs.Sources.Length);
                if (t < 900) return;
                var now = 0f;
                foreach (var a in s.Runs.Sources) now = Mathf.Max(now, a.Flow);
                low = Mathf.Min(low, now);
                high = Mathf.Max(high, now);
                if (t > 900) total.Add(Mathf.Abs(now - was));
                was = now;
            }, pulse: 1f);
            Assert.Greater(most, 0f, "it runs");
            Assert.Less(total.Max(), 0.0004f, "m³/s drawn from one frame to the next");
            Assert.Less(low, LiquidTuning.RunTrickle, "it wavers under the least flow");
            Assert.Greater(high, LiquidTuning.RunTrickle, "and over it");
        }

        [Test]
        public void TheCurtains_GiveWay_WhereARunHasTakenOver([ValueSource(nameof(Shapes))] string shape)
        {
            using var s = new Scene(shape);
            s.Pour(20f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            foreach (var a in s.Runs.Sources)
            {
                int x = a.Column % W, z = a.Column / W;
                Assert.AreEqual(1f, s.Runs.Hidden(x, z, curtains: true), $"the fall from {x}, {z}");
                Assert.Greater(s.Runs.Hidden(x, z), 0.4f, $"the sheet at {x}, {z}");
            }

            Assert.AreEqual(0f, s.Runs.Hidden(40, 11), "calm water is left alone");
            s.Runs.Within = 0f;
            s.Runs.Update(0f, s.Eye, snap: true);
            Assert.IsFalse(s.Runs.Any, "far from the eye there are none");
            for (var x = 0; x < W; x++) Assert.AreEqual(0f, s.Runs.Hidden(x, 11, curtains: true), "and the curtains are back");
        }

        /// <summary>A wall that falls back under its edge by <see cref="Back"/> metres: water going over it leaves the ground.</summary>
        private sealed class Overhang : ILiquidShape
        {
            public float Back;

            public void Distance(NativeArray<float3> points, NativeArray<float> distance, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var p = points[i];
                    const float edge = 6.2f;
                    var roof = math.max(p.x - edge, p.y - 9f);
                    if (p.y < 8.6f) roof = p.x - (edge - Back);
                    distance[i] = math.min(roof, p.y - 2f);
                }
            }
        }

        [TestCase(1.5f)]
        [TestCase(2.5f)]
        [TestCase(4f)]
        public void WaterThatLeavesTheGround_KeepsItsCurtain(float back)
        {
            using var s = new Scene("ledge", by: new Overhang { Back = back });
            s.Pour(20f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            Assert.Greater(s.Runs.Sources.Length, 0);
            Assert.IsTrue(s.Runs.Lanes().Any(l => l.Count(p => p.Free > 0f) > 5), "it falls free");
            var lip = s.Runs.Sources[0];
            foreach (var a in s.Runs.Sources) if (a.Flow > lip.Flow) lip = a;
            Assert.AreEqual(0f, s.Runs.Hidden(lip.Column % W, lip.Column / W, curtains: true), "nothing else would show it");
        }

        [Test]
        public void ASteadyFall_IsNotFollowedAgain([ValueSource(nameof(Shapes))] string shape)
        {
            using var s = new Scene(shape);
            s.Pour(60f, 60f);
            void Frames(int n) => s.Pour(n * Dt, 60f, _ => { s.Runs.Update(Dt, s.Eye); System.Threading.Thread.Sleep(1); });
            Frames(240);
            var v = s.Runs.Version;
            Frames(120);
            Assert.LessOrEqual(s.Runs.Version - v, 4, "times in two seconds");
        }

        [Test]
        public void WhenTheGroundChanges_TheRunLiesOnTheNewOne([Values(0.4f, 1f, 2f)] float deeper)
        {
            using var s = new Scene("bank");
            s.Pour(20f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            for (var z = 8; z <= 15; z++) for (var x = 15; x <= 18; x++) s.Ground.SetHeight(x, z, Mathf.Max(2f, s.Ground.Height(x, z) - deeper));
            s.Field.MarkColumnsDirty(15, 8, 18, 15);
            s.Runs.GroundChanged(new Vector3(7f, 0f, 3.5f), new Vector3(9.5f, 12f, 8f));
            s.Pour(10f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            var there = s.Runs.Lanes().SelectMany(l => l.Select(p => p.P)).Where(p => p.x > 7.5f && p.x < 9f).ToList();
            Assert.Greater(there.Count, 10);
            Assert.Less(Off(s.Ground, there, 0.8f), 0.2f, "m off the ground as it is now");
        }

        [TestCase(Oil, false)]
        [TestCase(Water, true)]
        [TestCase(Rain, true)]
        public void OnlyWaterRunsThisWay_OilKeepsItsSheet(byte type, bool runs)
        {
            using var s = new Scene("bank", type);
            s.Pour(20f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            Assert.AreEqual(runs, s.Runs.Any);
            if (runs) Assert.AreEqual(type == Rain ? 1f : 0f, s.Runs.Sources[0].Mud, 0.01f, "how muddy it is");
        }

        [Test]
        public void InACloudburst_TheRunsStayWithinTheirRoom([ValueSource(nameof(Shapes))] string shape)
        {
            using var s = new Scene(shape);
            for (var i = 0; i < 600; i++)
            {
                s.Field.StepTicks(1, 2f);
                s.Runs.Update(Dt, s.Eye);
            }

            s.Runs.Update(0f, s.Eye, snap: true);
            Assert.Greater(s.Runs.Sources.Length, 20);
            Assert.LessOrEqual(s.Runs.Sources.Length, 128);
            Assert.AreEqual(s.Runs.Sources.Length, s.Runs.Sources.ToArray().Select(a => a.Column).Distinct().Count());
        }

        /// <summary>A hill with water coming down it on every side: no lip is left to its old curtain, cut off level at both ends.</summary>
        [Test]
        public void InACloudburst_EveryFallNearTheEye_IsARun([Values(10.6f, 11f, 11.3f)] float radius)
        {
            const int n = 88;
            using var ground = new HeightGround(n, n, (x, z) =>
            {
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1) return 12f;
                var out_ = new Vector2(x - n * 0.5f, z - n * 0.5f).magnitude * Cell - radius;
                return out_ < 0f ? 9f - (out_ + radius) * 0.03f : Mathf.Max(8.5f - out_ * 2.2f, 1f);
            });
            using var field = ground.Field(Cell, Rates, Water, Rain);
            using var runs = new LiquidRuns(field, Vector3.zero, ground);
            var eye = new Vector3(n * 0.25f, 12f, n * 0.25f);
            field.StepTicks(500, 3f);
            runs.Update(0f, eye, snap: true);
            int falls = 0, left = 0;
            for (var c = 0; c < n * n; c++)
            {
                if (field.Count[c] == 0 || c % n < 2 || c % n > n - 3 || c / n < 2 || c / n > n - 3) continue; // (not the rim round it all)
                var s = c * LiquidField.MaxSpans + field.Count[c] - 1;
                var pours = 0f;
                for (var d = 0; d < 4; d++)
                {
                    var t = field.Target[s][d];
                    if (t >= 0 && field.Floor[s] + field.Depth[s] - field.Floor[t] - field.Depth[t] > 0.6f) pours += field.Flux[s][d];
                }

                if (pours < 0.002f) continue;
                falls++;
                if (runs.Hidden(c % n, c / n, curtains: true) < 0.9f) left++;
            }

            Assert.Greater(falls, 64, "it comes down on every side");
            Assert.AreEqual(0, left, $"of {falls} falls still drawn as curtains ({runs.Sources.Length} lips followed)");
        }

        [Test]
        public void TheGroundIsWet_UnderARun_AndNotAwayFromIt([ValueSource(nameof(Shapes))] string shape)
        {
            using var s = new Scene(shape);
            s.Pour(20f, 60f);
            s.Runs.Update(0f, s.Eye, snap: true);
            foreach (var a in s.Runs.Sources)
                Assert.AreEqual(Vector2.one, s.Runs.Wet(a.Column % W, a.Column / W), $"under the run from {a.Column % W}, {a.Column / W}");
            Assert.AreEqual(Vector2.zero, s.Runs.Wet(40, 2));
            Assert.AreEqual(Vector2.zero, s.Runs.Wet(6, 20));
            s.Runs.Within = 0f;
            s.Runs.Update(0f, s.Eye, snap: true);
            foreach (var c in Enumerable.Range(0, W * D)) Assert.AreEqual(Vector2.zero, s.Runs.Wet(c % W, c / W), "nothing runs: nothing is wet by it");
        }

        /// <summary>
        /// A wall that follows the water's height down from one column to the next is soaked evenly. (Mixed by a texture unit, in
        /// steps of 1/256, the height came down in stairs, and the wall was soaked in fine level stripes.)
        /// </summary>
        [Test]
        public void AWallBetweenTwoColumns_IsSoakedWithoutStripes([Values(2f, 4f, 7f)] float drop)
        {
            const int n = 8, width = 1024;
            var names = new[] { "_RillSkyWaterTexel", "_RillSkyRect" };
            var was = names.Select(Shader.GetGlobalVector).ToArray();
            var wasMap = Shader.GetGlobalTexture("_RillSkyWater");
            var wasOn = Shader.GetGlobalFloat("_RillRunOn");
            var map = new Texture2D(n, n, TextureFormat.RGBAHalf, false, true) { wrapMode = TextureWrapMode.Clamp };
            var material = new Material(Shader.Find("Hidden/Rill/Tests/FilmProbe"));
            var target = new RenderTexture(width, 1, 0, RenderTextureFormat.RFloat);
            var read = new Texture2D(width, 1, TextureFormat.RFloat, false, true);
            try
            {
                for (var z = 0; z < n; z++)
                for (var x = 0; x < n; x++) map.SetPixel(x, z, new Color(1f, x < 4 ? 8f : 8f - drop, 1f, 0f));
                map.Apply(false);
                Shader.SetGlobalTexture("_RillSkyWater", map);
                Shader.SetGlobalVector(names[0], new Vector4(1f / n, 1f / n, n, n));
                Shader.SetGlobalVector(names[1], new Vector4(0f, 0f, 1f / (n * Cell), 1f / (n * Cell)));
                Shader.SetGlobalFloat("_RillRunOn", 0f);
                material.SetVector("_From", new Vector3(3.5f * Cell, 8f - 0.02f, 2f));
                material.SetVector("_To", new Vector3(4.5f * Cell, 8f - drop - 0.02f, 2f));
                Graphics.Blit(null, target, material);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, width, 1), 0, 0);
                RenderTexture.active = null;
                var soaked = read.GetPixelData<float>(0).ToArray();
                Assert.AreEqual(0.4f, soaked.Average(), 0.05f, "2 cm under: 0.4 soaked");
                Assert.Less(soaked.Max() - soaked.Min(), 0.06f, "the same all the way down");
            }
            finally
            {
                for (var i = 0; i < names.Length; i++) Shader.SetGlobalVector(names[i], was[i]);
                Shader.SetGlobalTexture("_RillSkyWater", wasMap);
                Shader.SetGlobalFloat("_RillRunOn", wasOn);
                foreach (var o in new Object[] { map, material, target, read }) Object.DestroyImmediate(o);
            }
        }

        [Test]
        public void PlainGround_KnowsItsLedgeFromTheColumnsBeside([Values(1f, 1.8f, 5f)] float drop)
        {
            const int n = 200;
            var ground = new HeightGround(12, 12, (x, z) => x < 6 ? drop : 0f);
            using var field = ground.Field(Cell); // (it lets go of the ground too)
            var points = new NativeArray<float3>(n, Allocator.TempJob);
            var distance = new NativeArray<float>(n, Allocator.TempJob);
            try
            {
                // Outward from the middle of the face, which stands between the columns at 2.5 and 3 m.
                var normal = math.normalize(new float3(drop, Cell, 0f));
                for (var i = 0; i < n; i++) points[i] = new float3(2.75f, drop * 0.5f, 2.6f) + normal * (i / (float)n * Mathf.Min(0.45f, drop * 0.4f));
                ground.Distance(points, distance, n);
                for (var i = 0; i < n; i++)
                    Assert.AreEqual(math.dot(points[i] - points[0], normal), distance[i], 0.005f, $"{points[i]}: as far as the face is, also over the next column");
            }
            finally
            {
                points.Dispose();
                distance.Dispose();
            }
        }
    }
}
