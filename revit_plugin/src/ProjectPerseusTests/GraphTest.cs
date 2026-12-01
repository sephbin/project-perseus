using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectPerseus.util;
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

        // ── server payload (django-perseus graph_edge_types.py) ──────────────

        // GET api/source/<guid>/graph/edge-types/ as the server produces it (generated with graph_edge_types.validate_edge_type).
        private const string ServerPayload = @"{""default_storage"": ""plugin_data"", ""edge_types"": [{""key"": ""serves_room"", ""name"": ""ServesRoom"", ""inverse_name"": ""ServedBy"", ""label"": ""Serves room"", ""inverse_label"": """", ""description"": """", ""enabled"": true, ""color"": ""#E2007A"", ""line"": ""dashed"", ""from_filter"": {""kind"": ""group"", ""mode"": ""all"", ""children"": [{""kind"": ""rule"", ""enabled"": true, ""field"": ""Category"", ""parameter"": null, ""op"": ""one_of"", ""value"": ""Signage""}, {""kind"": ""group"", ""mode"": ""any"", ""children"": [{""kind"": ""rule"", ""enabled"": true, ""field"": ""Parameter"", ""parameter"": ""Sign Type"", ""op"": ""not_empty"", ""value"": """"}]}]}, ""to_filter"": {""kind"": ""group"", ""mode"": ""all"", ""children"": []}, ""cardinality"": ""many_to_one"", ""required"": false, ""storage_mode"": ""parameter"", ""parameter"": """", ""from"": ""project"", ""storage"": ""parameter"", ""parameter_name"": ""COX_ServesRoom""}], ""updated_at"": null}";

        [TestMethod]
        public void ServerPayloadDeserialises()
        {
            var dto = JsonConvert.DeserializeObject<EdgeTypesDto>(ServerPayload);
            Assert.AreEqual("plugin_data", dto.DefaultStorage);
            var t = dto.EdgeTypes.Single();
            Assert.AreEqual("serves_room", t.Key);
            Assert.AreEqual("ServedBy", t.InverseName);
            Assert.IsTrue(t.IsDashed);
            Assert.AreEqual("parameter", t.Storage);
            Assert.AreEqual("COX_ServesRoom", t.ParameterName);
            Assert.AreEqual("project", t.Layer);
            Assert.AreEqual(2, t.FromFilter.Children.Count);
            Assert.AreEqual("Sign Type", t.FromFilter.Children[1].Children[0].Parameter);
            Assert.IsTrue(RuleFilter.IsEmpty(t.ToFilter));
            // The filter works on an element: a sign with a sign type passes, a door doesn't.
            Func<string, string, string> sign = (f, p) => f == "Category" ? "Signage" : f == "Parameter" && p == "Sign Type" ? "ST07" : null;
            Func<string, string, string> door = (f, p) => f == "Category" ? "Doors" : null;
            Assert.IsTrue(RuleFilter.Matches(t.FromFilter, sign));
            Assert.IsFalse(RuleFilter.Matches(t.FromFilter, door));
        }

        [TestMethod]
        public void EdgeTypeSerialisesWithServerNames()
        {
            var t = JsonConvert.DeserializeObject<EdgeTypesDto>(ServerPayload).EdgeTypes[0].Clone();
            t.Storage = null; t.ParameterName = null; t.Layer = null;   // what the editor sends (served-only fields dropped)
            var o = JObject.FromObject(t);
            foreach (var key in new[] { "key", "name", "inverse_name", "label", "color", "line", "from_filter", "to_filter", "cardinality", "required", "storage_mode", "parameter" })
                Assert.IsNotNull(o[key], key);
            Assert.IsNull(o["storage"]);
            Assert.IsNull(o["from"]);
            Assert.IsNull(o["Source"]);
            Assert.AreEqual("rule", (string)o["from_filter"]["children"][0]["kind"]);
            Assert.IsNull(o["from_filter"]["IsGroup"]);
        }

        [TestMethod]
        public void EdgeKeyIsTypeFromTo()
        {
            var e = new GraphEdge { TypeKey = "room", FromId = 12, ToId = 34 };
            Assert.AreEqual("room|12|34", e.Key);
        }
    }
}
