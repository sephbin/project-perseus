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

        // ── EdgeFold (plugin-data relationships) ─────────────────────────────

        private static GraphEdgeEvent Ev(int minute, string op, string type, string from, string to = null, string id = null) =>
            new GraphEdgeEvent { Id = id ?? $"e{minute}", Op = op, Type = type, From = from, To = to, ToName = to, Utc = new DateTime(2026, 12, 1, 10, minute, 0, DateTimeKind.Utc) };

        private static readonly Func<string, bool> ServesIsSingle = k => k == "serves";

        [TestMethod]
        public void FoldAddsAndRemoves()
        {
            var edges = EdgeFold.Fold(new[]
            {
                Ev(1, GraphEdgeEvent.Add, "feeds", "a", "x"),
                Ev(2, GraphEdgeEvent.Add, "feeds", "a", "y"),
                Ev(3, GraphEdgeEvent.Remove, "feeds", "a", "x"),
            }, ServesIsSingle);
            Assert.AreEqual(1, edges.Count);
            Assert.AreEqual("y", edges[0].To);
        }

        [TestMethod]
        public void FoldSingleFromReplacesTheOldTarget()
        {
            var edges = EdgeFold.Fold(new[]
            {
                Ev(1, GraphEdgeEvent.Add, "serves", "sign1", "room1"),
                Ev(2, GraphEdgeEvent.Add, "serves", "sign1", "room2"),
                Ev(3, GraphEdgeEvent.Add, "serves", "sign2", "room1"),
            }, ServesIsSingle);
            Assert.AreEqual(2, edges.Count);
            Assert.AreEqual("room2", edges.Single(e => e.From == "sign1").To);
        }

        [TestMethod]
        public void FoldRemoveWithoutTargetClearsTheType()
        {
            var edges = EdgeFold.Fold(new[]
            {
                Ev(1, GraphEdgeEvent.Add, "feeds", "a", "x"),
                Ev(2, GraphEdgeEvent.Add, "feeds", "a", "y"),
                Ev(3, GraphEdgeEvent.Add, "other", "a", "z"),
                Ev(4, GraphEdgeEvent.Remove, "feeds", "a"),
            }, ServesIsSingle);
            Assert.AreEqual(1, edges.Count);
            Assert.AreEqual("other", edges[0].Type);
        }

        [TestMethod]
        public void FoldIsTheSameWhateverOrderRecordsArrive()
        {
            var events = new List<GraphEdgeEvent>
            {
                Ev(5, GraphEdgeEvent.Remove, "serves", "s", "r1"),
                Ev(1, GraphEdgeEvent.Add, "serves", "s", "r1"),
                Ev(3, GraphEdgeEvent.Add, "serves", "s", "r2", id: "b"),
                Ev(3, GraphEdgeEvent.Add, "serves", "s", "r3", id: "a"),   // same minute: id decides (a before b)
            };
            var one = EdgeFold.Fold(events, ServesIsSingle);
            events.Reverse();
            var two = EdgeFold.Fold(events, ServesIsSingle);
            Assert.AreEqual("r2", one.Single().To);
            Assert.AreEqual(one.Single().Key, two.Single().Key);
        }

        [TestMethod]
        public void SnapshotRebuildsTheSameEdges()
        {
            var edges = EdgeFold.Fold(new[] { Ev(1, GraphEdgeEvent.Add, "feeds", "a", "x"), Ev(2, GraphEdgeEvent.Add, "feeds", "b", "y") }, ServesIsSingle);
            var again = EdgeFold.Fold(EdgeFold.Snapshot(edges), ServesIsSingle);
            CollectionAssert.AreEquivalent(edges.Select(e => e.Key).ToList(), again.Select(e => e.Key).ToList());
            Assert.IsTrue(EdgeFold.SingleFrom("many_to_one") && EdgeFold.SingleFrom("one_to_one") && !EdgeFold.SingleFrom("one_to_many"));
            Assert.IsTrue(EdgeFold.SingleTo("one_to_many") && !EdgeFold.SingleTo("many_to_one"));
        }

        // ── templates reading relationships (util/JinjaTemplate) ─────────────

        // Objects are strings; Related answers relationship names too (as ids/RelatedValueResolver does).
        private sealed class EdgeModel : JinjaTemplate.IObjectSource
        {
            public readonly Dictionary<string, Dictionary<string, object>> Params = new Dictionary<string, Dictionary<string, object>>();
            public readonly Dictionary<string, string> Single = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // "from|Name" -> to
            public readonly Dictionary<string, List<string>> Many = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            public object Related(object from, string kind) =>
                kind == "Element" ? from : Single.TryGetValue(from + "|" + kind, out var to) ? to : null;
            public IDictionary<string, object> Parameters(object obj) => Params.TryGetValue((string)obj, out var p) ? p : null;
            public IList<JinjaTemplate.Member> RelatedMany(object from, string name) =>
                Many.TryGetValue(from + "|" + name, out var l) ? l.Select((x, i) => new JinjaTemplate.Member { Handle = x, Slot = i + 1 }).ToList() : null;
        }

        private static string RenderEdge(EdgeModel m, string template, string element)
        {
            var t = JinjaTemplate.Parse(template, out string err);
            Assert.IsNotNull(t, err);
            Assert.IsTrue(t.TryRender(m, element, null, out string result, out err), err);
            return result;
        }

        private static EdgeModel SignModel()
        {
            var m = new EdgeModel();
            m.Params["sign1"] = new Dictionary<string, object> { ["Name"] = "Exit sign", ["Mark"] = "S1", ["ServesRoom"] = "a parameter" };
            m.Params["sign2"] = new Dictionary<string, object> { ["Name"] = "Room sign", ["Mark"] = "S2" };
            m.Params["room"] = new Dictionary<string, object> { ["Name"] = "Office", ["Number"] = "101" };
            m.Params["L1"] = new Dictionary<string, object> { ["Name"] = "Level 01" };
            m.Single["sign1|ServesRoom"] = "room";
            m.Single["room|Level"] = "L1";
            m.Many["room|ServedBy"] = new List<string> { "sign1", "sign2" };
            return m;
        }

        [TestMethod]
        public void TemplateReadsASingleRelationshipAsAnObject()
        {
            var m = SignModel();
            Assert.AreEqual("101 Office", RenderEdge(m, "{{ ServesRoom.Number }} {{ ServesRoom.Name }}", "sign1"));
            Assert.AreEqual("Level 01", RenderEdge(m, "{{ ServesRoom.Level.Name }}", "sign1"));
            Assert.AreEqual("101", RenderEdge(m, "{{ Element.ServesRoom.Number }}", "sign1"));
            // No relationship: renders as nothing (the value is cleared), not the parameter of that name on another element.
            Assert.AreEqual("", RenderEdge(m, "{{ ServesRoom.Number }}", "sign2"));
        }

        [TestMethod]
        public void TemplateLoopsOverARelationshipWithSeveralEnds()
        {
            var m = SignModel();
            Assert.AreEqual("S1, S2", RenderEdge(m, "{% for s in ServedBy %}{{ s.Mark }}{% unless forloop.last %}, {% endunless %}{% endfor %}", "room"));
            Assert.AreEqual("2", RenderEdge(m, "{{ ServedBy | size }}", "room"));
        }

        // ── RelationshipSet (saved Relationship Viewer filters) ──────────────

        [TestMethod]
        public void RelationshipSetShowsInPickedOrMatchingViews()
        {
            var set = new RelationshipSet();
            Assert.IsTrue(set.AllViews);
            Assert.IsTrue(set.ShowsIn("any", "Level 1", out _));
            set.Views.Add(new MarkerSet.ViewRef { UniqueId = "v1", Name = "WF Level 1" });
            Assert.IsTrue(set.ShowsIn("v1", "renamed", out _));
            Assert.IsFalse(set.ShowsIn("v2", "Level 2", out _));
            set.ViewRegex = "^wf ";
            Assert.IsTrue(set.ShowsIn("v3", "WF Level 3", out _));
            Assert.AreEqual("1 view + names matching ^wf", set.ViewsSummary);
            set.ViewRegex = "(";
            Assert.IsFalse(set.ShowsIn("v3", "WF Level 3", out string err));
            Assert.IsNotNull(err);
        }

        [TestMethod]
        public void RelationshipSetRoundTripsAndClonesDeeply()
        {
            var set = new RelationshipSet { Name = "Signs to rooms", HiddenTypes = { "level", "type" } };
            set.FromFilter.Children.Add(RuleFilterNode.NewRule("Category", "one_of", "Signage"));
            var json = JsonConvert.SerializeObject(set);
            var back = JsonConvert.DeserializeObject<RelationshipSet>(json);
            Assert.AreEqual("Signage", back.FromFilter.Children[0].Value);
            CollectionAssert.AreEqual(new[] { "level", "type" }, back.HiddenTypes);
            Assert.IsNull(JObject.Parse(json)["Published"]);   // where it came from is never saved
            var copy = set.Clone();
            copy.FromFilter.Children[0].Value = "Doors";
            copy.HiddenTypes.Add("room");
            Assert.AreEqual("Signage", set.FromFilter.Children[0].Value);
            Assert.AreEqual(2, set.HiddenTypes.Count);
        }

        [TestMethod]
        public void EdgeKeyIsTypeFromTo()
        {
            var e = new GraphEdge { TypeKey = "room", FromId = 12, ToId = 34 };
            Assert.AreEqual("room|12|34", e.Key);
        }
    }
}
