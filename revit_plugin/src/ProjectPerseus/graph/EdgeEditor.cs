using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.collections;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.revit;
using ProjectPerseus.util;
using Element = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// The one way authored relationships are written (Graph panel, store moves; later the Grasshopper components):
    /// collect edits with Connect / Disconnect / Move, then Apply writes them in one transaction (one undo step).
    /// Checks: the type's From / To rule filters, no edge to itself, the type's cardinality (a single-target type
    /// replaces the old target; a 'to' end that takes one edge refuses a second), and for the parameter store that the
    /// from element isn't checked out by someone else. Parameters of the parameter store are created first (outside the
    /// transaction). After Apply both ends are queued for Auto Parameters (templates reading the relationship) and the
    /// index is rebuilt on next use. API context only.
    /// </summary>
    internal sealed class EdgeEditor
    {
        internal const string TransactionName = "Perseus: Edit relationships";

        private sealed class Op
        {
            internal GraphEdgeType Type;
            internal string Store;
            internal bool Add;
            internal Element From, To;                 // To null on remove = by ToRef, or all of the type when ToRef is null too
            internal GraphIndex.StoredEdge Stored;     // remove of an existing edge (also when its to element is gone)
            internal bool All;
        }

        private readonly Document _doc;
        private readonly GraphIndex _index;
        private readonly List<Op> _ops = new List<Op>();

        /// <summary>Why edits were refused (one line each), filled by Connect / Disconnect and Apply.</summary>
        internal List<string> Refused { get; } = new List<string>();
        /// <summary>Notes for the user (replaced targets...).</summary>
        internal List<string> Notes { get; } = new List<string>();

        internal EdgeEditor(Document doc, GraphIndex index)
        {
            _doc = doc;
            _index = index;
        }

        internal int Count => _ops.Count;

        private static string StoreOf(GraphEdgeType t) => t.Storage ?? GraphEdgeType.PluginData;

        /// <summary>Null when the element may be the 'from' end of the type, else why not.</summary>
        internal static string FromProblem(GraphEdgeType t, Element el)
        {
            if (el == null) return "No element.";
            if (!RuleFilter.Matches(t.FromFilter, ElementFacts.Of(el)))
                return $"'{GraphCollector.Describe(el)}' isn't one of the elements '{t.Label}' starts from ({Describe(t.FromFilter)}).";
            return null;
        }

        /// <summary>Null when the element may be the 'to' end of the type, else why not.</summary>
        internal static string ToProblem(GraphEdgeType t, Element el)
        {
            if (el == null) return "No element.";
            if (!RuleFilter.Matches(t.ToFilter, ElementFacts.Of(el)))
                return $"'{GraphCollector.Describe(el)}' isn't one of the elements '{t.Label}' points at ({Describe(t.ToFilter)}).";
            return null;
        }

        private static string Describe(RuleFilterNode f) => RuleFilter.IsEmpty(f) ? "any element" : RuleFilter.Describe(f);

        // The parameter store writes the from element: it must not be checked out by someone else.
        private string CheckoutProblem(GraphEdgeType t, Element from) => CheckoutProblem(t, from, StoreOf(t));

        private string CheckoutProblem(GraphEdgeType t, Element from, string store)
        {
            if (store != GraphEdgeType.Parameter || !_doc.IsWorkshared) return null;
            try
            {
                if (WorksharingUtils.GetCheckoutStatus(_doc, from.Id, out string owner) == CheckoutStatus.OwnedByOtherUser)
                    return $"'{GraphCollector.Describe(from)}' is checked out by {owner} ('{t.Label}' is stored on it).";
            }
            catch { /* not workshared enough to tell */ }
            return null;
        }

        /// <summary>Queues from -> to; false (and Refused) when it isn't allowed.</summary>
        internal bool Connect(GraphEdgeType t, Element from, Element to)
        {
            string problem = from != null && to != null && from.Id == to.Id ? "An element can't be related to itself."
                           : FromProblem(t, from) ?? ToProblem(t, to) ?? CheckoutProblem(t, from);
            if (problem == null && EdgeFold.SingleTo(t.Cardinality))
            {
                var holder = _index?.In(to.Id.GetIdValue()).FirstOrDefault(e => e.Type.Key == t.Key && e.FromId != from.Id.GetIdValue());
                if (holder != null)
                {
                    var other = _doc.GetElement(RevitExtensions.CreateId(holder.FromId));
                    problem = $"'{GraphCollector.Describe(to)}' already has '{t.InverseLabel ?? t.Label}' from '{(other != null ? GraphCollector.Describe(other) : "another element")}' " +
                              $"({t.Cardinality.Replace('_', ' ')}): remove that one first.";
                }
            }
            if (problem != null) { Refused.Add(problem); return false; }
            var existing = _index?.Out(from.Id.GetIdValue()).Where(e => e.Type.Key == t.Key).ToList() ?? new List<GraphIndex.StoredEdge>();
            if (existing.Any(e => e.ToId == to.Id.GetIdValue() && !e.Misplaced))
            {
                Notes.Add($"'{GraphCollector.Describe(from)}' already '{t.Label}' '{GraphCollector.Describe(to)}': nothing to add.");
                return true;
            }
            if (EdgeFold.SingleFrom(t.Cardinality))
            {
                foreach (var e in existing.Where(e => e.ToId != to.Id.GetIdValue()))
                {
                    _ops.Add(new Op { Type = t, Store = e.Store, Add = false, From = from, Stored = e });
                    Notes.Add($"'{GraphCollector.Describe(from)}': '{e.ToName}' replaced by '{GraphCollector.Describe(to)}'.");
                }
            }
            _ops.Add(new Op { Type = t, Store = StoreOf(t), Add = true, From = from, To = to });
            return true;
        }

        /// <summary>Queues removing a stored edge.</summary>
        internal bool Disconnect(GraphIndex.StoredEdge e)
        {
            var from = _doc.GetElement(RevitExtensions.CreateId(e.FromId));
            if (from == null) { Refused.Add($"The element holding '{e.Type.Label}' is gone."); return false; }
            string problem = CheckoutProblem(e.Type, from, e.Store);
            if (problem != null) { Refused.Add(problem); return false; }
            _ops.Add(new Op { Type = e.Type, Store = e.Store, Add = false, From = from, Stored = e });
            return true;
        }

        /// <summary>Queues moving the stored edges of a type into the store the type uses now (both stores read).</summary>
        internal int MoveToConfiguredStore(GraphEdgeType t)
        {
            int n = 0;
            foreach (var e in _index.OfType(t.Key).Where(x => x.Misplaced).ToList())
            {
                var from = _doc.GetElement(RevitExtensions.CreateId(e.FromId));
                if (from == null) continue;
                string problem = CheckoutProblem(t, from) ?? CheckoutProblem(t, from, e.Store);
                if (problem != null) { Refused.Add(problem); continue; }
                _ops.Add(new Op { Type = t, Store = e.Store, Add = false, From = from, Stored = e });
                var to = e.ToId != 0 ? _doc.GetElement(RevitExtensions.CreateId(e.ToId)) : null;
                if (to != null) _ops.Add(new Op { Type = t, Store = StoreOf(t), Add = true, From = from, To = to });
                n++;
            }
            return n;
        }

        /// <summary>Writes the queued edits (one transaction). Returns how many edits were written; problems in Refused.</summary>
        internal int Apply(string transactionName = TransactionName)
        {
            if (_ops.Count == 0) return 0;
            // Parameters of the parameter store first: SharedParameterManager opens its own transaction.
            foreach (var t in _ops.Where(o => o.Store == GraphEdgeType.Parameter && o.Add).Select(o => o.Type).GroupBy(t => t.Key).Select(g => g.First()))
            {
                try { ParameterEdgeStore.Ensure(_doc, t); }
                catch (Exception ex) { Refused.Add($"'{t.Label}': its parameter couldn't be created ({ex.Message})."); }
            }

            var events = new List<GraphEdgeEvent>();
            var touched = new HashSet<long>();
            int written = 0;
            using (var tx = new Transaction(_doc, transactionName))
            {
                tx.Start();
                try
                {
                    foreach (var o in _ops.Where(o => o.Store == GraphEdgeType.PluginData))
                    {
                        events.Add(new GraphEdgeEvent
                        {
                            Type = o.Type.Key, Op = o.Add ? GraphEdgeEvent.Add : GraphEdgeEvent.Remove, From = o.From.UniqueId,
                            To = o.Add ? o.To.UniqueId : o.Stored?.ToUid,
                            ToName = o.Add ? ElementNames.Of(o.To) : o.Stored?.ToName,
                        });
                        Touch(touched, o);
                        written++;
                    }
                    EdgeLog.Append(_doc, events);

                    foreach (var grp in _ops.Where(o => o.Store == GraphEdgeType.Parameter).GroupBy(o => (o.Type.Key, o.From.Id.GetIdValue())))
                    {
                        var t = grp.First().Type;
                        var from = grp.First().From;
                        string name = ParameterEdgeStore.NameIn(_doc, t);
                        var refs = ParameterEdgeStore.Read(from, name);
                        foreach (var o in grp)
                        {
                            if (o.Add)
                            {
                                if (!ParameterEdgeStore.Multi(t)) refs.Clear();
                                if (!refs.Any(r => r.Id == o.To.Id.GetIdValue())) refs.Add(ParameterEdgeStore.RefTo(o.To));
                            }
                            else if (o.Stored != null)
                                refs.RemoveAll(r => o.Stored.ToId != 0 ? r.Id == o.Stored.ToId : r.Name == o.Stored.ToName);
                            else refs.Clear();
                            Touch(touched, o);
                        }
                        string err = ParameterEdgeStore.Write(from, name, refs, ParameterEdgeStore.Multi(t));
                        if (err != null) Refused.Add(err); else written += grp.Count();
                    }
                    if (tx.Commit() != TransactionStatus.Committed) { Refused.Add("Revit didn't commit the relationship changes."); return 0; }
                }
                catch (Exception ex)
                {
                    if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
                    Log.Warn($"[Graph] writing relationships failed: {ex.Message}");
                    Refused.Add("Couldn't write the relationships: " + ex.Message);
                    return 0;
                }
            }
            GraphIndex.Invalidate(_doc);
            Log.Info($"[Graph] {written} relationship edit(s) written ({events.Count} as plugin data)");
            // Templates reading these relationships (on either end) are refreshed like after any edit.
            ids.IdAutoAssignController.QueueChanged(_doc, touched, "relationships edited");
            _ops.Clear();
            return written;
        }

        private static void Touch(HashSet<long> touched, Op o)
        {
            touched.Add(o.From.Id.GetIdValue());
            if (o.To != null) touched.Add(o.To.Id.GetIdValue());
            if (o.Stored != null && o.Stored.ToId != 0) touched.Add(o.Stored.ToId);
        }
    }
}
