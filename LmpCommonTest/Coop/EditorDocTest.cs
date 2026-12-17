using LmpCommon.Coop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;

namespace LmpCommonTest.Coop
{
    [TestClass]
    public class EditorDocTest
    {
        private static string Tank(uint id, string extra = "") =>
            $"part = fuelTank_{id}\npersistentId = {id}\npos = 0,{id},0\nattN = top,Null_0_0|1|0_0|1|0_0|1|0_0|1|0\nattN = bottom,Null_0_0|-1|0_0|-1|0_0|-1|0_0|-1|0\n{extra}" +
            "MODULE\n{\n\tname = ModuleA\n\tisEnabled = True\n}\nRESOURCE\n{\n\tname = LiquidFuel\n\tamount = 180\n\tmaxAmount = 180\n}\n";

        private static EditorCommit Commit(params EditorOp[] ops)
        {
            var c = new EditorCommit();
            c.Ops.AddRange(ops);
            return c;
        }

        private static EditorOp Create(uint id, string text) => new EditorOp(EditorOpKind.Create, id, text);

        private static EditorOp Patch(uint id, string from, string to) =>
            new EditorOp(EditorOpKind.Patch, id, EditorRecord.MakePatch(CfgNode.ParseBody(from), CfgNode.ParseBody(to)).WriteBody());

        [TestMethod]
        public void ParseWriteRoundTrip()
        {
            var text = Tank(5);
            var node = CfgNode.ParseBody(text);
            Assert.AreEqual(text.Replace("\t", ""), node.WriteBody().Replace("\t", ""));
            Assert.AreEqual(2, node.Nodes.Count);
            Assert.AreEqual("180", node.Nodes[1].GetValue("amount"));
        }

        [TestMethod]
        public void PatchRoundTrip()
        {
            var a = CfgNode.ParseBody(Tank(5, "link = fuelTank_7\n"));
            var b = CfgNode.ParseBody(Tank(5, "link = fuelTank_9\n").Replace("amount = 180", "amount = 90").Replace("pos = 0,5,0", "pos = 1,5,0"));
            var patch = EditorRecord.MakePatch(a, b);
            Assert.IsNotNull(patch);
            var c = EditorRecord.ApplyPatch(a, CfgNode.ParseBody(patch.WriteBody()));
            Assert.AreEqual(b.WriteBody(), c.WriteBody());
            Assert.IsNull(EditorRecord.MakePatch(b, c));
        }

        [TestMethod]
        public void PatchOnlyCarriesChangedEntries()
        {
            var a = CfgNode.ParseBody(Tank(5));
            var b = CfgNode.ParseBody(Tank(5).Replace("amount = 180", "amount = 90"));
            var patch = EditorRecord.MakePatch(a, b).WriteBody();
            Assert.IsTrue(patch.Contains("RESOURCE:LiquidFuel"));
            Assert.IsFalse(patch.Contains("ModuleA"));
            Assert.IsFalse(patch.Contains("pos"));
        }

        [TestMethod]
        public void TwoPlayersAttachToTheSameTankAtOnce()
        {
            var doc = new EditorDoc();
            Assert.IsTrue(doc.Apply(Commit(Create(1, Tank(1))), "A").Accepted);
            var baseText = Tank(1);

            // A attaches part 2 under the tank's bottom node; B attaches part 3 on top. Both started from the same tank.
            var aTank = baseText.Replace("attN = bottom,Null_0", "attN = bottom,fuelTank_2") + "link = fuelTank_2\n";
            var bTank = baseText.Replace("attN = top,Null_0", "attN = top,fuelTank_3") + "link = fuelTank_3\n";
            Assert.IsTrue(doc.Apply(Commit(Create(2, Tank(2)), Patch(1, baseText, aTank)), "A").Accepted);
            Assert.IsTrue(doc.Apply(Commit(Create(3, Tank(3)), Patch(1, baseText, bTank)), "B").Accepted);

            var tank = doc.Parts[1];
            CollectionAssert.AreEquivalent(new uint[] { 2, 3 }, EditorRecord.Links(tank).ToArray());
            Assert.IsTrue(tank.WriteBody().Contains("attN = bottom,fuelTank_2"));
            Assert.IsTrue(tank.WriteBody().Contains("attN = top,fuelTank_3"));
            Assert.AreEqual(1u, doc.RootOf(2));
            Assert.AreEqual(1u, doc.RootOf(3));
            CollectionAssert.AreEqual(new uint[] { 1 }, doc.Roots());
        }

