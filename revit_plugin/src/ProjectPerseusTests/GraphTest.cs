using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProjectPerseus.graph;
using ProjectPerseus.models;

namespace ProjectPerseusTests
{
    [TestClass]
    public class GraphTest
    {
        // ── EdgeLanes ────────────────────────────────────────────────────────

        [TestMethod]
        public void SingleEdgeStaysOnTheCentreLine()
        {
            var lanes = EdgeLanes.Assign(new List<(long, long)> { (1, 2) });
            Assert.AreEqual(0, lanes[0]);
        }

        [TestMethod]
        public void EdgesBetweenTheSamePairFanOutAroundTheCentre()
        {
            var lanes = EdgeLanes.Assign(new List<(long, long)> { (1, 2), (1, 2), (1, 2) });
            CollectionAssert.AreEqual(new[] { -1.0, 0.0, 1.0 }, lanes);
            lanes = EdgeLanes.Assign(new List<(long, long)> { (5, 9), (5, 9) });
            CollectionAssert.AreEqual(new[] { -0.5, 0.5 }, lanes);
        }

        [TestMethod]
        public void OppositeEdgesStillSeparate()
        {
            // Lanes are left of each edge's own direction: same canonical lane signed opposite = apart on screen.
            var lanes = EdgeLanes.Assign(new List<(long, long)> { (1, 2), (2, 1) });
            Assert.AreEqual(-0.5, lanes[0]);
            Assert.AreEqual(-0.5, lanes[1]);   // canonical +0.5, flipped for the reversed edge
        }

        [TestMethod]
        public void DifferentPairsDoNotShareLanes()
        {
            var lanes = EdgeLanes.Assign(new List<(long, long)> { (1, 2), (1, 3), (1, 2) });
            Assert.AreEqual(-0.5, lanes[0]);
            Assert.AreEqual(0, lanes[1]);
            Assert.AreEqual(0.5, lanes[2]);
        }

        // ── DerivedEdgeTypes ─────────────────────────────────────────────────

        [TestMethod]
        public void DerivedTypesHaveUniqueKeysAndRoundTripTheirKinds()
        {
            var keys = DerivedEdgeTypes.All.Select(t => t.Key).ToList();
            Assert.AreEqual(keys.Count, keys.Distinct().Count());
            foreach (var t in DerivedEdgeTypes.All)
            {
                Assert.AreEqual(EdgeSource.Derived, t.Source);
                string kind = DerivedEdgeTypes.KindOf(t.Key);
                Assert.IsNotNull(kind, t.Key);
                Assert.AreEqual(t.Key, DerivedEdgeTypes.KeyOf(kind));
                StringAssert.StartsWith(t.Color, "#");
            }
            Assert.AreEqual("ToRoom", DerivedEdgeTypes.KindOf(DerivedEdgeTypes.ToRoom));
            Assert.IsNull(DerivedEdgeTypes.KindOf("nope"));
        }

        [TestMethod]
        public void LevelsAndTypesAreHubsHiddenByDefaultAndNotDrawn()
        {
            foreach (var key in new[] { DerivedEdgeTypes.Level, DerivedEdgeTypes.Type })
            {
                Assert.IsTrue(DerivedEdgeTypes.IsHub(key));
                Assert.IsFalse(DerivedEdgeTypes.OnByDefault(key));
                Assert.IsFalse(DerivedEdgeTypes.Get(key).Drawable);
            }
            Assert.IsFalse(DerivedEdgeTypes.IsHub(DerivedEdgeTypes.Room));
            Assert.IsTrue(DerivedEdgeTypes.OnByDefault(DerivedEdgeTypes.Room));
            Assert.IsTrue(DerivedEdgeTypes.Get(DerivedEdgeTypes.Host).Drawable);
        }

        // ── NodeFilter ───────────────────────────────────────────────────────

        [TestMethod]
        public void EmptyFilterLetsEverythingThrough()
        {
            var f = new NodeFilter();
            Assert.IsTrue(f.IsEmpty);
            Assert.IsTrue(f.Matches("Doors", "Single: 900x2100"));
            Assert.IsTrue(f.Matches(null, null));
        }

        [TestMethod]
        public void UntickedCategoriesAreOut()
        {
            var f = new NodeFilter();
            f.SetHidden(new[] { "furniture" });
            Assert.IsFalse(f.IsEmpty);
            Assert.IsFalse(f.Matches("Furniture", "Chair"));
            Assert.IsTrue(f.Matches("Doors", "Chair"));
        }

        [TestMethod]
        public void TextTermsAreAnyOfWithNegation()
        {
            var f = new NodeFilter { Text = "office, meeting, !store" };
            Assert.IsTrue(f.Matches("Rooms", "101 Office"));
            Assert.IsTrue(f.Matches("Rooms", "102 Meeting"));
            Assert.IsFalse(f.Matches("Rooms", "103 Corridor"));
            Assert.IsFalse(f.Matches("Rooms", "104 Office Store"));
        }

        [TestMethod]
        public void TextAlsoMatchesTheCategory()
        {
            var f = new NodeFilter { Text = "door" };
            Assert.IsTrue(f.Matches("Doors", "Single: 900x2100"));
            Assert.IsFalse(f.Matches("Windows", "Fixed"));
            f.Text = "!door";
            Assert.IsFalse(f.Matches("Doors", "Single"));
            Assert.IsTrue(f.Matches("Windows", "Fixed"));
            f.Text = " , ";
            Assert.IsTrue(f.IsEmpty);
        }

        [TestMethod]
        public void EdgeKeyIsTypeFromTo()
        {
            var e = new GraphEdge { TypeKey = "room", FromId = 12, ToId = 34 };
            Assert.AreEqual("room|12|34", e.Key);
        }
    }
}
