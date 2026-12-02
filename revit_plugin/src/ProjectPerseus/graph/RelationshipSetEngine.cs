using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using ProjectPerseus.federator;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.revit;
using ProjectPerseus.util;
using Element = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Draws the switched-on Relationship Viewer sets (graph/RelationshipSetStore) in the active view, whether or not
    /// the panel is open, like markers/MarkerEngine does for marker sets: for each enabled set that shows in the view
    /// (picked views / view name pattern), the view's relationships (GraphCollector.CollectView with the set's Show edges
    /// of filter) minus its hidden types, kept when both ends pass its From / To filters, as arrows on the "graphsets"
    /// layer of federator/ChangeHighlightServer. Re-evaluated at idle after a view switch, a model change or a set
    /// change (debounced; the gap grows with how long an evaluation takes), never while saving / syncing (DocumentSettle).
    /// Feature switch "graph".
    /// </summary>
    internal static class RelationshipSetEngine
    {
        internal const string Layer = "graphsets";

        private static bool _dirty = true;
        private static bool _badgesPending = true;
        private static DateTime _due = DateTime.MinValue;
        private static TimeSpan _gap = TimeSpan.FromMilliseconds(400);
        private static bool _drawn;
        private static string _lastNote = "";

        /// <summary>What the last evaluation drew ("" = nothing), for the panel's status.</summary>
        internal static string LastSummary { get; private set; } = "";

        internal static void Subscribe(UIControlledApplication app)
        {
            app.Idling += OnIdling;
            app.ViewActivated += OnViewActivated;
            RelationshipSetStore.Changed += () => MarkDirty(TimeSpan.Zero);
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            app.Idling -= OnIdling;
            app.ViewActivated -= OnViewActivated;
        }

        private static void OnViewActivated(object sender, ViewActivatedEventArgs e) => MarkDirty(TimeSpan.Zero);

        /// <summary>Re-evaluate at the next idle after <paramref name="delay"/> (model changes pass a short delay).</summary>
        internal static void MarkDirty(TimeSpan delay)
        {
            _dirty = true;
            var due = DateTime.UtcNow + delay;
            if (due > _due) _due = due;
        }

        private static void OnIdling(object sender, IdlingEventArgs e)
        {
            if (_badgesPending && sender is UIApplication first)
            {
                _badgesPending = false;
                GraphBadges.EnsureStarted(first.MainWindowHandle);   // arrows clickable from the first idle on
            }
            if (!_dirty || DateTime.UtcNow < _due) return;
            try
            {
                var uiapp = sender as UIApplication;
                var uidoc = uiapp?.ActiveUIDocument;
                var doc = uidoc?.Document;
                if (doc == null || doc.IsFamilyDocument) { _dirty = false; Clear(uidoc); return; }
                if (!DocumentSettle.IsSettled(doc)) { _due = DateTime.UtcNow.AddSeconds(2); return; }
                _dirty = false;
                string guid = null;
                try { guid = ModelGuidStorage.TryGet(doc); } catch { /* no model id */ }
                RelationshipSetStore.SetActiveSource(guid);
                var view = uidoc.ActiveView;
                var sets = view == null ? new List<RelationshipSet>()
                    : RelationshipSetStore.AllSets.Where(s => s.Enabled && s.ShowsIn(view.UniqueId, view.Name, out _)).ToList();
                if (sets.Count == 0)
                {
                    Clear(uidoc);
                    LastSummary = "";
                    string none = $"none|{view?.Id.GetIdValue()}";
                    if (none != _lastNote && RelationshipSetStore.AnyEnabled)
                    {
                        _lastNote = none;
                        Log.Info($"[RelationshipSets] '{view?.Name}': no switched-on set shows in this view ({string.Join("; ", RelationshipSetStore.AllSets.Where(s => s.Enabled).Select(s => $"{s.Name}: {s.ViewsSummary}"))})");
                    }
                    return;
                }

                var clock = Stopwatch.StartNew();
                var catalog = EdgeTypeCatalog.For(guid);
                var links = new List<ChangeHighlightServer.Link>();
                var keys = new HashSet<string>();
                int edges = 0;
                foreach (var set in sets)
                {
                    var hiddenTypes = new HashSet<string>(set.HiddenTypes ?? new List<string>());
                    var result = GraphCollector.CollectView(doc, view, set.ShowFilter, catalog, k => !hiddenTypes.Contains(k));
                    var shown = Shown(doc, result, set);
                    edges += shown.Count;
                    foreach (var l in GraphScene.Links(result, shown, catalog.Get, null))
                        if (keys.Add(l.Key)) links.Add(l);
                }
                ChangeHighlightController.ShowLinks(Layer, doc, links);
                _drawn = links.Count > 0;
                uidoc.RefreshActiveView();
                clock.Stop();
                // Slow views (thousands of elements): leave Revit room between evaluations.
                _gap = TimeSpan.FromMilliseconds(Math.Max(400, Math.Min(10000, clock.ElapsedMilliseconds * 2)));
                LastSummary = $"{sets.Count} set(s) in this view: {edges} relationship(s), {links.Count} drawn";
                string note = $"{view.Id.GetIdValue()}|{sets.Count}|{edges}|{links.Count}";
                if (note != _lastNote || clock.ElapsedMilliseconds > 500)
                {
                    _lastNote = note;
                    Log.Info($"[RelationshipSets] '{view.Name}': {LastSummary} in {clock.ElapsedMilliseconds} ms");
                }
            }
            catch (Exception ex)
            {
                _dirty = false;
                Log.Warn($"[RelationshipSets] evaluation failed: {ex.Message}");
            }
        }

        /// <summary>A model change: re-evaluate after a pause (scaled by how long the last evaluation took).</summary>
        internal static void OnModelChanged()
        {
            if (!_drawn && !RelationshipSetStore.AnyEnabled) return;
            MarkDirty(TimeSpan.FromMilliseconds(Math.Max(800, _gap.TotalMilliseconds)));
        }

        private static void Clear(UIDocument uidoc)
        {
            if (!_drawn) return;
            ChangeHighlightController.ShowLinks(Layer, null, null);
            _drawn = false;
            try { uidoc?.RefreshActiveView(); } catch { /* no view */ }
        }

        /// <summary>
        /// The edges of a collection that a set shows: type not hidden, both ends passing its From / To filters (each
        /// element evaluated once). Also used by the panel when it previews a set.
        /// </summary>
        internal static List<GraphEdge> Shown(Document doc, GraphCollector.Result result, RelationshipSet set)
        {
            var hidden = new HashSet<string>(set.HiddenTypes ?? new List<string>());
            var fromCache = new Dictionary<long, bool>();
            var toCache = new Dictionary<long, bool>();
            bool Passes(RuleFilterNode f, long id, Dictionary<long, bool> cache)
            {
                if (RuleFilter.IsEmpty(f)) return true;
                if (cache.TryGetValue(id, out bool ok)) return ok;
                var el = id == 0 ? null : doc.GetElement(RevitExtensions.CreateId(id));
                ok = el != null && RuleFilter.Matches(f, ElementFacts.Of(el));
                cache[id] = ok;
                return ok;
            }
            return (result?.Edges ?? new List<GraphEdge>())
                .Where(e => !hidden.Contains(e.TypeKey) && Passes(set.FromFilter, e.FromId, fromCache) && Passes(set.ToFilter, e.ToId, toCache))
                .ToList();
        }
    }
}
