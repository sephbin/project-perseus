using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.models;
using ProjectPerseus.revit;
using ProjectPerseus.util;
using Element = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// The edges the Graph panel shows. Selection scope (Collect): each seed's outgoing and incoming derived edges,
    /// optionally a second hop from the elements reached (not through levels / types, which connect everything).
    /// Active view scope (CollectView): the outgoing edges of every element in the view (incoming would only repeat
    /// them, both ends being in the view, and would mean a search per room). Both keep only seeds passing the panel's
    /// "Show edges of" filter, record every candidate's category (for its tick list) and are capped. Also records each
    /// node's name, category and anchor (what arrows attach to). API context only.
    /// </summary>
    internal static class GraphCollector
    {
        /// <summary>Most edges collected in one go; past it the result says Truncated.</summary>
        internal const int MaxEdges = 2000;
        /// <summary>Most incoming edges per element (a room with 600 chairs lists the first 300).</summary>
        internal const int MaxIncomingPerNode = 300;
        /// <summary>Most elements of the active view whose edges are collected.</summary>
        internal const int MaxViewSeeds = 20000;
        internal const int MaxCandidates = 20000;

        internal sealed class Node
        {
            internal long Id;
            internal string Name, Category;
            /// <summary>Arrow anchor box in host feet (rooms: a small box at the room point); null = can't be drawn.</summary>
            internal double[] Min, Max;
        }

        internal sealed class Result
        {
            internal readonly List<GraphEdge> Edges = new List<GraphEdge>();
            internal readonly Dictionary<long, Node> Nodes = new Dictionary<long, Node>();
            internal readonly HashSet<long> Seeds = new HashSet<long>();
            /// <summary>Category -> count of the candidate elements before the "Show edges of" filter.</summary>
            internal readonly Dictionary<string, int> CandidateCategories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Candidate element ids (before the filter; at most MaxCandidates), sampled by the filter editor.</summary>
            internal readonly List<long> Candidates = new List<long>();
            /// <summary>Candidates the filter left out.</summary>
            internal int FilteredOut;
            internal bool Truncated;
        }

        /// <summary>Selection scope: edges around <paramref name="seeds"/> that pass <paramref name="show"/>.</summary>
        /// <param name="wanted">Edge type keys to collect (null = all): the panel's / set's hidden types are never worked out,
        /// so they neither cost time nor use up the caps.</param>
        internal static Result Collect(Document doc, ICollection<ElementId> seeds, int hops, RuleFilterNode show, EdgeTypeCatalog catalog = null,
                                       Func<string, bool> wanted = null)
        {
            var result = new Result();
            if (doc == null || seeds == null) return result;
            var index = GraphIndex.For(doc);
            var rel = new DerivedRelations(doc);
            var seen = new HashSet<string>();
            var frontier = new List<Element>();
            foreach (var id in seeds)
            {
                var el = doc.GetElement(id);
                if (el == null || !Passes(result, el, show)) continue;
                result.Seeds.Add(id.GetIdValue());
                frontier.Add(el);
            }
            var expanded = new HashSet<long>();
            for (int hop = 0; hop < Math.Max(1, hops) && frontier.Count > 0; hop++)
            {
                var next = new List<Element>();
                foreach (var el in frontier)
                {
                    if (!expanded.Add(el.Id.GetIdValue())) continue;
                    AuthoredEdges(result, seen, doc, el, index, true, next, wanted);   // first: never lost to a cap
                    foreach (var (key, to) in rel.Outgoing(el, wanted))
                        if (AddEdge(result, seen, key, el, to) && !DerivedEdgeTypes.IsHub(key)) next.Add(to);
                    foreach (var (key, from) in rel.Incoming(el, MaxIncomingPerNode, out bool cut, wanted))
                    {
                        if (AddEdge(result, seen, key, from, el) && !DerivedEdgeTypes.IsHub(key)) next.Add(from);
                        result.Truncated |= cut;
                    }
                    CollectionEdges(result, seen, doc, el, catalog, true, next, wanted);
                    if (result.Edges.Count >= MaxEdges) { result.Truncated = true; return result; }
                }
                frontier = next;
            }
            return result;
        }

        /// <summary>
        /// Active view scope: the outgoing edges of the model elements in <paramref name="view"/> (rooms and spaces
        /// included) that pass <paramref name="show"/>, at most MaxViewSeeds of them.
        /// </summary>
        internal static Result CollectView(Document doc, View view, RuleFilterNode show, EdgeTypeCatalog catalog = null,
                                           Func<string, bool> wanted = null)
        {
            var result = new Result();
            if (doc == null || view == null) return result;
            var index = GraphIndex.For(doc);
            var rel = new DerivedRelations(doc);
            var seen = new HashSet<string>();
            IEnumerable<Element> inView;
            try { inView = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType(); }
            catch (Exception ex)
            {
                logging.Log.Info($"[Graph] elements of view '{view.Name}': {ex.Message}");
                return result;
            }
            // 1. The elements of the view passing Show edges of.
            var seeds = new List<Element>();
            foreach (var el in inView)
            {
                var cat = el.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model || el.ViewSpecific) continue;
                if (!Passes(result, el, show)) continue;
                if (seeds.Count >= MaxViewSeeds) { result.Truncated = true; break; }
                result.Seeds.Add(el.Id.GetIdValue());
                seeds.Add(el);
            }
            // 2. Your own relationships of every seed first (index lookups: cheap, and never lost to the cap).
            foreach (var el in seeds) AuthoredEdges(result, seen, doc, el, index, false, null, wanted);
            // 3. Collections and Revit's own relationships (only the types shown), until the cap.
            foreach (var el in seeds)
            {
                if (result.Edges.Count >= MaxEdges) { result.Truncated = true; break; }
                CollectionEdges(result, seen, doc, el, catalog, false, null, wanted);
                foreach (var (key, to) in rel.Outgoing(el, wanted)) AddEdge(result, seen, key, el, to);
            }
            return result;
        }

        /// <summary>
        /// Reference collections as edges (EdgeTypeCatalog "collection:Name", owner -> member): the element's own members
        /// when it is an owner (or its type is, for collections on types), and with <paramref name="incoming"/> the
        /// owners holding it when it is an allowed member. Read from the locked collection parameters (collections/).
        /// </summary>
        private static void CollectionEdges(Result r, HashSet<string> seen, Document doc, Element el, EdgeTypeCatalog catalog, bool incoming, List<Element> next,
                                            Func<string, bool> wanted = null)
        {
            if (catalog == null || catalog.Collections.Count == 0) return;
            foreach (var c in catalog.Collections)
            {
                string key = EdgeTypeCatalog.CollectionPrefix + c.Name;
                if (wanted != null && !wanted(key)) continue;
                try
                {
                    string membersName = collections.CollectionStore.MembersName(doc, c);
                    Element owner = collections.CollectionStore.IsOwner(el, c) ? el : null;
                    if (owner == null && c.OnType && !(el is ElementType))
                    {
                        var type = doc.GetElement(el.GetTypeId());
                        if (collections.CollectionStore.IsOwner(type, c)) owner = type;
                    }
                    if (owner != null)
                    {
                        foreach (var m in collections.CollectionStore.ReadMembers(owner, c, membersName, out _))
                        {
                            var member = m.Id > 0 ? doc.GetElement(RevitExtensions.CreateId(m.Id)) : null;
                            if (member != null && AddEdge(r, seen, key, owner, member)) next?.Add(member);
                        }
                    }
                    if (!incoming || !collections.CollectionStore.IsTarget(el, c)) continue;
                    long id = el.Id.GetIdValue();
                    foreach (var o in collections.CollectionStore.Owners(doc, c))
                    {
                        if (collections.CollectionStore.ReadMembers(o, c, membersName, out _).Any(m => m.Id == id) && AddEdge(r, seen, key, o, el))
                            next?.Add(o);
                        if (r.Edges.Count >= MaxEdges) { r.Truncated = true; return; }
                    }
                }
                catch (Exception ex) { logging.Log.Info($"[Graph] collection {c.Name} edges of {el.Id.GetIdValue()}: {ex.Message}"); }
            }
        }

        /// <summary>
        /// Authored relationships (graph/GraphIndex, both stores) of the element: what it points at and, with
        /// <paramref name="incoming"/>, what points at it. An edge whose to element is gone is listed (status broken) but
        /// has no node, so it isn't drawn.
        /// </summary>
        private static void AuthoredEdges(Result r, HashSet<string> seen, Document doc, Element el, GraphIndex index, bool incoming, List<Element> next,
                                          Func<string, bool> wanted = null)
        {
            if (index == null || index.All.Count == 0) return;
            long id = el.Id.GetIdValue();
            var edges = index.Out(id).AsEnumerable();
            if (incoming) edges = edges.Concat(index.In(id));
            if (wanted != null) edges = edges.Where(s => wanted(s.Type.Key));
            foreach (var s in edges.ToList())
            {
                if (r.Edges.Count >= MaxEdges) { r.Truncated = true; return; }
                var from = s.FromId == id ? el : doc.GetElement(RevitExtensions.CreateId(s.FromId));
                var to = s.ToId == 0 ? null : s.ToId == id ? el : doc.GetElement(RevitExtensions.CreateId(s.ToId));
                if (from == null) continue;
                var e = new GraphEdge { TypeKey = s.Type.Key, FromId = s.FromId, ToId = s.ToId, Status = s.Status, Store = s.Store, Stored = s };
                if (!seen.Add(e.Key + "|" + s.Store)) continue;
                var a = NodeOf(r, from);
                e.FromName = a.Name; e.FromCategory = a.Category;
                if (to != null)
                {
                    var b = NodeOf(r, to);
                    e.ToName = b.Name; e.ToCategory = b.Category;
                    if (next != null) next.Add(to == el ? from : to);
                }
                else { e.ToName = "⚠ missing: " + (s.ToName ?? "?"); e.ToCategory = ""; }
                r.Edges.Add(e);
            }
        }

        // Records the candidate (category count, id for the editor's sample), then applies the rule filter.
        private static bool Passes(Result r, Element el, RuleFilterNode show)
        {
            string cat = CategoryOf(el);
            r.CandidateCategories.TryGetValue(cat, out int n);
            r.CandidateCategories[cat] = n + 1;
            if (r.Candidates.Count < MaxCandidates) r.Candidates.Add(el.Id.GetIdValue());
            if (RuleFilter.IsEmpty(show)) return true;
            bool ok = RuleFilter.Matches(show, ElementFacts.Of(el));
            if (!ok) r.FilteredOut++;
            return ok;
        }

        internal static string CategoryOf(Element el) => el.Category?.Name ?? (el is ElementType ? "Type" : "");

        private static bool AddEdge(Result r, HashSet<string> seen, string key, Element from, Element to)
        {
            if (from == null || to == null || r.Edges.Count >= MaxEdges) return false;
            var e = new GraphEdge { TypeKey = key, FromId = from.Id.GetIdValue(), ToId = to.Id.GetIdValue() };
            if (!seen.Add(e.Key)) return false;
            var a = NodeOf(r, from);
            var b = NodeOf(r, to);
            e.FromName = a.Name; e.FromCategory = a.Category;
            e.ToName = b.Name; e.ToCategory = b.Category;
            if (key == DerivedEdgeTypes.Host) e.ToPoint = NearestOnHost(from, to);
            r.Edges.Add(e);
            return true;
        }

        private static Node NodeOf(Result r, Element el)
        {
            long id = el.Id.GetIdValue();
            if (r.Nodes.TryGetValue(id, out var n)) return n;
            n = new Node { Id = id, Name = Describe(el), Category = CategoryOf(el) };
            Anchor(el, n);
            r.Nodes[id] = n;
            return n;
        }

        /// <summary>"Name" plus the number for rooms / spaces ("101 Office"), the family for instances ("Door: 900x2100").</summary>
        internal static string Describe(Element el)
        {
            try
            {
                if (el is SpatialElement sp)
                {
                    string num = sp.Number, name = sp.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? sp.Name;
                    return string.IsNullOrWhiteSpace(num) ? name : $"{num} {name}";
                }
                if (el is FamilyInstance fi)
                {
                    string fam = fi.Symbol?.FamilyName;
                    string type = ElementNames.Of(el);
                    return string.IsNullOrEmpty(fam) ? type : $"{fam}: {type}";
                }
                if (el is FamilySymbol fs) return $"{fs.FamilyName}: {fs.Name}";
                return ElementNames.Of(el);
            }
            catch { return $"#{el.Id.GetIdValue()}"; }
        }

        // What an arrow attaches to: rooms / spaces / areas at their location point (their box would swallow the
        // elements inside them, leaving nothing to draw between), everything else its model bounding box.
        private static void Anchor(Element el, Node n)
        {
            try
            {
                if (el is ElementType || el is Level) return;
                if (el is SpatialElement && el.Location is LocationPoint lp)
                {
                    const double r = 0.3;
                    var p = lp.Point;
                    n.Min = new[] { p.X - r, p.Y - r, p.Z };
                    n.Max = new[] { p.X + r, p.Y + r, p.Z + 2 * r };
                    return;
                }
                var box = el.get_BoundingBox(null);
                if (box == null) return;
                var t = box.Transform ?? Transform.Identity;
                double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
                for (int i = 0; i < 8; i++)
                {
                    var q = t.OfPoint(new XYZ((i & 1) == 0 ? box.Min.X : box.Max.X, (i & 2) == 0 ? box.Min.Y : box.Max.Y, (i & 4) == 0 ? box.Min.Z : box.Max.Z));
                    x0 = Math.Min(x0, q.X); y0 = Math.Min(y0, q.Y); z0 = Math.Min(z0, q.Z);
                    x1 = Math.Max(x1, q.X); y1 = Math.Max(y1, q.Y); z1 = Math.Max(z1, q.Z);
                }
                n.Min = new[] { x0, y0, z0 };
                n.Max = new[] { x1, y1, z1 };
            }
            catch { n.Min = n.Max = null; }
        }

        // Hosted family -> the point of its host's location line nearest to it (a wall's whole box would put the arrow
        // at the middle of a long wall); null for hosts without a line (floors, ceilings: their box is used).
        private static double[] NearestOnHost(Element from, Element host)
        {
            try
            {
                if (!(host.Location is LocationCurve lc) || lc.Curve == null) return null;
                var p = DerivedRelations.PointOf(from);
                if (p == null) return null;
                var hit = lc.Curve.Project(p);
                if (hit == null) return null;
                var q = hit.XYZPoint;
                return new[] { q.X, q.Y, p.Z };
            }
            catch { return null; }
        }
    }
}