        [TestMethod]
        public void HeldPartsAreLocked()
        {
            var doc = new EditorDoc();
            doc.Apply(Commit(Create(1, Tank(1, "link = fuelTank_2\n")), Create(2, Tank(2))), "A");
            Assert.AreEqual(1u, doc.ParentOf(2));

            // B picks part 2 off the tank.
            var pick = Commit(Patch(1, Tank(1, "link = fuelTank_2\n"), Tank(1)));
            pick.Hold.Add(2);
            Assert.IsTrue(doc.Apply(pick, "B").Accepted);
            Assert.AreEqual("B", doc.HolderOf(2));
            Assert.AreEqual(0u, doc.ParentOf(2));

            // A can't change it or pick it up while B holds it.
            var r = doc.Apply(Commit(Patch(2, Tank(2), Tank(2).Replace("amount = 180", "amount = 1"))), "A");
            Assert.IsFalse(r.Accepted);
            StringAssert.Contains(r.Reason, "B");
            var grab = new EditorCommit();
            grab.Hold.Add(2);
            Assert.IsFalse(doc.Apply(grab, "A").Accepted);

            // B drops it back on the tank and lets go; now A can change it.
            var drop = Commit(Patch(1, Tank(1), Tank(1, "link = fuelTank_2\n")));
            drop.Release.Add(2);
            Assert.IsTrue(doc.Apply(drop, "B").Accepted);
            Assert.IsNull(doc.HolderOf(2));
            Assert.IsTrue(doc.Apply(Commit(Patch(2, Tank(2), Tank(2).Replace("amount = 180", "amount = 1"))), "A").Accepted);
        }

        [TestMethod]
        public void HoldingAPartLocksEverythingBelowIt()
        {
            var doc = new EditorDoc();
            doc.Apply(Commit(Create(1, Tank(1, "link = fuelTank_2\n")), Create(2, Tank(2))), "A");
            var c = new EditorCommit();
            c.Hold.Add(1);
            doc.Apply(c, "A");
            Assert.AreEqual("A", doc.HolderOf(2));
            Assert.IsFalse(doc.Apply(Commit(new EditorOp(EditorOpKind.Remove, 2, "")), "B").Accepted);
        }

        [TestMethod]
        public void AttachingToADeletedPartLeavesItLoose()
        {
            var doc = new EditorDoc();
            doc.Apply(Commit(Create(1, Tank(1))), "A");
            // B deletes the tank; A, who hadn't seen that yet, attaches part 2 to it.
            Assert.IsTrue(doc.Apply(Commit(new EditorOp(EditorOpKind.Remove, 1, "")), "B").Accepted);
            var r = doc.Apply(Commit(Create(2, Tank(2)), Patch(1, Tank(1), Tank(1, "link = fuelTank_2\n"))), "A");
            Assert.IsTrue(r.Accepted);
            Assert.AreEqual(1, r.Applied.Count); // the patch to the deleted tank had nothing to apply to
            Assert.IsFalse(doc.Parts.ContainsKey(1));
            CollectionAssert.AreEqual(new uint[] { 2 }, doc.Roots());
        }

        [TestMethod]
        public void CraftRootFollowsWhenAttachedUnderAnotherAssembly()
        {
            var doc = new EditorDoc();
            var c = Commit(Create(1, Tank(1)), Create(5, Tank(5)));
            c.SetMain = true;
            c.NewMain = 1;
            doc.Apply(c, "A");
            Assert.AreEqual(1u, doc.MainRoot);
            CollectionAssert.AreEqual(new uint[] { 1, 5 }, doc.Roots());

            // The craft (root 1) gets attached under the loose assembly 5: the craft is now tree 5.
            doc.Apply(Commit(Patch(5, Tank(5), Tank(5, "link = fuelTank_1\n"))), "B");
            Assert.AreEqual(5u, doc.MainRoot);
            CollectionAssert.AreEqual(new uint[] { 5, 1 }, doc.Tree(5));
        }

