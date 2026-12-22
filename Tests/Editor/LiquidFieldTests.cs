using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Rill.Tests
{
    /// <summary>
    /// The liquid on the package's own grounds (a height map, blocks): it levels, runs downhill at the speed open
    /// channels have, passes through tunnels, is lifted by ground raised under it, takes rain and loses it to soil,
    /// keeps oil and water apart, falls over ledges, sleeps when still — and none of it is lost or invented.
    /// </summary>
    public class LiquidFieldTests
    {
        private const byte Water = 1, Oil = 2, Rain = 3;
        private const float Cell = 0.5f;
        private static readonly float[] Rates = { 1f, 0.3f, 1f };

        private static void Run(LiquidField f, float seconds, float rain = 0f, System.Action eachTick = null)
        {
            var ticks = Mathf.RoundToInt(seconds * LiquidField.TickRate);
            for (var i = 0; i < ticks; i++)
            {
                eachTick?.Invoke();
                f.StepTicks(1, rain);
            }
        }

        /// <summary>A bowl: flat ground at <paramref name="rim"/> with a round hollow <paramref name="deep"/> metres deep in the middle.</summary>
        private static HeightGround Bowl(int size, float rim, float deep, byte kind = 0)
        {
            var mid = (size - 1) * 0.5f;
            return new HeightGround(size, size, (x, z) =>
            {
                var r = Mathf.Sqrt((x - mid) * (x - mid) + (z - mid) * (z - mid)) / (size * 0.35f);
                return rim - deep * Mathf.Clamp01(1f - r * r);
            }, (x, z) => kind);
        }

        private static float Surface(LiquidField f, int x, int z) => f.SurfaceAt(x, z, f.FloorAt(x, z, 100f) + 0.01f);

        /// <summary>The level of the deepest water there is (m).</summary>
        private static float Level(LiquidField f)
        {
            var deepest = 0f;
            var level = float.NegativeInfinity;
            for (var c = 0; c < f.Count.Length; c++)
            for (var k = 0; k < f.Count[c]; k++)
            {
                var s = c * LiquidField.MaxSpans + k;
                if (f.Depth[s] <= deepest) continue;
                deepest = f.Depth[s];
                level = LiquidMath.Surface(f.Floor[s], f.Ceil[s], f.Depth[s]);
            }

            return level;
        }

        /// <summary>
        /// Films a few millimetres thin dry off under a clear sky (<see cref="LiquidTuning.Evaporation"/>): water that
        /// has run over dry ground has left a little of itself on the way. Nothing else takes water, and nothing makes it.
        /// </summary>
        private static void AssertAllThereButWhatDried(float volume, float was, float seconds, float wetArea)
        {
            Assert.LessOrEqual(volume, was + was * 1e-4f, "none is invented");
            Assert.GreaterOrEqual(volume, was - LiquidTuning.Evaporation * seconds * wetArea - was * 1e-4f, $"and none is lost but what dries off thin films: {was:0.0000} → {volume:0.0000} m³");
        }

        // ------------------------------------------------------------------ level, and nothing lost

        [TestCase(0.5f)]
        [TestCase(2f)]
        [TestCase(6f)]
        public void WaterPouredIntoABowl_SettlesLevel_AndNoneIsLost(float volume)
        {
            using var g = Bowl(24, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            // Poured at the rim, off centre: it has to run down and slosh before it rests.
            f.Add(6, 9, 5f, Water, volume);
            Run(f, 40f);
            AssertAllThereButWhatDried(f.TotalVolume(), volume, 40f, 24 * 24 * Cell * Cell);
            float lo = float.MaxValue, hi = float.MinValue;
            var wet = 0;
            for (var z = 0; z < 24; z++)
            for (var x = 0; x < 24; x++)
            {
                var s = Surface(f, x, z);
                if (float.IsNegativeInfinity(s) || f.Depth[f.Column(x, z) * LiquidField.MaxSpans] < 0.02f) continue;
                wet++;
                lo = Mathf.Min(lo, s);
                hi = Mathf.Max(hi, s);
            }

            Assert.Greater(wet, 4, "a pond");
            Assert.Less(hi - lo, 0.02f, $"its surface is level: from {lo:0.000} to {hi:0.000} m over {wet} columns");
            Assert.Less(hi, 5f, "and it lies in the hollow, below the rim");
        }

        [Test]
        public void TheSameRunTwice_GivesTheSameWaterToTheBit()
        {
            ulong Hash()
            {
                using var g = Bowl(24, 5f, 2f);
                using var f = g.Field(Cell, Rates, Water, Rain);
                Run(f, 5f, 0.2f, () => f.Add(5, 7, 5f, Water, 0.002f));
                var h = 14695981039346656037UL;
                for (var i = 0; i < f.Depth.Length; i++) h = (h ^ math.asuint(f.Depth[i])) * 1099511628211UL;
                return h;
            }

            Assert.AreEqual(Hash(), Hash());
        }

        // ------------------------------------------------------------------ downhill

        [TestCase(0.02f)]
        [TestCase(0.05f)]
        [TestCase(0.1f)]
        public void ASheetOnASlope_RunsAtTheSpeedOfAnOpenChannel(float slope)
        {
            // A long ramp, a steady spring across its top, a deep basin at its foot. Manning: a sheet h deep on a slope S
            // runs at h^⅔·√S / n, so a flow q per metre of width settles at h = (q·n / √S)^⅗.
            const int length = 64, width = 8;
            const float q = 0.02f; // m² a second
            using var g = new HeightGround(length, width, (x, z) => x < 56 ? (56 - x) * Cell * slope : -3f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            Run(f, 120f, 0f, () =>
            {
                for (var z = 0; z < width; z++) f.Add(1, z, g.Height(1, z) + 0.01f, Water, q * Cell / LiquidField.TickRate);
            });
            var expected = Mathf.Pow(q * LiquidTuning.Manning / Mathf.Sqrt(slope), 0.6f);
            var depth = 0f;
            var speed = 0f;
            var n = 0;
            for (var x = 24; x < 40; x++)
            for (var z = 2; z < width - 2; z++)
            {
                var s = f.Column(x, z) * LiquidField.MaxSpans;
                depth += f.Depth[s];
                speed += f.VelocityOf(s).x;
                n++;
            }

            depth /= n;
            speed /= n;
            var report = $"on a slope of {slope}: {depth * 100f:0.0} cm deep at {speed:0.00} m/s; Manning says {expected * 100f:0.0} cm at {q / expected:0.00} m/s";
            Assert.That(depth, Is.EqualTo(expected).Within(expected * 0.3f), report);
            Assert.That(speed * depth, Is.EqualTo(q).Within(q * 0.2f), "what flows in flows through: " + report);
        }

        [Test]
        public void WaterRunsDownhill_AndGathersInTheHollow()
        {
            // A slope with a hollow half-way down it.
            using var g = new HeightGround(40, 16, (x, z) =>
            {
                var hollow = Mathf.Clamp01(1f - (new Vector2(x - 22, z - 8).magnitude / 5f));
                return (40 - x) * 0.1f - 1.2f * hollow;
            });
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(3, 8, g.Height(3, 8) + 0.01f, Water, 1.5f);
            Run(f, 60f);
            var inHollow = 0f;
            for (var z = 3; z <= 13; z++)
            for (var x = 17; x <= 27; x++)
                inHollow += f.Depth[f.Column(x, z) * LiquidField.MaxSpans] * Cell * Cell;
            Assert.Greater(inHollow, 1f, $"of 1.5 m³ poured at the top, {inHollow:0.00} m³ lies in the hollow down the slope (the rest wets the way there)");
            Assert.Less(f.Depth[f.Column(3, 8) * LiquidField.MaxSpans], 0.01f, "and none is left where it was poured");
        }

        // ------------------------------------------------------------------ under a roof

        /// <summary>Two open shafts joined by a tunnel at their feet, cut in solid ground.</summary>
        private static BlockGround Tube()
        {
            return new BlockGround(12, 12, 3, Cell, (x, y, z) =>
            {
                if (z != 1 || y == 0) return true;
                if (x == 2 || x == 9) return false;      // the shafts, open to the sky
                return !(y == 1 && x > 2 && x < 9);      // the tunnel
            });
        }

        [TestCase(0.9f)]
        [TestCase(1.5f)]
        [TestCase(2.1f)]
        public void WaterPouredIntoOneShaft_RisesInTheOtherToTheSameLevel(float volume)
        {
            using var g = Tube();
            using var f = g.Field(Cell, Rates, Water, Rain);
            Run(f, 12f, 0f, () =>
            {
                if (f.TotalVolume() < volume) f.Add(2, 1, 4f, Water, Mathf.Min(0.004f, volume - f.TotalVolume()));
            });
            Run(f, 30f);
            float a = f.SurfaceAt(2, 1, 1f), b = f.SurfaceAt(9, 1, 1f);
            // Eight columns share the first half metre (the tunnel's height). Above the tunnel's roof the two shafts
            // take the rest — and the full tunnel a little too: confined liquid is slightly compressible (its head
            // rises LiquidMath.Compressibility times as fast as what is pressed in), which is what drives it out.
            const float column = Cell * Cell, roof = 1f;
            var toRoof = 8 * column * (roof - Cell);
            var expected = volume <= toRoof ? Cell + volume / (8 * column) : roof + (volume - toRoof) / (2 * column + 6 * column / LiquidMath.Compressibility);
            Assert.That(f.TotalVolume(), Is.EqualTo(volume).Within(volume * 2e-3f));
            Assert.Less(Mathf.Abs(a - b), 0.05f, $"the shafts stand at {a:0.00} and {b:0.00} m");
            Assert.That(a, Is.EqualTo(expected).Within(0.05f), $"where {volume} m³ should stand: {expected:0.00} m");
        }

        // ------------------------------------------------------------------ the ground moves

        [Test]
        public void GroundRaisedUnderAPond_LiftsItsWater_AndNoneIsLost()
        {
            using var g = Bowl(24, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(11, 11, 3.1f, Water, 3f);
            Run(f, 30f);
            var before = Level(f);
            var had = f.TotalVolume();
            // A heap poured into the middle of the pond.
            for (var z = 10; z <= 13; z++)
            for (var x = 10; x <= 13; x++)
                g.SetHeight(x, z, g.Height(x, z) + 0.4f);
            f.MarkColumnsDirty(10, 10, 13, 13);
            Run(f, 30f);
            var after = Level(f);
            AssertAllThereButWhatDried(f.TotalVolume(), had, 30f, 24 * 24 * Cell * Cell);
            Assert.Greater(after, before + 0.02f, $"and it stands higher: {before:0.000} → {after:0.000} m");
        }

        [Test]
        public void ADitchDugThroughTheRim_DrainsThePond()
        {
            using var g = Bowl(24, 5f, 1f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(11, 11, 4.1f, Water, 4f);
            Run(f, 30f);
            var before = Surface(f, 11, 11);
            // A ditch from the hollow out to a pit beyond the rim.
            for (var x = 12; x < 24; x++) g.SetHeight(x, 11, 3.9f);
            for (var z = 9; z <= 13; z++)
            for (var x = 20; x < 24; x++)
                g.SetHeight(x, z, 0f);
            f.MarkColumnsDirty(12, 9, 23, 13);
            Run(f, 60f);
            var after = Surface(f, 11, 11);
            AssertAllThereButWhatDried(f.TotalVolume(), 4f, 90f, 24 * 24 * Cell * Cell);
            Assert.Less(float.IsNegativeInfinity(after) ? 0f : after, before - 0.05f, $"the pond fell from {before:0.00} m");
            Assert.Greater(f.Depth[f.Column(22, 11) * LiquidField.MaxSpans], 0.2f, "into the pit");
        }

        // ------------------------------------------------------------------ rain and soil

        [TestCase((byte)0, 1.0f)]
        [TestCase((byte)1, 0.6f)]
        [TestCase((byte)3, 0.02f)]
        public void RainStandsOnRock_SoaksIntoSoil_AndTurfDrinksNearlyAllOfIt(byte kind, float share)
        {
            using var g = Bowl(20, 3f, 0.5f, kind);
            using var f = g.Field(Cell, Rates, Water, Rain);
            const float rate = 0.12f; // metres a minute: a heavy shower
            Run(f, 30f, rate);
            var fell = rate * 0.5f * 20 * 20 * Cell * Cell;
            var standing = f.TotalVolume();
            Assert.LessOrEqual(standing, fell * 1.01f, "no more than fell");
            if (kind == 0) Assert.That(standing, Is.EqualTo(fell).Within(fell * 0.03f), "sealed ground takes none");
            else Assert.Less(standing, fell * share, $"{standing:0.00} of {fell:0.00} m³ is left standing");
        }

        [Test]
        public void RainIntoGroundwater_MuddiesIt()
        {
            using var g = Bowl(20, 3f, 1f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(9, 9, 2.1f, Water, 1f);
            Run(f, 20f);
            Assert.AreEqual(0f, f.Total(Rain), 1e-4f, "clear groundwater");
            Run(f, 20f, 0.2f);
            var rain = f.Total(Rain);
            var clear = f.Total(Water);
            Assert.Greater(rain, 0.5f, "rainwater has come");
            Assert.That(clear, Is.EqualTo(1f).Within(0.02f), "the groundwater is all there, mixed with it");
            Assert.That(rain + clear, Is.EqualTo(f.TotalVolume()).Within(1e-3f));
        }

        // ------------------------------------------------------------------ evaporation (0.3.0)

        /// <summary>Open surface (m²): the columns whose top span holds liquid.</summary>
        private static float WetArea(LiquidField f)
        {
            var n = 0;
            for (var c = 0; c < f.Count.Length; c++)
                if (f.Count[c] > 0 && f.Depth[c * LiquidField.MaxSpans + f.Count[c] - 1] > LiquidTuning.DryingFilm) n++;
            return n * Cell * Cell;
        }

        private static LiquidField SettledPond(HeightGround g, byte type, float volume)
        {
            var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(9, 9, 2.1f, type, volume);
            Run(f, 20f);
            return f;
        }

        [TestCase(0.01f)]
        [TestCase(0.02f)]
        [TestCase(0.04f)]
        public void UnderTheSun_APondSinks_AtTheEvaporationRate(float perMinute)
        {
            using var g = Bowl(20, 3f, 1f); // sealed rock: nothing soaks away
            using var f = SettledPond(g, Water, 2f);
            var before = f.TotalVolume();
            var area = WetArea(f);
            f.EvaporationMetersPerMinute = perMinute;
            Run(f, 30f);
            var lost = before - f.TotalVolume();
            var expected = perMinute * 0.5f * area; // half a minute over the pond's surface
            Assert.That(lost, Is.EqualTo(expected).Within(expected * 0.2f), $"{lost:0.000} m³ gone, {expected:0.000} expected ({area:0.0} m² open)");
        }

        [Test]
        public void WithoutTheSun_APondKeepsItsWater_AsBefore()
        {
            using var g = Bowl(20, 3f, 1f);
            using var f = SettledPond(g, Water, 2f);
            var before = f.TotalVolume();
            Run(f, 30f); // EvaporationMetersPerMinute = 0, the default: only thin films dry off
            Assert.That(f.TotalVolume(), Is.EqualTo(before).Within(before * 2e-3f));
        }

        [Test]
        public void Oil_DoesNotEvaporate()
        {
            using var g = Bowl(20, 3f, 1f);
            using var f = SettledPond(g, Oil, 1f);
            var oil = f.Total(Oil);
            f.EvaporationMetersPerMinute = 0.05f;
            Run(f, 30f);
            Assert.That(f.Total(Oil), Is.EqualTo(oil).Within(oil * 1e-3f), "a liquid that does not evaporate stays");
        }

        [Test]
        public void NothingEvaporates_WhileItRains()
        {
            using var g = Bowl(20, 3f, 1f);
            using var f = SettledPond(g, Water, 1f);
            var before = f.TotalVolume();
            f.EvaporationMetersPerMinute = 0.05f;
            Run(f, 10f, 0.01f); // a drizzle
            Assert.Greater(f.TotalVolume(), before, "the rain adds, the sun takes nothing");
        }

        [Test]
        public void TheSun_DriesSoakedGround()
        {
            using var g = Bowl(20, 3f, 0.5f, 1); // soil: it soaks the rain up
            using var wet = g.Field(Cell, Rates, Water, Rain);
            using var sunny = g.Field(Cell, Rates, Water, Rain);
            Run(wet, 20f, 0.12f);
            Run(sunny, 20f, 0.12f);
            sunny.EvaporationMetersPerMinute = 0.05f;
            Run(wet, 60f);
            Run(sunny, 60f);
            float Moist(LiquidField f)
            {
                var m = 0f;
                for (var c = 0; c < f.Moist.Length; c++) m += f.Moist[c];
                return m;
            }

            Assert.Less(Moist(sunny), Moist(wet) * 0.9f, "the ground in the sun holds less of the rain");
        }

        // ------------------------------------------------------------------ more than one liquid

        [Test]
        public void OilAndWater_DoNotMix()
        {
            using var g = Bowl(24, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(11, 11, 3.1f, Water, 2f);
            Run(f, 20f);
            Assert.AreEqual(0f, f.Add(11, 11, 3.1f, Oil, 0.5f), "oil poured into the water is not taken");
            Assert.AreEqual(0f, f.Total(Oil));
            // Oil poured on dry ground up the bank runs down to the water's edge and stays oil.
            f.Add(3, 11, g.Height(3, 11) + 0.01f, Oil, 0.3f);
            Run(f, 30f);
            Assert.That(f.Total(Oil), Is.EqualTo(0.3f).Within(1e-3f));
            Assert.That(f.Total(Water), Is.EqualTo(2f).Within(1e-2f));
        }

        [Test]
        public void ASluggishLiquid_RunsSlowerThanWater()
        {
            float Reached(byte type)
            {
                using var g = new HeightGround(40, 6, (x, z) => (40 - x) * 0.05f);
                using var f = g.Field(Cell, Rates, Water, Rain);
                for (var z = 0; z < 6; z++) f.Add(2, z, g.Height(2, z) + 0.01f, type, 0.15f);
                Run(f, 6f);
                var far = 0;
                for (var x = 0; x < 40; x++)
                    if (f.Depth[f.Column(x, 3) * LiquidField.MaxSpans] > 0.002f) far = x;
                return far * Cell;
            }

            float water = Reached(Water), oil = Reached(Oil);
            Assert.Greater(water, oil + 1f, $"in six seconds water has run {water:0.0} m down the slope, oil {oil:0.0} m");
        }

        // ------------------------------------------------------------------ pumping, wading

        [Test]
        public void WaterTakenOut_LowersThePond_AndABodyWadingThroughItLosesNone()
        {
            using var g = Bowl(24, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(11, 11, 3.1f, Water, 3f);
            Run(f, 30f);
            var before = Surface(f, 11, 11);
            var span = f.SpanAt(f.Column(11, 11), 3.1f);
            var taken = 0f;
            Run(f, 10f, 0f, () => taken += f.Remove(span, 0.002f));
            Assert.That(f.TotalVolume(), Is.EqualTo(3f - taken).Within(1e-3f));
            Assert.Less(Surface(f, 11, 11), before - 0.02f, $"{taken:0.00} m³ pumped out lowers it");
            var left = f.TotalVolume();
            Run(f, 5f, 0f, () => f.Disturb(11, 11, 3.1f, 1f, 0f, 0.01f));
            Run(f, 20f);
            Assert.That(f.TotalVolume(), Is.EqualTo(left).Within(1e-3f), "a bow wave moves water, it does not make or lose any");
        }

        // ------------------------------------------------------------------ still water costs nothing

        [Test]
        public void StillWater_Sleeps_AndWakesWhenMoreIsPoured()
        {
            using var g = Bowl(40, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            Assert.AreEqual(0, f.ActiveCount, "dry ground: nothing is simulated");
            f.Add(19, 19, 3.1f, Water, 2f);
            Run(f, 1f);
            Assert.Greater(f.ActiveCount, 0);
            Run(f, 90f);
            Assert.AreEqual(0, f.ActiveCount, "the pond has come to rest: nothing is simulated");
            var asleep = f.TotalVolume();
            f.Add(19, 19, 3.1f, Water, 0.5f);
            Run(f, 1f);
            Assert.Greater(f.ActiveCount, 0, "more water wakes it");
            Assert.That(f.TotalVolume(), Is.EqualTo(asleep + 0.5f).Within(1e-3f));
        }

        // ------------------------------------------------------------------ what is drawn

        private static List<LiquidVertex> Sheets(LiquidField f, int chunk, out int triangles)
        {
            var list = new List<int3>();
            for (var oy = -chunk; oy < 64; oy += chunk)
            for (var oz = 0; oz < f.SizeZ; oz += chunk)
            for (var ox = 0; ox < f.SizeX; ox += chunk)
                list.Add(new int3(ox, oy, oz));
            var origins = new NativeArray<int3>(list.ToArray(), Allocator.TempJob);
            var counts = new NativeArray<int>(list.Count, Allocator.TempJob);
            var bounds = new NativeArray<float3x2>(list.Count, Allocator.TempJob);
            var data = Mesh.AllocateWritableMeshData(list.Count);
            new LiquidSheetJob
            {
                Faces = f.Faces,
                Count = f.Count, Type = f.Type, Floor = f.Floor, Ceil = f.Ceil, Depth = f.Depth, Mud = f.Mud, Vel = f.Velocity,
                Flux = f.Flux, Target = f.Target, ChunkOrigins = origins, SizeX = f.SizeX, SizeZ = f.SizeZ, ChunkSize = chunk,
                VoxelSize = f.Cell, Water = f.WaterType, Rain = f.RainType, Output = data, IndexCounts = counts, Bounds = bounds,
            }.Schedule(list.Count, 1).Complete();
            var all = new List<LiquidVertex>();
            triangles = 0;
            for (var i = 0; i < list.Count; i++)
            {
                triangles += counts[i] / 3;
                var verts = data[i].GetVertexData<LiquidVertex>();
                var offset = (float3)list[i] * f.Cell;
                for (var k = 0; k < verts.Length; k++)
                {
                    var v = verts[k];
                    v.Position += offset;
                    all.Add(v);
                }
            }

            data.Dispose();
            origins.Dispose();
            counts.Dispose();
            bounds.Dispose();
            return all;
        }

        [TestCase(8)]
        [TestCase(16)]
        [TestCase(32)]
        public void APond_IsDrawnAsOneLevelSheet_WhateverTheChunks(int chunk)
        {
            using var g = Bowl(40, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(19, 19, 3.1f, Water, 6f);
            Run(f, 120f);
            var level = Surface(f, 19, 19);
            var verts = Sheets(f, chunk, out var triangles);
            Assert.Greater(triangles, 50, "a sheet is drawn");
            var deep = 0;
            foreach (var v in verts)
            {
                if (v.Edge.x < 0.05f) continue; // the rim of the sheet dives under the bank
                deep++;
                Assert.That(v.Position.y, Is.EqualTo(level).Within(0.03f), $"a vertex over {v.Edge.x:0.00} m of water at {v.Position}");
            }

            Assert.Greater(deep, 30);
        }

        [Test]
        public void WaterGoingOverALedge_IsDrawnFalling_AndChurnsWhereItLands()
        {
            // A terrace three metres over a floor, a spring on the terrace.
            using var g = new HeightGround(32, 12, (x, z) => x < 14 ? 3f + (14 - x) * 0.02f : 0f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            Run(f, 25f, 0f, () =>
            {
                for (var z = 2; z < 10; z++) f.Add(3, z, g.Height(3, z) + 0.01f, Water, 0.06f * Cell / LiquidField.TickRate);
            });
            for (var i = 0; i < 60; i++) f.AdvanceFoam(1f / 30f);
            Assert.Greater(f.Falls.Length, 0, "water is landing below the ledge");
            var white = 0f;
            for (var z = 2; z < 10; z++) white = Mathf.Max(white, f.Foam[f.Column(14, z)]);
            Assert.Greater(white, 0.3f, "white water where it lands");
            var verts = Sheets(f, 16, out _);
            var falling = 0;
            foreach (var v in verts)
                if (v.Edge.y > 1.5f) falling++;
            Assert.Greater(falling, 8, "a curtain of falling water is drawn at the ledge");
        }

        /// <summary>The curtain's triangles: their face normal by the winding Unity draws (clockwise is the front) and
        /// the way the water is thrown there (data.xy).</summary>
        private static List<(Vector3 face, Vector2 thrown)> CurtainFaces(LiquidField f, int chunk)
        {
            var list = new List<int3>();
            for (var oy = -chunk; oy < 64; oy += chunk)
            for (var oz = 0; oz < f.SizeZ; oz += chunk)
            for (var ox = 0; ox < f.SizeX; ox += chunk)
                list.Add(new int3(ox, oy, oz));
            var origins = new NativeArray<int3>(list.ToArray(), Allocator.TempJob);
            var counts = new NativeArray<int>(list.Count, Allocator.TempJob);
            var bounds = new NativeArray<float3x2>(list.Count, Allocator.TempJob);
            var data = Mesh.AllocateWritableMeshData(list.Count);
            new LiquidSheetJob
            {
                Faces = f.Faces,
                Count = f.Count, Type = f.Type, Floor = f.Floor, Ceil = f.Ceil, Depth = f.Depth, Mud = f.Mud, Vel = f.Velocity,
                Flux = f.Flux, Target = f.Target, ChunkOrigins = origins, SizeX = f.SizeX, SizeZ = f.SizeZ, ChunkSize = chunk,
                VoxelSize = f.Cell, Water = f.WaterType, Rain = f.RainType, Output = data, IndexCounts = counts, Bounds = bounds,
            }.Schedule(list.Count, 1).Complete();
            var faces = new List<(Vector3, Vector2)>();
            for (var i = 0; i < list.Count; i++)
            {
                var verts = data[i].GetVertexData<LiquidVertex>();
                var index = data[i].GetIndexData<int>();
                for (var t = 0; t + 2 < counts[i]; t += 3)
                {
                    LiquidVertex a = verts[index[t]], b = verts[index[t + 1]], c = verts[index[t + 2]];
                    if (a.Edge.y < 1.5f || b.Edge.y < 1.5f || c.Edge.y < 1.5f) continue;
                    // Unity: a triangle wound clockwise (seen from where its normal points) is the front.
                    var face = Vector3.Cross((Vector3)(b.Position - a.Position), (Vector3)(c.Position - a.Position));
                    faces.Add((face.normalized, new Vector2(a.Data.x, a.Data.y)));
                }
            }

            data.Dispose();
            origins.Dispose();
            counts.Dispose();
            bounds.Dispose();
            return faces;
        }

        /// <summary>
        /// Every ribbon of a curtain faces the way the water is thrown, along the whole lip — whichever way the ledge
        /// runs. (Wound alike, every second one showed its back: the shader turned its normal away, and the curtain was
        /// drawn in alternate mirror-bright bands.)
        /// </summary>
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void ACurtain_FacesTheWayItsWaterIsThrown_AllAlongItsLip(int way)
        {
            // A terrace three metres over a floor, the drop facing +x, −x or +z; a spring on the terrace.
            const int n = 32;
            float H(int x, int z) => way switch
            {
                0 => x < 14 ? 3f + (14 - x) * 0.02f : 0f,
                1 => x > 17 ? 3f + (x - 17) * 0.02f : 0f,
                _ => z < 14 ? 3f + (14 - z) * 0.02f : 0f,
            };
            using var g = new HeightGround(n, n, (x, z) => H(x, z));
            using var f = g.Field(Cell, Rates, Water, Rain);
            Run(f, 25f, 0f, () =>
            {
                for (var k = 8; k < 24; k++)
                {
                    int x = way == 0 ? 3 : way == 1 ? 28 : k, z = way == 2 ? 3 : k;
                    f.Add(x, z, g.Height(x, z) + 0.01f, Water, 0.06f * Cell / LiquidField.TickRate);
                }
            });

            var faces = CurtainFaces(f, 16);
            Assert.Greater(faces.Count, 12, "a curtain is drawn");
            var away = 0;
            foreach (var (face, thrown) in faces)
                if (face.x * thrown.x + face.z * thrown.y <= 0f) away++;
            Assert.AreEqual(0, away, $"{away} of {faces.Count} curtain triangles show their back to the way the water falls");
        }

        [Test]
        public void TheMapForShaders_ShowsStandingWaterWhereItStands_AndNoneOnDryGround()
        {
            using var g = Bowl(24, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(11, 11, 3.1f, Water, 3f);
            Run(f, 40f);
            var map = new NativeArray<half4>(24 * 24, Allocator.TempJob);
            f.WriteSkyWater(map, 2f); // (the map is half floats: heights near the world's zero are finest)
            var middle = map[11 * 24 + 11];
            var corner = map[1 * 24 + 1];
            map.Dispose();
            Assert.Greater((float)middle.x, 0.99f, "standing water in the middle of the pond");
            Assert.That((float)middle.y, Is.EqualTo(2f + Surface(f, 11, 11)).Within(0.01f), "at its surface's world height");
            Assert.AreEqual(0f, (float)corner.x, "none on the dry rim");
            Assert.AreEqual(0f, (float)corner.z, "not even a film");
        }

        /// <summary>
        /// A dry bank next to the water has the water's height in the map, not its own ground's: a ground shader soaks what
        /// lies under the height it reads (bilinearly, so the bank's column is mixed into the ground beside the water).
        /// With the bank's own ground height there, a pit wall was soaked half a metre above the water, in a stripe at
        /// every row of columns.
        /// </summary>
        [Test]
        public void TheMapForShaders_GivesADryBankTheWaterLevel_NotItsOwnGround([Values(1.5f, 3f, 6f)] float volume)
        {
            using var g = Bowl(24, 5f, 2f);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.Add(11, 11, 3.1f, Water, volume);
            Run(f, 40f);
            var map = new NativeArray<half4>(24 * 24, Allocator.TempJob);
            f.WriteSkyWater(map, 2f);
            var banks = 0;
            var worst = 0f;
            for (var z = 0; z < 24; z++)
            for (var x = 0; x < 24; x++)
            {
                // A dry column (no film) next to wet ones: the shader's bilinear reading of the map mixes it into the
                // ground beside the water, whether it counts as covered or not. Its height must be one of theirs.
                if ((float)map[z * 24 + x].z > 0f) continue;
                float low = float.MaxValue, high = float.MinValue;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= 24 || nz >= 24 || (float)map[nz * 24 + nx].z <= 0f) continue;
                    low = Mathf.Min(low, (float)map[nz * 24 + nx].y);
                    high = Mathf.Max(high, (float)map[nz * 24 + nx].y);
                }

                if (high == float.MinValue) continue;
                banks++;
                var y = (float)map[z * 24 + x].y;
                worst = Mathf.Max(worst, Mathf.Max(y - high, low - y));
            }

            map.Dispose();
            Assert.Greater(banks, 3, "(dry columns round the pond)");
            Assert.Less(worst, 0.01f, $"{banks} bank columns: their height is that of the water beside them, off by at most");
        }
    }
}
