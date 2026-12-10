using NUnit.Framework;

namespace Rill.Tests
{
    /// <summary>The field's own maths: the flux job's x^(4/3) (Manning's depth term) is the library's.</summary>
    public class LiquidMathTests
    {
        [TestCase(1e-4f, TestName = "Pow43 of a film's depth")]
        [TestCase(0.05f, TestName = "Pow43 of a stream's depth")]
        [TestCase(2f, TestName = "Pow43 of the deepest pipe")]
        public void FastPower_MatchesTheLibrarys(float depth)
        {
            Assert.AreEqual(System.Math.Pow(depth, 4.0 / 3.0), LiquidMath.Pow43(depth), System.Math.Pow(depth, 4.0 / 3.0) * 1e-5);
            // …and everywhere between a film and the deepest pipe.
            var worst = 0.0;
            for (var x = LiquidTuning.MaxPipeDepth; x > 5e-5f; x *= 0.997f)
            {
                var exact = System.Math.Pow(x, 4.0 / 3.0);
                worst = System.Math.Max(worst, System.Math.Abs(LiquidMath.Pow43(x) - exact) / exact);
            }

            Assert.Less(worst, 1e-5, "relative error over the whole range");
        }
    }
}