        [TestMethod]
        public void SetMainIsCompareAndSet()
        {
            var doc = new EditorDoc();
            var c = Commit(Create(1, Tank(1)), Create(2, Tank(2)));
            c.SetMain = true;
            c.NewMain = 1;
            doc.Apply(c, "A");
            var stale = new EditorCommit { SetMain = true, OldMain = 7, NewMain = 2 };
            doc.Apply(stale, "B");
            Assert.AreEqual(1u, doc.MainRoot);
            var ok = new EditorCommit { SetMain = true, OldMain = 1, NewMain = 2 };
            doc.Apply(ok, "B");
            Assert.AreEqual(2u, doc.MainRoot);
        }

        [TestMethod]
        public void CyclesAreBroken()
        {
            var doc = new EditorDoc();
            doc.Apply(Commit(Create(1, Tank(1, "link = fuelTank_2\n")), Create(2, Tank(2, "link = fuelTank_1\n"))), "A");
            Assert.AreEqual(1, doc.Roots().Count);
            Assert.AreEqual(2, doc.Tree(doc.Roots()[0]).Count);
        }

        [TestMethod]
        public void ReleaseAllWhenAPlayerLeaves()
        {
            var doc = new EditorDoc();
            var c = Commit(Create(1, Tank(1)));
            c.Hold.Add(1);
            doc.Apply(c, "A");
            Assert.IsTrue(doc.ReleaseAll("A"));
            Assert.IsNull(doc.HolderOf(1));
            Assert.IsTrue(doc.Parts.ContainsKey(1));
        }

        [TestMethod]
        public void RebuildRoundingIsNoMove()
        {
            var a = CfgNode.ParseBody("part = fuelTank_1\npos = -0.333538055,9.12755585,0.705838203\nrot = 0,0,0,1\n");
            var b = CfgNode.ParseBody("part = fuelTank_1\npos = -0.333538055,9.1275444,0.705815315\nrot = 0,0.00001,0,1\n");
            Assert.IsNull(EditorRecord.MakePatch(a, b));
            var moved = CfgNode.ParseBody("part = fuelTank_1\npos = -0.333538055,9.13,0.705838203\nrot = 0,0,0,1\n");
            Assert.IsNotNull(EditorRecord.MakePatch(a, moved));
            Assert.IsFalse(EditorRecord.SamePose("RESOURCE:LiquidFuel", "1", "1.0001"));
        }

        [TestMethod]
        public void AssemblyNamesFollowTheirAssembly()
        {
            System.Collections.Generic.Dictionary<uint, string[]> N(uint id, string name) =>
                new System.Collections.Generic.Dictionary<uint, string[]> { [id] = new[] { name } };
            var doc = new EditorDoc();
            var c = Commit(Create(1, Tank(1)), Create(2, Tank(2)), Create(3, Tank(3)));
            c.SetMain = true;
            c.NewMain = 1;
            c.ShipName = "Booster";
            doc.Apply(c, "A");
            Assert.AreEqual("Booster", doc.NameOf(1));
            Assert.IsNull(doc.NameOf(2));

            // Two assemblies may share a name (unlike a kerbal), and the craft's name stays ShipName.
            var n = Commit();
            n.Names = EditorCrew.Format(N(2, "Upper stage"));
            Assert.IsTrue(doc.Apply(n, "B").Accepted);
            n = Commit();
            n.Names = EditorCrew.Format(N(3, "Upper stage"));
            doc.Apply(n, "A");
            Assert.AreEqual("Upper stage", doc.NameOf(2));
            Assert.AreEqual("Upper stage", doc.NameOf(3));
            Assert.AreEqual("Booster", doc.NameOf(1));

            // Attached under the craft: the name goes (the craft's name wins).
            doc.Apply(Commit(Patch(1, Tank(1), Tank(1, "link = fuelTank_3\n"))), "A");
            Assert.IsNull(doc.NameOf(3));
            Assert.AreEqual("Booster", doc.NameOf(1));

            // A name for a part not in the build is dropped; the names survive save/load.
            n = Commit();
            n.Names = EditorCrew.Format(N(99, "Ghost"));
            doc.Apply(n, "A");
            Assert.IsFalse(EditorCrew.Parse(doc.Names).ContainsKey(99));
            var back = EditorDoc.Load(doc.Save());
            Assert.AreEqual("Upper stage", back.NameOf(2));
            Assert.AreEqual("Booster", back.NameOf(1));
        }

