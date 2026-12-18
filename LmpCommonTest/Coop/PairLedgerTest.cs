using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class PairLedgerTest
    {
        private sealed class Thing
        {
            public readonly string Name;
            public Thing(string name) { Name = name; }
            public override string ToString() => Name;
        }

        [TestMethod]
        public void APairIsRecordedOnceInEitherOrder()
        {
            var a = new Thing("a"); var b = new Thing("b");
            var ledger = new PairLedger<Thing>();
            Assert.IsTrue(ledger.Add(a, b));
            Assert.IsFalse(ledger.Add(a, b));
            Assert.IsFalse(ledger.Add(b, a));
            Assert.AreEqual(1, ledger.Count);
            Assert.IsTrue(ledger.Contains(b, a));
        }

        [TestMethod]
        public void NullsAndSelfPairsAreIgnored()
        {
            var a = new Thing("a");
            var ledger = new PairLedger<Thing>();
            Assert.IsFalse(ledger.Add(a, null));
            Assert.IsFalse(ledger.Add(null, a));
            Assert.IsFalse(ledger.Add(a, a));
            Assert.AreEqual(0, ledger.Count);
        }

        [TestMethod]
        public void DrainUndoesEveryPairOnceThenForgetsThem()
        {
            var a = new Thing("a"); var b = new Thing("b"); var c = new Thing("c");
            var ledger = new PairLedger<Thing>();
            ledger.Add(a, b); ledger.Add(a, c); ledger.Add(c, a);
            var undone = new List<string>();
            ledger.Drain((x, y) => undone.Add($"{x}{y}"));
            CollectionAssert.AreEqual(new[] { "ab", "ac" }, undone);
            Assert.AreEqual(0, ledger.Count);
            ledger.Drain((x, y) => Assert.Fail("drained twice"));
            Assert.IsTrue(ledger.Add(a, b), "a pair can be recorded again after a drain");
        }

        [TestMethod]
        public void DistinctObjectsWithEqualNamesAreDistinctPairs()
        {
            var a1 = new Thing("a"); var a2 = new Thing("a"); var b = new Thing("b");
            var ledger = new PairLedger<Thing>();
            Assert.IsTrue(ledger.Add(a1, b));
            Assert.IsTrue(ledger.Add(a2, b));
            Assert.AreEqual(2, ledger.Count);
        }

        [TestMethod]
        public void ForEachVisitsEveryPairOnceAndKeepsThem()
        {
            var a = new Thing("a"); var b = new Thing("b"); var c = new Thing("c");
            var ledger = new PairLedger<Thing>();
            ledger.Add(a, b); ledger.Add(b, a); ledger.Add(a, c);
            var seen = 0;
            ledger.ForEach((x, y) => seen++);
            Assert.AreEqual(2, seen);
            Assert.AreEqual(2, ledger.Count);
            Assert.IsTrue(ledger.Contains(b, a));
        }
    }
}
