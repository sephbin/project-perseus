using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.revit;
using Element = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// The authored relationships of an open model, both stores read (plugin data folded by graph/EdgeFold, and the
    /// locked parameters of graph/ParameterEdgeStore), so relationships still sitting in the other store after a type's
    /// storage changed are shown (Misplaced) and can be moved. Forward (from -> edges) and inverse (to -> edges) maps,
    /// with a status per edge: ok, stale (parameter store: the to element's name changed), broken (to element gone),
    /// cardinality (more than the type allows at one end). Built on demand, rebuilt after any change to the model
    /// (graph/GraphController marks it dirty). API context only.
    /// </summary>
    internal sealed class GraphIndex
    {
        internal const string Ok = "", Stale = "stale", Broken = "broken", TooMany = "cardinality";

        /// <summary>One stored relationship.</summary>
        internal sealed class StoredEdge
        {
            internal GraphEdgeType Type;
            internal long FromId, ToId;            // ToId 0 = the to element is gone
            internal string FromUid, ToUid, ToName, Author;
            internal string Store;                 // GraphEdgeType.PluginData | Parameter
            internal string Status = Ok;
            internal string Key => $"{Type.Key}|{FromId}|{(ToId != 0 ? ToId.ToString() : "?" + ToName)}";
            /// <summary>Stored in the store its type doesn't use (now).</summary>
            internal bool Misplaced => Store != (Type.Storage ?? GraphEdgeType.PluginData);
        }

        private static readonly Dictionary<Document, GraphIndex> _all = new Dictionary<Document, GraphIndex>();
        private static readonly HashSet<Document> _dirty = new HashSet<Document>();

        internal string DocGuid { get; private set; }
        internal EdgeTypeCatalog Catalog { get; private set; }
        internal IReadOnlyList<StoredEdge> All => _edges;
        private readonly List<StoredEdge> _edges = new List<StoredEdge>();
        private readonly Dictionary<long, List<StoredEdge>> _out = new Dictionary<long, List<StoredEdge>>();
        private readonly Dictionary<long, List<StoredEdge>> _in = new Dictionary<long, List<StoredEdge>>();
        private static readonly List<StoredEdge> None = new List<StoredEdge>();

        internal IReadOnlyList<StoredEdge> Out(long fromId) => _out.TryGetValue(fromId, out var l) ? l : None;
        internal IReadOnlyList<StoredEdge> In(long toId) => _in.TryGetValue(toId, out var l) ? l : None;
        internal IEnumerable<StoredEdge> OfType(string key) => _edges.Where(e => e.Type.Key == key);

        /// <summary>The model's index, rebuilt first when the model changed since it was built.</summary>
        internal static GraphIndex For(Document doc)
        {
            if (doc == null || !doc.IsValidObject) return null;
            string guid = null;
            try { guid = ModelGuidStorage.TryGet(doc); } catch { /* no model id */ }
            lock (_all)
            {
                if (_all.TryGetValue(doc, out var idx) && !_dirty.Contains(doc) && idx.DocGuid == guid &&
                    ReferenceEquals(idx.Catalog?.Source, EdgeTypesCache.Get(guid))) return idx;
            }
            var built = Build(doc, guid);
            lock (_all)
            {
                _all[doc] = built;
                _dirty.Remove(doc);
            }
            return built;
        }

        /// <summary>The model changed: rebuild on next use (cheap; called from DocumentChanged).</summary>
        internal static void Invalidate(Document doc)
        {
            if (doc == null) return;
            lock (_all) _dirty.Add(doc);
        }

        internal static void Forget(Document doc)
        {
            if (doc == null) return;
            lock (_all) { _all.Remove(doc); _dirty.Remove(doc); }
        }

        private static GraphIndex Build(Document doc, string guid)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var idx = new GraphIndex { DocGuid = guid, Catalog = EdgeTypeCatalog.For(guid) };
            var types = idx.Catalog.All.Where(t => t.Source == EdgeSource.Authored).ToDictionary(t => t.Key);
            if (types.Count == 0) return idx;
            try { idx.ReadPluginData(doc, types); }
            catch (Exception ex) { Log.Warn($"[Graph] reading relationship records failed: {ex.Message}"); }
            foreach (var t in types.Values)
            {
                try { idx.ReadParameter(doc, t); }
                catch (Exception ex) { Log.Info($"[Graph] reading '{t.Key}' parameters: {ex.Message}"); }
            }
            idx.Finish();
            if (clock.ElapsedMilliseconds > 300)
                Log.Info($"[Graph] relationship index: {idx._edges.Count} edge(s) of {types.Count} type(s) in {clock.ElapsedMilliseconds} ms");
            return idx;
        }

        private void ReadPluginData(Document doc, Dictionary<string, GraphEdgeType> types)
        {
            var events = EdgeLog.All(doc);
            if (events.Count == 0) return;
            foreach (var e in EdgeFold.Fold(events, k => types.TryGetValue(k, out var t) && EdgeFold.SingleFrom(t.Cardinality)))
            {
                if (!types.TryGetValue(e.Type, out var type)) continue;   // type deleted / switched off: not shown
                var from = doc.GetElement(e.From);
                if (from == null) continue;                               // its holder is gone: nothing to show
                var to = string.IsNullOrEmpty(e.To) ? null : doc.GetElement(e.To);
                Add(new StoredEdge
                {
                    Type = type, FromId = from.Id.GetIdValue(), FromUid = e.From,
                    ToId = to?.Id.GetIdValue() ?? 0, ToUid = e.To, ToName = to != null ? ElementNames.Of(to) : e.ToName,
                    Author = e.Author, Store = GraphEdgeType.PluginData, Status = to == null ? Broken : Ok,
                });
            }
        }

        private void ReadParameter(Document doc, GraphEdgeType t)
        {
            string name = ParameterEdgeStore.NameIn(doc, t);
            foreach (var from in ParameterEdgeStore.Holders(doc, name))
            {
                foreach (var r in ParameterEdgeStore.Read(from, name))
                {
                    var to = r.Id > 0 ? doc.GetElement(RevitExtensions.CreateId(r.Id)) : null;
                    string status = to == null ? Broken : !string.IsNullOrEmpty(r.Name) && !string.Equals(ElementNames.Of(to), r.Name, StringComparison.Ordinal) ? Stale : Ok;
                    Add(new StoredEdge
                    {
                        Type = t, FromId = from.Id.GetIdValue(), FromUid = from.UniqueId,
                        ToId = to?.Id.GetIdValue() ?? 0, ToUid = to?.UniqueId, ToName = to != null ? ElementNames.Of(to) : r.Name,
                        Store = GraphEdgeType.Parameter, Status = status,
                    });
                }
            }
        }

        private void Add(StoredEdge e)
        {
            _edges.Add(e);
            if (!_out.TryGetValue(e.FromId, out var o)) _out[e.FromId] = o = new List<StoredEdge>();
            o.Add(e);
            if (e.ToId == 0) return;
            if (!_in.TryGetValue(e.ToId, out var i)) _in[e.ToId] = i = new List<StoredEdge>();
            i.Add(e);
        }

        // More edges at one end than the type allows (several users, both stores, or edits outside Perseus).
        private void Finish()
        {
            foreach (var g in _edges.GroupBy(e => e.Type.Key))
            {
                var type = g.First().Type;
                if (EdgeFold.SingleFrom(type.Cardinality))
                    foreach (var grp in g.GroupBy(e => e.FromId).Where(x => x.Count() > 1))
                        foreach (var e in grp) if (e.Status == Ok) e.Status = TooMany;
                if (EdgeFold.SingleTo(type.Cardinality))
                    foreach (var grp in g.Where(e => e.ToId != 0).GroupBy(e => e.ToId).Where(x => x.Count() > 1))
                        foreach (var e in grp) if (e.Status == Ok) e.Status = TooMany;
            }
        }

        // ── template lookups (ids/RelatedValueResolver) ─────────────────────────

        /// <summary>
        /// The edge type a template name means: its Name (forward, from the 'from' element) or InverseName (inverse, from
        /// the 'to' element); null when no authored type uses the name.
        /// </summary>
        internal GraphEdgeType TypeNamed(string name, out bool inverse)
        {
            inverse = false;
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var t in Catalog.All)
            {
                if (t.Source != EdgeSource.Authored) continue;
                if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) return t;
                if (!string.IsNullOrEmpty(t.InverseName) && string.Equals(t.InverseName, name, StringComparison.OrdinalIgnoreCase)) { inverse = true; return t; }
            }
            return null;
        }

        /// <summary>Template names of the authored types (forward and inverse).</summary>
        internal IEnumerable<string> TemplateNames =>
            Catalog.All.Where(t => t.Source == EdgeSource.Authored)
                   .SelectMany(t => new[] { t.Name, t.InverseName }).Where(n => !string.IsNullOrWhiteSpace(n));

        /// <summary>True when the name reads one element (forward of a single-from type, inverse of a single-to type).</summary>
        internal static bool IsSingle(GraphEdgeType t, bool inverse) =>
            inverse ? EdgeFold.SingleTo(t.Cardinality) : EdgeFold.SingleFrom(t.Cardinality);

        /// <summary>Element ids at the other end of an element's edges of a type (forward: targets, inverse: sources).</summary>
        internal List<long> Ends(long elementId, GraphEdgeType t, bool inverse) =>
            (inverse ? In(elementId) : Out(elementId))
                .Where(e => e.Type.Key == t.Key && (inverse ? e.FromId != 0 : e.ToId != 0))
                .Select(e => inverse ? e.FromId : e.ToId).Distinct().ToList();
    }
}