        [TestMethod]
        public void CrewRoundTripsAndMerges()
        {
            var crew = new System.Collections.Generic.Dictionary<uint, string[]>
            {
                [30] = new[] { "Valentina Kerman", "", "Bill Kerman" },
                [7] = new[] { "" },
            };
            var text = EditorCrew.Format(crew);
            Assert.IsFalse(text.Contains("\n"));
            var back = EditorCrew.Parse(text);
            Assert.AreEqual(2, back.Count);
            Assert.IsTrue(EditorCrew.SameSeats(crew[30], back[30]));
            Assert.IsTrue(EditorCrew.SameSeats(crew[7], back[7]));

            // One player's change replaces only its parts' seats; parts that are gone drop out.
            var merged = EditorCrew.Parse(EditorCrew.Merge(text,
                new System.Collections.Generic.Dictionary<uint, string[]> { [7] = new[] { "Jebediah Kerman" }, [8] = new[] { "Bob Kerman" } },
                id => id != 30));
            Assert.AreEqual(2, merged.Count);
            Assert.AreEqual("Jebediah Kerman", merged[7][0]);
            Assert.AreEqual("Bob Kerman", merged[8][0]);
            Assert.AreEqual(0, EditorCrew.Parse(string.Empty).Count);

            // Crew-only commits (no part changes) are accepted; each carries only its parts and is merged, so two
            // players seating kerbals in different pods at once both keep theirs. Parts not in the build drop out.
            var doc = new EditorDoc();
            doc.Apply(Commit(Create(1, Tank(1)), Create(2, Tank(2))), "A");
            var c = Commit();
            c.Crew = EditorCrew.Format(new System.Collections.Generic.Dictionary<uint, string[]> { [1] = new[] { "Jebediah Kerman" }, [99] = new[] { "Nobody" } });
            Assert.IsTrue(doc.Apply(c, "A").Accepted);
            var c2 = Commit();
            c2.Crew = EditorCrew.Format(new System.Collections.Generic.Dictionary<uint, string[]> { [2] = new[] { "Bob Kerman" } });
            Assert.IsTrue(doc.Apply(c2, "B").Accepted);
            doc.Apply(Commit(), "A"); // null keeps the crew
            var now = EditorCrew.Parse(doc.Crew);
            Assert.AreEqual(2, now.Count);
            Assert.AreEqual("Jebediah Kerman", now[1][0]);
            Assert.AreEqual("Bob Kerman", now[2][0]);

            // Both players put Bob in a pod at once: the later commit gets him, the other seat is emptied.
            var c3 = Commit();
            c3.Crew = EditorCrew.Format(new System.Collections.Generic.Dictionary<uint, string[]> { [1] = new[] { "Bob Kerman" } });
            doc.Apply(c3, "A");
            now = EditorCrew.Parse(doc.Crew);
            Assert.AreEqual("Bob Kerman", now[1][0]);
            Assert.AreEqual(string.Empty, now[2][0]);
        }

        [TestMethod]
        public void SaveLoadRoundTrip()
        {
            var doc = new EditorDoc();
            var c = Commit(Create(1, Tank(1, "link = fuelTank_2\n")), Create(2, Tank(2)));
            c.SetMain = true;
            c.NewMain = 1;
            c.ShipName = "Kerbal X";
            c.Crew = EditorCrew.Format(new System.Collections.Generic.Dictionary<uint, string[]> { [1] = new[] { "Bob Kerman" } });
            doc.Apply(c, "A");
            var copy = EditorDoc.Load(doc.Save());
            Assert.AreEqual(1u, copy.MainRoot);
            Assert.AreEqual("Kerbal X", copy.ShipName);
            Assert.AreEqual(doc.Crew, copy.Crew);
            Assert.AreEqual(doc.RecordText(1), copy.RecordText(1));
            Assert.AreEqual(doc.RecordText(2), copy.RecordText(2));
        }

        [TestMethod]
        public void MirrorConvergesWithServer()
        {
            // A game's mirror applies the server's applied ops in order and ends up with the same records.
            var server = new EditorDoc();
            var mirror = new EditorDoc();
            var commits = new[]
            {
                Commit(Create(1, Tank(1))),
                Commit(Create(2, Tank(2)), Patch(1, Tank(1), Tank(1, "link = fuelTank_2\n"))),
                Commit(Patch(2, Tank(2), Tank(2).Replace("amount = 180", "amount = 3"))),
                Commit(new EditorOp(EditorOpKind.Remove, 2, ""), Patch(1, Tank(1, "link = fuelTank_2\n"), Tank(1))),
            };
            foreach (var c in commits)
            {
                var r = server.Apply(c, "A");
                foreach (var op in r.Applied) mirror.ApplyOp(op);
            }
            Assert.AreEqual(server.Parts.Count, mirror.Parts.Count);
            foreach (var id in server.Parts.Keys)
                Assert.AreEqual(server.RecordText(id), mirror.RecordText(id));
        }

