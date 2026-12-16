using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class SharedClockTest
    {
        [TestMethod]
        public void RateOneKeepsOffsetConstant()
        {
            var clock = new SharedClock(100);
            Assert.AreEqual(100, clock.OffsetAt(0), 1e-9);
            Assert.AreEqual(100, clock.OffsetAt(500), 1e-9);
            Assert.AreEqual(600, clock.GameTimeAt(500), 1e-9);
        }

        [TestMethod]
        public void WarpAddsRateMinusOnePerSecond()
        {
            var clock = new SharedClock(0);
            clock.SetRate(10, 10);
            Assert.AreEqual(45, clock.OffsetAt(15), 1e-9);
            Assert.AreEqual(15 + 45, clock.GameTimeAt(15), 1e-9);
        }

        [TestMethod]
        public void FoldingTwiceAccumulates()
        {
            var clock = new SharedClock(0);
            clock.SetRate(10, 0);
            clock.SetRate(100, 2);   // +18
            clock.SetRate(1, 3);     // +99
            Assert.AreEqual(117, clock.OffsetAt(3), 1e-9);
            Assert.AreEqual(117, clock.OffsetAt(1000), 1e-9);
        }

        [TestMethod]
        public void GameTimeIsMonotonicAcrossRateChanges()
        {
            var clock = new SharedClock(5);
            var last = double.MinValue;
            var rates = new float[] { 1, 50, 5, 1000, 1, 3 };
            for (var i = 0; i < 600; i++)
            {
                var t = i * 0.1;
                if (i % 100 == 0) clock.SetRate(rates[i / 100], t);
                var gt = clock.GameTimeAt(t);
                Assert.IsTrue(gt >= last, $"time went backwards at {t}");
                last = gt;
            }
        }

        [TestMethod]
        public void RatesBelowOneAreClamped()
        {
            var clock = new SharedClock(0);
            clock.SetRate(0, 0);
            Assert.AreEqual(1f, clock.Rate);
            clock.Load(1, 2, 0.5f);
            Assert.AreEqual(1f, clock.Rate);
        }
    }
}
