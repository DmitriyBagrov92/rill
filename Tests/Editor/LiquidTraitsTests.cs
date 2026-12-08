using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Rill.Tests
{
    /// <summary>
    /// What a liquid does besides flowing (<see cref="LiquidTraits"/>): a glue-like one clings to a slope as a film and
    /// only its excess runs, takes no rain, does not soak in or dry, and sets after a while (it leaves the field and is
    /// reported, to the volume); an oil can be made to dry; each type can be given its channel of the which-liquid map.
    /// Without traits every liquid behaves as before.
    /// </summary>
    public class LiquidTraitsTests
    {
        private const byte Water = 1, Oil = 2, Rain = 3, Glue = 4;
        private const float Cell = 0.5f;
        private static readonly float[] Rates = { 1f, 0.3f, 1f, 0.15f };

        private static LiquidTraits GlueTraits(float stick = 0.003f, float cure = 0f) =>
            new LiquidTraits { Soaks = false, TakesRain = false, Evaporates = false, StickDepth = stick, CureSeconds = cure };

        private static void Run(LiquidField f, float seconds, float rain = 0f, System.Action eachTick = null)
        {
            var ticks = Mathf.RoundToInt(seconds * LiquidField.TickRate);
            for (var i = 0; i < ticks; i++)
            {
                f.StepTicks(1, rain);
                eachTick?.Invoke();
            }
        }

        private static float DepthAt(LiquidField f, int x, int z) => f.Depth[f.Column(x, z) * LiquidField.MaxSpans];

        private static HeightGround Slope(float degrees, byte kind = 0) =>
            new HeightGround(24, 8, (x, z) => 5f + (23 - x) * Cell * Mathf.Tan(degrees * Mathf.Deg2Rad), (x, z) => kind);

        private static HeightGround Flat(byte kind = 0) => new HeightGround(16, 16, (x, z) => 3f, (x, z) => kind);

        private static HeightGround Bowl(byte kind = 0) => new HeightGround(16, 16, (x, z) =>
        {
            var r = Mathf.Sqrt((x - 7.5f) * (x - 7.5f) + (z - 7.5f) * (z - 7.5f)) / 5f;
            return 4f - 1f * Mathf.Clamp01(1f - r * r);
        }, (x, z) => kind);

        // ------------------------------------------------------------------ sticking

        [Test]
        public void AFilmThinnerThanItsStickDepth_HoldsOnASlope([Values(15f, 30f, 45f)] float degrees)
        {
            using var g = Slope(degrees);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits(stick: 0.003f));
            var put = 0.002f * Cell * Cell;
            f.Add(6, 4, 100f, Glue, put);
            Run(f, 10f);
            var kept = DepthAt(f, 6, 4) * Cell * Cell;
            Assert.Greater(kept, put * 0.99f, $"a 2 mm film of glue on a {degrees}° slope stays where it landed: {kept / put:P1} of it");
        }

        [Test]
        public void ALayerThickerThanItsStickDepth_RunsDown_LeavingItsStickDepthBehind([Values(15f, 30f, 45f)] float degrees)
        {
            using var g = Slope(degrees);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits(stick: 0.003f));
            f.Add(6, 4, 100f, Glue, 0.03f * Cell * Cell);
            Run(f, 20f);
            var left = DepthAt(f, 6, 4);
            Assert.Less(left, 0.01f, $"3 cm of glue on a {degrees}° slope runs down");
            Assert.Greater(left, 0.0029f, "but its stick depth stays on the slope");
            Assert.AreEqual(0.03f * Cell * Cell, f.Total(Glue), 1e-6f, "none of it is lost");
        }

        // ------------------------------------------------------------------ soaking, rain, drying

        [Test]
        public void ALiquidThatDoesNotSoak_StaysOnSoil([Values((byte)1, (byte)2, (byte)3)] byte kind)
        {
            using var g = Flat(kind);
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits());
            for (var z = 6; z <= 8; z++)
            for (var x = 6; x <= 8; x++)
                f.Add(x, z, 100f, Glue, 0.01f * Cell * Cell);
            var put = f.Total(Glue);
            Run(f, 30f);
            Assert.AreEqual(put, f.Total(Glue), put * 1e-4f, $"glue on ground of kind {kind} for 30 s: none soaks in");
        }

        [Test]
        public void RainOnALiquidThatTakesNone_DoesNotAddToIt([Values(0.002f, 0.01f, 0.04f)] float rainPerMinute)
        {
            using var g = Bowl();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits());
            f.Add(8, 8, 100f, Glue, 0.2f);
            Run(f, 10f);
            var put = f.Total(Glue);
            var middle = DepthAt(f, 8, 8);
            Run(f, 20f, rainPerMinute);
            Assert.AreEqual(put, f.Total(Glue), put * 1e-4f, $"rain {rainPerMinute} m/min for 20 s: the glue is as much as it was");
            Assert.LessOrEqual(DepthAt(f, 8, 8), middle + 1e-5f, "and no deeper in the middle");
        }

        [Test]
        public void AFilmOfALiquidMadeToDry_DriesOff([Values(0.001f, 0.002f, 0.003f)] float film)
        {
            using var g = Flat();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Oil, new LiquidTraits { Soaks = true, TakesRain = true, Evaporates = true });
            for (var z = 6; z <= 8; z++)
            for (var x = 6; x <= 8; x++)
                f.Add(x, z, 100f, Oil, film * Cell * Cell);
            var put = f.Total(Oil);
            Run(f, 120f);
            Assert.Less(f.Total(Oil), put * 0.8f, $"a {film * 1000f:0} mm film of oil made to dry, 2 min under a clear sky");
        }

        [Test]
        public void AFilmOfWaterMadeNotToDry_Stays([Values(0.001f, 0.002f, 0.003f)] float film)
        {
            using var g = Flat();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Water, new LiquidTraits { Soaks = true, TakesRain = true, Evaporates = false });
            for (var z = 6; z <= 8; z++)
            for (var x = 6; x <= 8; x++)
                f.Add(x, z, 100f, Water, film * Cell * Cell);
            var put = f.Total(Water);
            Run(f, 120f);
            Assert.AreEqual(put, f.Total(Water), put * 1e-4f, $"a {film * 1000f:0} mm film of water that does not dry, 2 min");
        }

        // ------------------------------------------------------------------ setting

        [Test]
        public void ALiquidThatSets_LeavesTheFieldOnTime_AndIsReportedToTheVolume([Values(0.05f, 0.2f, 1f)] float volume)
        {
            using var g = Bowl();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits(cure: 3f));
            f.Add(8, 8, 100f, Glue, volume);
            var cured = 0f;
            var firstAt = -1f;
            var t = 0f;
            Run(f, 2.5f, 0f, () =>
            {
                t += 1f / LiquidField.TickRate;
                foreach (var c in f.Cured) cured += c.Volume;
            });
            Assert.AreEqual(0f, cured, 1e-7f, "nothing has set after 2.5 s");
            Assert.AreEqual(volume, f.Total(Glue), volume * 1e-4f, "it is all still liquid");
            // (What ran on after it was poured came to lie in its new place later, and sets that much later.)
            Run(f, 6f, 0f, () =>
            {
                t += 1f / LiquidField.TickRate;
                foreach (var c in f.Cured)
                {
                    cured += c.Volume;
                    if (firstAt < 0f) firstAt = t;
                    Assert.AreEqual(Glue, c.Type, "(what set is the glue)");
                }
            });
            Assert.AreEqual(0f, f.Total(Glue), 1e-7f, $"{volume} m³ of glue setting in 3 s: none is liquid at 8.5 s");
            Assert.AreEqual(volume, cured, volume * 1e-4f, "all of it is reported as set");
            Assert.That(firstAt, Is.InRange(2.9f, 3.3f), "the first of it set after 3 s");
        }

        [Test]
        public void FreshLiquidPouredOntoASettingLayer_MakesItYoungerByItsShare()
        {
            using var g = Flat();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits(stick: 0.05f, cure: 4f));
            f.Add(8, 8, 100f, Glue, 0.001f);
            Run(f, 2f);
            var s = f.SpanAt(f.Column(8, 8), 3f);
            Assert.AreEqual(2f, f.AgeOf(s), 0.11f, "(two seconds old)");
            f.Add(8, 8, 100f, Glue, 0.001f); // as much again: half its age
            Assert.AreEqual(1f, f.AgeOf(s), 0.06f, "as much fresh glue again: half as old");
            Run(f, 2.5f);
            Assert.Greater(f.Total(Glue), 0f, "so it has not set 4.5 s after it was first poured");
            Run(f, 1f);
            Assert.AreEqual(0f, f.Total(Glue), 1e-7f, "but it has 3 s after the second pour");
        }

        /// <summary>
        /// Ground settling round a puddle rebuilds its columns again and again; the puddle keeps its age through every
        /// rebuild (it used to start afresh each time, and a puddle beside moving ground never set).
        /// </summary>
        [Test]
        public void ALiquidThatSets_KeepsItsAge_WhileTheGroundUnderItIsRebuilt([Values(0.1f, 0.3f, 1f)] float every)
        {
            using var g = Bowl();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits(cure: 3f));
            f.Add(8, 8, 100f, Glue, 0.2f);
            var t = 0f;
            var next = every;
            Run(f, 5f, 0f, () =>
            {
                t += 1f / LiquidField.TickRate;
                if (t < next) return;
                next += every;
                f.MarkColumnsDirty(5, 5, 11, 11); // the ground under the whole puddle is rebuilt
            });
            Assert.AreEqual(0f, f.Total(Glue), 1e-7f, $"its ground rebuilt every {every} s, the glue has set 5 s after it was poured");
        }

        [Test]
        public void ALiquidThatSets_CanBeTakenOutBeforeItSets()
        {
            using var g = Bowl();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits(cure: 3f));
            f.Add(8, 8, 100f, Glue, 0.2f);
            Run(f, 1.5f);
            var taken = 0f;
            for (var s = 0; s < f.Depth.Length; s++)
                if (f.Type[s] == Glue)
                    taken += f.Remove(s, 100f);
            var cured = 0f;
            Run(f, 3f, 0f, () => { foreach (var c in f.Cured) cured += c.Volume; });
            Assert.AreEqual(0.2f, taken, 1e-4f, "it is pumped out while liquid");
            Assert.AreEqual(0f, cured, 1e-7f, "and nothing is left to set");
        }

        [Test]
        public void WaterRunsRoundAPuddleOfGlue_AndNeitherTakesTheOther()
        {
            using var g = Bowl();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetTraits(Glue, GlueTraits());
            f.Add(8, 8, 100f, Glue, 0.1f);
            Run(f, 10f);
            var glue = f.Total(Glue);
            f.Add(3, 8, 100f, Water, 0.3f);
            Run(f, 20f);
            Assert.AreEqual(glue, f.Total(Glue), glue * 1e-4f, "the glue is as much as it was");
            Assert.AreEqual(0.3f, f.Total(Water), 0.3f * 0.01f, "the water too (but for what dried)");
        }

        // ------------------------------------------------------------------ the which-liquid map

        [TestCase(Oil, 3)]
        [TestCase(Oil, 0)]
        [TestCase(Water, 2)]
        public void ALiquidIsDrawnInTheMapChannelItWasGiven(byte type, int slot)
        {
            using var g = Flat();
            using var f = g.Field(Cell, Rates, Water, Rain);
            f.SetKindSlot(type, slot);
            for (var z = 6; z <= 9; z++)
            for (var x = 6; x <= 9; x++)
                f.Add(x, z, 100f, type, 0.05f * Cell * Cell);
            var n = 16 * 16;
            var flow = new NativeArray<half4>(n, Allocator.TempJob);
            var shape = new NativeArray<half4>(n, Allocator.TempJob);
            var kind = new NativeArray<half4>(n, Allocator.TempJob);
            f.WriteWaterMaps(flow, shape, kind);
            var k = (float4)kind[f.Column(7, 7)];
            flow.Dispose();
            shape.Dispose();
            kind.Dispose();
            Assert.Greater(k[slot], 0.99f, $"type {type} in channel {slot}: {k}");
            for (var i = 0; i < 4; i++)
                if (i != slot)
                    Assert.AreEqual(0f, k[i], 1e-3f, $"and in no other: {k}");
        }

        // ------------------------------------------------------------------ nothing changes without traits

        [Test]
        public void TheDefaultTraits_AreTheOldBehaviourToTheBit()
        {
            using var g1 = Bowl(1);
            using var a = g1.Field(Cell, Rates, Water, Rain);
            using var g2 = Bowl(1);
            using var b = g2.Field(Cell, Rates, Water, Rain);
            for (byte t = 1; t <= 4; t++) b.SetTraits(t, LiquidTraits.Default(t == Water));
            foreach (var f in new[] { a, b })
            {
                f.Add(4, 8, 100f, Water, 0.4f);
                f.Add(11, 8, 100f, Oil, 0.2f);
            }

            Run(a, 15f, 0.01f);
            Run(b, 15f, 0.01f);
            for (var s = 0; s < a.Depth.Length; s++)
                Assert.AreEqual(a.Depth[s], b.Depth[s], 0f, $"span {s}");
        }
    }
}