        [TestMethod]
        public void ViewKeepsOwnDeleteWhenAForeignUpdateArrivesFirst()
        {
            // B deleted tank 2 (commit not answered yet) when A's change to tank 1 arrives: B's rebuild must not bring 2 back.
            var shared = new EditorDoc();
            shared.ApplyOp(Create(1, Tank(1, "link = fuelTank_2\n")));
            shared.ApplyOp(Create(2, Tank(2)));
            var bDelete = Commit(Patch(1, Tank(1, "link = fuelTank_2\n"), Tank(1)), new EditorOp(EditorOpKind.Remove, 2, string.Empty));
            shared.ApplyOp(Patch(1, Tank(1, "link = fuelTank_2\n"), Tank(1, "link = fuelTank_2\n").Replace("amount = 180", "amount = 50")));

            var view = shared.Fork();
            view.ApplyUnchecked(bDelete, "B");
            Assert.IsFalse(view.Parts.ContainsKey(2));
            Assert.AreEqual("50", view.Parts[1].Nodes[1].GetValue("amount"), "A's change is kept");
            Assert.IsTrue(shared.Parts.ContainsKey(2), "the fork leaves the shared build alone");
            Assert.AreEqual(1, view.Tree(1).Count);
        }

        [TestMethod]
        public void ViewDetachesThePartInHand()
        {
            var shared = new EditorDoc();
            shared.ApplyOp(Create(1, Tank(1, "link = fuelTank_2\n")));
            shared.ApplyOp(Create(2, Tank(2)));
            var pick = Commit(Patch(1, Tank(1, "link = fuelTank_2\n"), Tank(1)));
            pick.Hold.Add(2);
            var view = shared.Fork();
            view.ApplyUnchecked(pick, "B");
            CollectionAssert.AreEquivalent(new uint[] { 1, 2 }, view.Roots());
            Assert.AreEqual("B", view.HolderOf(2));
            Assert.AreEqual(2, shared.Tree(1).Count);
        }

        [TestMethod]
        public void RefusedCommitLeavesTheHoldAndAReleaseOnItsOwnClearsIt()
        {
            var doc = new EditorDoc();
            doc.ApplyOp(Create(1, Tank(1)));
            doc.ApplyOp(Create(5, Tank(5)));
            var hold = Commit();
            hold.Hold.Add(5);
            Assert.IsTrue(doc.Apply(hold, "B").Accepted);
            var grab = Commit();
            grab.Hold.Add(1);
            Assert.IsTrue(doc.Apply(grab, "A").Accepted);

            // B drops 5 onto 1, which A holds: refused, so 5 stays held by B.
            var drop = Commit(Patch(1, Tank(1), Tank(1, "link = fuelTank_5\n")));
            drop.Release.Add(5);
            Assert.IsFalse(doc.Apply(drop, "B").Accepted);
            Assert.AreEqual("B", doc.HolderOf(5));

            var again = Commit();
            again.Release.Add(5);
            Assert.IsTrue(doc.Apply(again, "B").Accepted);
            Assert.IsNull(doc.HolderOf(5));
        }

        [TestMethod]
        public void FilteredPatchLeavesTopologyOut()
        {
            var built = CfgNode.ParseBody(Tank(1));
            var now = CfgNode.ParseBody(Tank(1, "link = fuelTank_9\n").Replace("isEnabled = True", "isEnabled = False"));
            var drift = EditorRecord.MakePatch(built, now, k => !k.StartsWith("link:"));
            var rebased = EditorRecord.ApplyPatch(built, drift);
            Assert.AreEqual("False", rebased.Nodes[0].GetValue("isEnabled"));
            Assert.IsFalse(EditorRecord.Links(rebased).Any());
            var left = EditorRecord.MakePatch(rebased, now).WriteBody();
            Assert.IsTrue(left.Contains("link:9"), "the attach still goes out");
            Assert.IsFalse(left.Contains("MODULE"));
        }
    }
}
