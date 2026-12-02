using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Element = Autodesk.Revit.DB.Element;
using StorageType = Autodesk.Revit.DB.StorageType;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.queue;
using ProjectPerseus.revit;
using ProjectPerseus.ui;
using ProjectPerseus.util;

namespace ProjectPerseus.markers
{
    /// <summary>
    /// Evaluates the enabled marker sets (MarkerSetStore) against the elements visible in the active view and keeps
    /// the result for the overlay: per parameter read by the set's entries, the first entry the element's value
    /// matches gives a mark (ring / square / outline, with its icon, or icon only) - so one element can carry
    /// several marks. Outline marks read the element's view geometry once per evaluation (point-budgeted). Runs on Idling, debounced, only when something changed (view switch,
    /// model edit, sets edited) — never per pan/zoom: the view-scoped collector already gives everything in the view,
    /// and queue/ViolationScreenPositionEvent re-projects the cached hits each tick.
    ///
    /// Linked models: for each link instance visible in the view, the link's elements are read from the link document
    /// and their boxes transformed into host coordinates (RevitLinkInstance.GetTotalTransform). Revit 2024+ collects
    /// exactly the linked elements visible in the host view; 2023 has no such collector, so it takes the link's whole
    /// category and keeps those inside the view's depth (plan view range / section depth). Links nested inside links
    /// are not included. Hits are keyed per model ("h:id" host, "l<instance>:id" link) since ids repeat across models.
    /// </summary>
    internal static class MarkerEngine
    {
        private const int MaxHits = 4000;
        private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(350);

        internal struct Hit
        {
            internal string Key;     // HostKey(id) for host elements, "l<link instance id>:<id>" for linked ones
            internal BoundingBoxXYZ BBox;
            internal byte R, G, B;
            internal string Icon;
            internal MarkerSet.DisplayKind Display;
            internal int Ring;      // ring / square marks: 0 = innermost on this element (they stack outwards)
            internal int Slot;      // icon-only / outline marks: 0 = first icon on this element; labels: 0 = top label
            internal string Text;   // Label marks: the parameter's value (may be several lines)
            internal List<XYZ[]> Outline; // Outline marks: the element's view curves, host coordinates
        }

        // Outline marks read the element's geometry; these keep a big view from stalling Revit.
        private const int MaxOutlinePointsPerElement = 1500;
        private const int MaxOutlinePointsPerView    = 80000;
        private static int _outlinePoints;

        /// <summary>Bumped on every evaluation, so the projection can tell when the hits are new.</summary>
        internal static int Version { get; private set; }

        /// <summary>What one set found in the last evaluation (for the panel's status line).</summary>
        internal class SetResult
        {
            internal string SetId;
            internal int Considered;   // elements of the set's categories in the view
            internal int Matched;      // ... that passed the filter
            internal int Marked;       // ... whose value matched an entry
            internal int MarkedInLinks;// ... of which in linked models
            internal int ParamMissing; // matched elements with no such parameter / pseudo field
            internal int[] EntryCounts = new int[0];
            internal HashSet<string>[] EntryKeys = new HashSet<string>[0]; // Hit.Key of each entry's elements (legend selection)
            internal string Error;
            internal bool NotInView;   // the set's view list / view name pattern leaves this view out
        }

        private static readonly object _lock = new object();
        private static List<Hit> _hits = new List<Hit>();
        private static Dictionary<string, SetResult> _results = new Dictionary<string, SetResult>();
        private static bool _dirty = true;
        private static DateTime _dirtyAt = DateTime.MinValue;
        private static DateTime _lastRun = DateTime.MinValue;
        private static TimeSpan _minGap = TimeSpan.Zero;
        private static string _lastViewNote;

        /// <summary>Raised on the main thread after each evaluation.</summary>
        internal static event Action Evaluated;

        internal static bool HasHits { get { lock (_lock) return _hits.Count > 0; } }
        internal static string ViewNote => _lastViewNote;

        internal static string HostKey(ElementId id) => "h:" + id.GetIdValue();

        internal static List<Hit> GetHitsSnapshot() { lock (_lock) return new List<Hit>(_hits); }

        internal static SetResult GetResult(string setId)
        {
            lock (_lock) return setId != null && _results.TryGetValue(setId, out var r) ? r : null;
        }

        internal static void Subscribe(UIControlledApplication app)
        {
            app.Idling += OnIdling;
            app.ViewActivated += OnViewActivated;
            app.ControlledApplication.DocumentChanged += OnDocumentChanged;
            app.ControlledApplication.DocumentClosed += OnDocumentClosed;
            app.SelectionChanged += OnSelectionChanged;
            MarkerSetStore.Changed += MarkDirty;
            ViolationOverlayController.LegendClicked += OnLegendClicked;
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            app.Idling -= OnIdling;
            app.ViewActivated -= OnViewActivated;
            app.ControlledApplication.DocumentChanged -= OnDocumentChanged;
            app.ControlledApplication.DocumentClosed -= OnDocumentClosed;
            app.SelectionChanged -= OnSelectionChanged;
            MarkerSetStore.Changed -= MarkDirty;
            ViolationOverlayController.LegendClicked -= OnLegendClicked;
        }

        internal static void MarkDirty()
        {
            _dirty = true;
            _dirtyAt = DateTime.UtcNow;
        }

        private static void OnViewActivated(object sender, ViewActivatedEventArgs e) => MarkDirty();
        private static void OnDocumentChanged(object sender, DocumentChangedEventArgs e) => MarkDirty();
        private static void OnDocumentClosed(object sender, DocumentClosedEventArgs e) => MarkDirty();

        private static void OnIdling(object sender, IdlingEventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            if (!_dirty || now - _dirtyAt < Debounce || now - _lastRun < _minGap) return;
            _dirty = false;
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Evaluate((sender as UIApplication)?.ActiveUIDocument);
                long ms = clock.ElapsedMilliseconds;
                _lastRun = DateTime.UtcNow;
                // A slow evaluation (big view, heavy filter) waits proportionally longer before the next one, so
                // editing stays responsive: 200 ms -> at least 1 s apart.
                _minGap = TimeSpan.FromMilliseconds(Math.Min(10000, ms * 5));
                if (ms > 300) Log.Info($"[MarkerEngine] evaluation took {ms} ms; next no sooner than {_minGap.TotalSeconds:0.0} s");
            }
            catch (Exception ex)
            {
                Log.Warn($"[MarkerEngine] evaluation failed: {ex.Message}");
                Publish(new List<Hit>(), new Dictionary<string, SetResult>(), null);
            }
        }

        // ── Evaluation ──────────────────────────────────────────────────────────

        private static void Evaluate(UIDocument uidoc)
        {
            var hits = new List<Hit>();
            var results = new Dictionary<string, SetResult>();

            Document doc = uidoc?.Document;
            View view = uidoc?.ActiveView;
            // Published sets depend on the active model (its project / its own sets).
            MarkerSetStore.SetActiveSource(doc != null && !doc.IsFamilyDocument ? ModelGuidStorage.TryGet(doc) ?? "" : "");
            var sets = MarkerSetStore.AllSets.Where(s => s.Enabled).ToList();
            _evaluatedDoc = doc;
            string note = null;
            if (!config.OverlayVisibility.MarkersShown)
                note = config.OverlayVisibility.Visible ? "Markers are switched off." : "Perseus overlays are hidden (status-bar eye).";
            else if (doc == null || view == null) note = "No model open.";
            else if (doc.IsFamilyDocument) note = "Markers aren't shown in the family editor.";
            else if (!ViolationScreenPositionEvent.IsProjectableView(view.ViewType))
                note = "Markers show in plans, sections, elevations and detail views (not 3D, sheets or schedules).";

            if (note == null)
            {
                var rings = new Dictionary<string, int>();
                var slots = new Dictionary<string, int>();
                _outlinePoints = 0;
                var links = sets.Any(s => s.IncludeLinks) ? VisibleLinks(doc, view) : new List<LinkSource>();
                foreach (var set in sets)
                {
                    // Sets limited to some views (picked, or by view name) are skipped elsewhere.
                    if (!set.ShowsIn(view.UniqueId, view.Name, out string viewError))
                    {
                        results[set.Key] = new SetResult
                        {
                            SetId = set.Key, EntryCounts = new int[set.Entries.Count], Error = viewError, NotInView = viewError == null,
                        };
                        continue;
                    }
                    int before = hits.Count;
                    var r = EvaluateSet(doc, view, set, links, rings, slots, hits);
                    results[set.Key] = r;
                    if (r.Error != null) Log.Info($"[MarkerEngine] set '{set.Name}': {r.Error}");
                    LogResultIfChanged(doc, view, set, r, hits, before);
                }
                if (hits.Count >= MaxHits) note = $"Showing the first {MaxHits:N0} markers in this view.";
            }
            Publish(hits, results, note);
        }

        // Diagnostics: what each set found, logged only when it changes (per set: view, counts, label values).
        private static readonly Dictionary<string, string> _lastLogged = new Dictionary<string, string>();

        private static void LogResultIfChanged(Document doc, View view, MarkerSet set, SetResult r, List<Hit> hits, int from)
        {
            try
            {
                var labels = hits.Skip(from).Where(h => h.Display == MarkerSet.DisplayKind.Label)
                                 .Select(h => h.Key + "=\"" + Shorten(h.Text) + "\"").Take(5).ToList();
                string line = $"set '{set.Name}' in '{doc.Title}' / view '{view.Name}': {r.Considered} in categories, " +
                              $"{r.Matched} past filter, {r.Marked} marked ({hits.Count - from} marks), {r.ParamMissing} without " +
                              $"'{set.Parameter}'" + (labels.Count > 0 ? $"; labels {string.Join(", ", labels)}" : "") +
                              (r.Error != null ? $"; error: {r.Error}" : "");
                lock (_lastLogged)
                {
                    if (_lastLogged.TryGetValue(set.Key, out var last) && last == line) return;
                    _lastLogged[set.Key] = line;
                }
                Log.Info("[MarkerEngine] " + line);
            }
            catch { /* diagnostics only */ }
        }

        private static string Shorten(string s)
        {
            s = (s ?? "").Replace("\r", "").Replace("\n", " | ");
            return s.Length > 60 ? s.Substring(0, 57) + "..." : s;
        }

        private static SetResult EvaluateSet(Document doc, View view, MarkerSet set, List<LinkSource> links,
                                             Dictionary<string, int> rings, Dictionary<string, int> slots, List<Hit> hits)
        {
            var r = new SetResult
            {
                SetId = set.Key, EntryCounts = new int[set.Entries.Count],
                EntryKeys = set.Entries.Select(_ => new HashSet<string>()).ToArray(),
            };
            var cats = ParseCategories(set.Categories);
            if (cats.Count == 0) { r.Error = "Pick at least one category."; return r; }
            if (!set.Entries.Any(x => x.Enabled)) { r.Error = "Add a legend entry."; return r; }

            var matchers = BuildMatchers(set, doc.GetUnits(), out string regexError);
            if (regexError != null) { r.Error = regexError; return r; }

            // Entries grouped by the parameter they read, in legend order: within a group the first match wins,
            // groups mark independently (mag lock from one parameter and drop bolt from another on the same door).
            var groups = new List<KeyValuePair<string, List<int>>>();
            for (int i = 0; i < set.Entries.Count; i++)
            {
                if (matchers[i] == null) continue;
                string p = set.ParameterFor(set.Entries[i]);
                var g = groups.FirstOrDefault(x => string.Equals(x.Key, p, StringComparison.OrdinalIgnoreCase));
                if (g.Value == null) { g = new KeyValuePair<string, List<int>>(p, new List<int>()); groups.Add(g); }
                g.Value.Add(i);
            }
            if (groups.Any(g => g.Key.Length == 0)) { r.Error = "Choose the parameter to read."; return r; }
            string defaultParam = (set.Parameter ?? "").Trim();
            // Groups with a greater/less-than entry also read the parameter as a number.
            var numericGroup = groups.Select(g => g.Value.Any(i => IsNumericMatch(set.Entries[i].Match))).ToArray();

            var colors = set.Entries.Select(x => ParseColor(x.Color)).ToArray();
            bool hasFilter = !string.IsNullOrWhiteSpace(set.Filter);
            var matched = new List<int>();
            var matchedValues = new string[set.Entries.Count]; // the value each matched entry read (Label text)

            var catFilter = new ElementMulticategoryFilter(cats);

            // False = stop the whole set (filter error, reported in r.Error).
            bool Process(Document src, Element el, Transform toHost, string keyPrefix)
            {
                r.Considered++;
                Dictionary<string, string> row = null;
                if (hasFilter)
                {
                    row = BuildRow(src, el);
                    if (!FilterEvaluator.TryEvaluate(set.Filter, row, out bool pass, out string err))
                    {
                        r.Error = "Filter: " + err;
                        return false;
                    }
                    if (!pass) return true;
                }
                r.Matched++;

                matched.Clear();
                bool missing = false;
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    var g = groups[gi];
                    string value = ReadValue(src, el, g.Key, row, out bool found);
                    if (!found && (defaultParam.Length == 0 || string.Equals(g.Key, defaultParam, StringComparison.OrdinalIgnoreCase)))
                        missing = true;
                    var number = numericGroup[gi] ? ReadNumber(src, el, g.Key, value) : default(NumberValue);
                    foreach (int i in g.Value)
                        if (matchers[i](value, number)) { matched.Add(i); matchedValues[i] = value; break; }
                }
                if (missing) r.ParamMissing++;
                if (matched.Count == 0) return true;

                BoundingBoxXYZ bb = el.get_BoundingBox(null);
                if (bb == null) return true;
                if (toHost != null) bb = TransformBox(bb, toHost);

                r.Marked++;
                if (toHost != null) r.MarkedInLinks++;
                string key = keyPrefix + el.Id.GetIdValue();
                matched.Sort(); // legend order: earlier entries get the inner ring / first icon
                List<XYZ[]> outline = null; // read once per element, shared by its outline marks
                foreach (int entry in matched)
                {
                    r.EntryCounts[entry]++;
                    r.EntryKeys[entry].Add(key);
                    var e = set.Entries[entry];
                    var c = colors[entry];
                    var hit = new Hit { Key = key, BBox = bb, R = c.R, G = c.G, B = c.B, Icon = e.Icon, Display = e.Display };
                    if (hit.Display == MarkerSet.DisplayKind.Label)
                    {
                        // The value as a text tag; nothing to show for an empty value.
                        string text = (matchedValues[entry] ?? "").Replace("\r\n", "\n").Trim();
                        if (text.Length == 0) continue;
                        hit.Text = text.Length > 500 ? text.Substring(0, 497) + "..." : text;
                        slots.TryGetValue("t:" + key, out int t);
                        slots["t:" + key] = t + 1;
                        hit.Slot = t;
                        hits.Add(hit);
                        continue;
                    }
                    if (hit.Display == MarkerSet.DisplayKind.Outline)
                    {
                        if (outline == null) outline = ReadOutline(el, view, toHost);
                        if (outline.Count > 0) hit.Outline = outline;
                        else hit.Display = MarkerSet.DisplayKind.Square; // no curves (or budget used up)
                    }
                    bool stacks = hit.Display == MarkerSet.DisplayKind.Ring || hit.Display == MarkerSet.DisplayKind.Square;
                    var counter = stacks ? rings : slots;
                    counter.TryGetValue(key, out int n);
                    counter[key] = n + 1;
                    if (stacks) hit.Ring = n; else hit.Slot = n;
                    hits.Add(hit);
                }
                return true;
            }

            var host = new FilteredElementCollector(doc, view.Id).WherePasses(catFilter).WhereElementIsNotElementType();
            foreach (Element el in host)
            {
                if (hits.Count >= MaxHits) return r;
                if (!Process(doc, el, null, "h:")) return r;
            }

            if (set.IncludeLinks)
            {
                foreach (var link in links)
                {
                    IEnumerable<Element> linked;
                    try { linked = LinkedElementsInView(doc, view, link, catFilter); }
                    catch (Exception ex)
                    {
                        Log.Info($"[MarkerEngine] link '{link.Doc.Title}' skipped: {ex.Message}");
                        continue;
                    }
                    foreach (Element el in linked)
                    {
                        if (hits.Count >= MaxHits) return r;
                        if (!Process(link.Doc, el, link.ToHost, link.KeyPrefix)) return r;
                    }
                }
            }
            return r;
        }

        // ── Outline geometry ────────────────────────────────────────────────────

        // The element's curves as drawn in this view (host elements: the view's own representation, e.g. a door's
        // plan swing; linked elements: the view's detail level), tessellated to polylines in host coordinates.
        // Empty when the element has no curves or the per-view point budget is spent (the caller falls back to a
        // square). Solid edges are included, so a wall in plan gives its outline (top and bottom edges coincide).
        private static List<XYZ[]> ReadOutline(Element el, View view, Transform toHost)
        {
            var list = new List<XYZ[]>();
            if (_outlinePoints >= MaxOutlinePointsPerView) return list;
            try
            {
                var opt = new Options { ComputeReferences = false, IncludeNonVisibleObjects = false };
                if (toHost == null) opt.View = view;
                else opt.DetailLevel = view.DetailLevel;
                GeometryElement geometry = el.get_Geometry(opt);
                if (geometry == null) return list;
                int points = 0;
                CollectCurves(geometry, list, ref points, 0);
                if (toHost != null)
                    for (int i = 0; i < list.Count; i++)
                        list[i] = list[i].Select(p => toHost.OfPoint(p)).ToArray();
                _outlinePoints += points;
            }
            catch (Exception ex)
            {
                Log.Info($"[MarkerEngine] outline of element {el.Id.GetIdValue()} unavailable: {ex.Message}");
                list.Clear();
            }
            return list;
        }

        private static void CollectCurves(GeometryElement geometry, List<XYZ[]> list, ref int points, int depth)
        {
            if (depth > 4) return;
            foreach (GeometryObject obj in geometry)
            {
                if (points >= MaxOutlinePointsPerElement) return;
                switch (obj)
                {
                    case GeometryInstance gi:
                        // Already placed in the parent's (model) coordinates.
                        var inner = gi.GetInstanceGeometry();
                        if (inner != null) CollectCurves(inner, list, ref points, depth + 1);
                        break;
                    case Curve c:
                        AddPolyline(c.Tessellate(), list, ref points);
                        break;
                    case PolyLine pl:
                        AddPolyline(pl.GetCoordinates(), list, ref points);
                        break;
                    case Solid s when s.Edges.Size > 0:
                        foreach (Edge e in s.Edges)
                        {
                            if (points >= MaxOutlinePointsPerElement) return;
                            AddPolyline(e.Tessellate(), list, ref points);
                        }
                        break;
                }
            }
        }

        private static void AddPolyline(IList<XYZ> pts, List<XYZ[]> list, ref int points)
        {
            if (pts == null || pts.Count < 2) return;
            var arr = new XYZ[pts.Count];
            pts.CopyTo(arr, 0);
            list.Add(arr);
            points += arr.Length;
        }

        // ── Linked models ───────────────────────────────────────────────────────

        internal class LinkSource
        {
            internal RevitLinkInstance Instance;
            internal Document Doc;
            internal Transform ToHost;
            internal string KeyPrefix;
        }

        // Loaded link instances visible in the view (hidden links / link category off are excluded by the
        // view-scoped collector).
        private static List<LinkSource> VisibleLinks(Document doc, View view)
        {
            var list = new List<LinkSource>();
            foreach (RevitLinkInstance inst in new FilteredElementCollector(doc, view.Id).OfClass(typeof(RevitLinkInstance)))
            {
                try
                {
                    Document linkDoc = inst.GetLinkDocument();
                    if (linkDoc == null) continue; // unloaded
                    list.Add(new LinkSource
                    {
                        Instance = inst,
                        Doc = linkDoc,
                        ToHost = inst.GetTotalTransform(),
                        KeyPrefix = "l" + inst.Id.GetIdValue() + ":",
                    });
                }
                catch (Exception ex) { Log.Info($"[MarkerEngine] link instance {inst.Id.GetIdValue()} skipped: {ex.Message}"); }
            }
            return list;
        }

        private static IEnumerable<Element> LinkedElementsInView(Document hostDoc, View view, LinkSource link, ElementFilter catFilter)
        {
#if REVIT2024_OR_GREATER
            // Exactly the linked elements visible in the host view (view range, crop, link visibility overrides).
            return new FilteredElementCollector(hostDoc, view.Id, link.Instance.Id)
                .WherePasses(catFilter)
                .WhereElementIsNotElementType()
                .ToElements();
#else
            // Revit 2023: no host-view collector for links. Take the category and keep what lies in the view's depth.
            var depth = ViewDepth.For(view);
            return new FilteredElementCollector(link.Doc)
                .WherePasses(catFilter)
                .WhereElementIsNotElementType()
                .Where(el =>
                {
                    var bb = el.get_BoundingBox(null);
                    return bb != null && depth.Contains(TransformBox(bb, link.ToHost));
                })
                .ToList();
#endif
        }

        // Axis-aligned box (host coordinates) around a box given in another model's coordinates.
        private static BoundingBoxXYZ TransformBox(BoundingBoxXYZ bb, Transform toHost)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue;
            double x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
            var own = bb.Transform;
            for (int i = 0; i < 8; i++)
            {
                var p = new XYZ((i & 1) == 0 ? bb.Min.X : bb.Max.X,
                                (i & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                                (i & 4) == 0 ? bb.Min.Z : bb.Max.Z);
                if (own != null) p = own.OfPoint(p);
                p = toHost.OfPoint(p);
                x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
                x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
            }
            return new BoundingBoxXYZ { Min = new XYZ(x0, y0, z0), Max = new XYZ(x1, y1, z1) };
        }

#if !REVIT2024_OR_GREATER
        // Revit 2023 fallback: does a host-coordinate box overlap the view's depth (plan cut range / section depth)?
        private class ViewDepth
        {
            private enum Kind { None, PlanZ, Section }
            private Kind _kind;
            private double _min, _max;
            private XYZ _axis, _origin;

            internal static ViewDepth For(View view)
            {
                var d = new ViewDepth { _kind = Kind.None };
                try
                {
                    if (view is ViewPlan plan && plan.GenLevel != null)
                    {
                        var vr = plan.GetViewRange();
                        double lz = plan.GenLevel.ProjectElevation; // internal coordinates (Elevation is relative to the base point)
                        double a = lz + vr.GetOffset(PlanViewPlane.TopClipPlane);
                        double b = lz + vr.GetOffset(PlanViewPlane.BottomClipPlane);
                        d._kind = Kind.PlanZ; d._min = Math.Min(a, b); d._max = Math.Max(a, b);
                    }
                    else if (view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation)
                    {
                        var cb = view.CropBox;
                        d._kind = Kind.Section;
                        d._axis = cb.Transform.BasisZ; d._origin = cb.Transform.Origin;
                        d._min = Math.Min(cb.Min.Z, cb.Max.Z); d._max = Math.Max(cb.Min.Z, cb.Max.Z);
                    }
                }
                catch { d._kind = Kind.None; }
                return d;
            }

            internal bool Contains(BoundingBoxXYZ bb)
            {
                switch (_kind)
                {
                    case Kind.PlanZ:
                        return bb.Max.Z >= _min && bb.Min.Z <= _max;
                    case Kind.Section:
                        double lo = double.MaxValue, hi = double.MinValue;
                        for (int i = 0; i < 8; i++)
                        {
                            var p = new XYZ((i & 1) == 0 ? bb.Min.X : bb.Max.X,
                                            (i & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                                            (i & 4) == 0 ? bb.Min.Z : bb.Max.Z);
                            double t = p.Subtract(_origin).DotProduct(_axis);
                            lo = Math.Min(lo, t); hi = Math.Max(hi, t);
                        }
                        return hi >= _min && lo <= _max;
                    default:
                        return true;
                }
            }
        }
#endif

        private static void Publish(List<Hit> hits, Dictionary<string, SetResult> results, string note)
        {
            lock (_lock)
            {
                _hits = hits;
                _results = results;
                Version++;
            }
            if (_outlinePoints >= MaxOutlinePointsPerView)
                Log.Info($"[MarkerEngine] outline budget ({MaxOutlinePointsPerView:N0} points) reached; remaining outline marks drawn as squares");
            _lastViewNote = note;
            _legendViewOk = note == null;
            PushLegend();
            try { Evaluated?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[MarkerEngine] Evaluated handler failed: {ex.Message}"); }
        }

        // ── Legend: selected counts + click to select ───────────────────────────

        private static bool _legendViewOk;
        private static Document _evaluatedDoc;                       // the document the last evaluation read

        // Revit hands out a new Document wrapper on every call: compare with Equals, never ==.
        private static bool SameDoc(Document a, Document b)
        {
            try { return a != null && b != null && a.Equals(b); }
            catch { return false; }
        }
        private static HashSet<string> _selectedKeys = new HashSet<string>(); // Revit selection as Hit keys

        private static void PushLegend()
        {
            Dictionary<string, SetResult> results;
            lock (_lock) results = _results;
            ViolationOverlayController.UpdateLegend(BuildLegend(results, _legendViewOk));
        }

        private static List<OverlayLegendRow> BuildLegend(Dictionary<string, SetResult> results, bool viewOk)
        {
            if (!viewOk || !config.OverlayVisibility.MarkersShown) return null;   // markers eye + main eye
            var sets = MarkerSetStore.AllSets.Where(s => s.Enabled && s.ShowLegend).ToList();
            // Selected counts ("2/10") only while the selection includes something the legend lists.
            bool showSelected = _selectedKeys.Count > 0 && sets.Any(set =>
                results.TryGetValue(set.Key, out var r) && r.EntryKeys.Any(k => k != null && k.Overlaps(_selectedKeys)));
            var rows = new List<OverlayLegendRow>();
            foreach (var set in sets)
            {
                if (!results.TryGetValue(set.Key, out var r) || r.Error != null || r.NotInView) continue;
                var all = new HashSet<string>(r.EntryKeys.Where(k => k != null).SelectMany(k => k));
                rows.Add(new OverlayLegendRow
                {
                    IsHeader = true, Label = set.Name, SetKey = set.Key, Entry = -1,
                    Count = all.Count, Selected = showSelected ? all.Count(_selectedKeys.Contains) : -1,
                });
                for (int i = 0; i < set.Entries.Count; i++)
                {
                    var e = set.Entries[i];
                    if (!e.Enabled) continue;
                    var c = ParseColor(e.Color);
                    var keys = i < r.EntryKeys.Length ? r.EntryKeys[i] : null;
                    rows.Add(new OverlayLegendRow
                    {
                        Label = string.IsNullOrWhiteSpace(e.Label) ? DescribeMatch(e) : e.Label,
                        Count = i < r.EntryCounts.Length ? r.EntryCounts[i] : 0,
                        Selected = showSelected && keys != null ? keys.Count(_selectedKeys.Contains) : -1,
                        R = c.R, G = c.G, B = c.B,
                        Icon = e.Icon,
                        Display = e.Display,
                        SetKey = set.Key,
                        Entry = i,
                    });
                }
            }
            return rows.Count > 0 ? rows : null;
        }

        private static string KeyOf(Reference r) =>
            r.LinkedElementId != null && r.LinkedElementId != ElementId.InvalidElementId
                ? "l" + r.ElementId.GetIdValue() + ":" + r.LinkedElementId.GetIdValue()
                : HostKey(r.ElementId);

        private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                var keys = new HashSet<string>();
                if (SameDoc(e.GetDocument(), _evaluatedDoc))
                    foreach (var r in e.GetReferences()) keys.Add(KeyOf(r));
                if (keys.SetEquals(_selectedKeys)) return;
                _selectedKeys = keys;
                PushLegend();
            }
            catch (Exception ex) { Log.Info($"[MarkerEngine] selection changed: {ex.Message}"); }
        }

        // Overlay thread: hand the click to the API context.
        private static void OnLegendClicked(string setKey, int entry, LegendSelectMode mode)
        {
            Log.Info($"[MarkerEngine] legend clicked: set '{setKey}' entry {entry} ({mode}).");
            OwnershipUiEvent.Run(app => SelectFromLegend(app, setKey, entry, mode));
        }

        /// <summary>
        /// Selects the elements a legend row stands for (entry -1 = the whole set): Replace, or combined with the current
        /// selection (Add = Ctrl, Intersect = Shift, Subtract = Alt). Linked elements are selected as link references.
        /// </summary>
        private static void SelectFromLegend(UIApplication app, string setKey, int entry, LegendSelectMode mode)
        {
            var uidoc = app.ActiveUIDocument;
            var doc = uidoc?.Document;
            if (!SameDoc(doc, _evaluatedDoc))
            {
                Log.Info($"[MarkerEngine] legend click ignored: the active model isn't the one the markers were evaluated for.");
                return;
            }
            SetResult r;
            lock (_lock) _results.TryGetValue(setKey ?? "", out r);
            if (r == null) { Log.Info($"[MarkerEngine] legend click ignored: no result for set '{setKey}'."); return; }
            var rowKeys = entry < 0
                ? new HashSet<string>(r.EntryKeys.Where(k => k != null).SelectMany(k => k))
                : entry < r.EntryKeys.Length && r.EntryKeys[entry] != null ? r.EntryKeys[entry] : new HashSet<string>();

            // Current selection, keeping the references themselves for anything the legend doesn't list.
            var current = new Dictionary<string, Reference>();
            foreach (var reference in uidoc.Selection.GetReferences())
                current[KeyOf(reference)] = reference;

            var wanted = new HashSet<string>();
            switch (mode)
            {
                case LegendSelectMode.Add:       wanted.UnionWith(current.Keys); wanted.UnionWith(rowKeys); break;
                case LegendSelectMode.Intersect: wanted.UnionWith(current.Keys.Where(rowKeys.Contains)); break;
                case LegendSelectMode.Subtract:  wanted.UnionWith(current.Keys.Where(k => !rowKeys.Contains(k))); break;
                default:                         wanted.UnionWith(rowKeys); break;
            }

            var refs = new List<Reference>();
            var links = new Dictionary<long, RevitLinkInstance>();
            bool anyLinked = false;
            foreach (string key in wanted)
            {
                if (current.TryGetValue(key, out var existing)) { refs.Add(existing); anyLinked |= key[0] == 'l'; continue; }
                var reference = ReferenceFor(doc, key, links);
                if (reference == null) continue;
                refs.Add(reference);
                anyLinked |= key[0] == 'l';
            }

            if (anyLinked) uidoc.Selection.SetReferences(refs);
            else uidoc.Selection.SetElementIds(refs.Select(x => x.ElementId).ToList());
            Log.Info($"[MarkerEngine] legend {mode} '{setKey}' entry {entry}: {rowKeys.Count} listed, {refs.Count} now selected.");
        }

        private static Reference ReferenceFor(Document doc, string key, Dictionary<long, RevitLinkInstance> links)
        {
            try
            {
                if (key.StartsWith("h:", StringComparison.Ordinal))
                {
                    var el = doc.GetElement(RevitExtensions.CreateId(long.Parse(key.Substring(2))));
                    return el != null ? new Reference(el) : null;
                }
                int colon = key.IndexOf(':');
                if (key[0] != 'l' || colon < 2) return null;
                long instId = long.Parse(key.Substring(1, colon - 1));
                if (!links.TryGetValue(instId, out var inst))
                    links[instId] = inst = doc.GetElement(RevitExtensions.CreateId(instId)) as RevitLinkInstance;
                var linked = inst?.GetLinkDocument()?.GetElement(RevitExtensions.CreateId(long.Parse(key.Substring(colon + 1))));
                return linked != null ? new Reference(linked).CreateLinkReference(inst) : null;
            }
            catch (Exception ex)
            {
                Log.Info($"[MarkerEngine] can't select {key}: {ex.Message}");
                return null;
            }
        }

        internal static string DescribeMatch(MarkerSet.Entry e)
        {
            switch (e.Match)
            {
                case MarkerSet.MatchKind.AnyValue: return "(any value)";
                case MarkerSet.MatchKind.Empty:    return "(empty)";
                case MarkerSet.MatchKind.Contains: return $"contains \"{e.Value}\"";
                case MarkerSet.MatchKind.Regex:    return $"/{e.Value}/";
                case MarkerSet.MatchKind.GreaterThan:    return $"> {e.Value}";
                case MarkerSet.MatchKind.GreaterOrEqual: return $"≥ {e.Value}";
                case MarkerSet.MatchKind.LessThan:       return $"< {e.Value}";
                case MarkerSet.MatchKind.LessOrEqual:    return $"≤ {e.Value}";
                default:                          return string.IsNullOrEmpty(e.Value) ? "(blank)" : e.Value;
            }
        }

        internal static bool IsNumericMatch(MarkerSet.MatchKind m) =>
            m == MarkerSet.MatchKind.GreaterThan || m == MarkerSet.MatchKind.GreaterOrEqual ||
            m == MarkerSet.MatchKind.LessThan || m == MarkerSet.MatchKind.LessOrEqual;

        /// <summary>
        /// A parameter read as a number. Spec != null: Value is in Revit internal units (a length/area/angle... double
        /// parameter), so a threshold typed in project units is parsed with the same spec. Spec == null: a plain number
        /// (integer parameter, or the first number in a text value such as "60 min").
        /// </summary>
        internal struct NumberValue
        {
            internal bool Has;
            internal double Value;
            internal ForgeTypeId Spec;
        }

        internal static NumberValue ReadNumber(Document doc, Element el, string name, string text)
        {
            var n = new NumberValue();
            try
            {
                Parameter p = el.LookupParameter(name) ?? doc.GetElement(el.GetTypeId())?.LookupParameter(name);
                if (p != null && p.HasValue)
                {
                    switch (p.StorageType)
                    {
                        case StorageType.Double:
                            n.Has = true;
                            n.Value = p.AsDouble();
                            var spec = p.Definition?.GetDataType();
                            n.Spec = spec != null && UnitUtils.IsMeasurableSpec(spec) ? spec : null;
                            return n;
                        case StorageType.Integer:
                            n.Has = true;
                            n.Value = p.AsInteger();
                            return n;
                    }
                }
            }
            catch { /* fall back to the text */ }
            n.Has = TryParseLoose(text, out n.Value);
            return n;
        }

        private static readonly Regex NumberInText = new Regex(@"[-+]?\d+(?:[.,]\d+)?", RegexOptions.CultureInvariant);

        /// <summary>The first number in the text ("60 min" → 60, "2,5" → 2.5).</summary>
        internal static bool TryParseLoose(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var m = NumberInText.Match(text);
            return m.Success && double.TryParse(m.Value.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                                                System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        // One matcher per entry (null = disabled entry). Regexes compiled once per evaluation. units = the host
        // model's units: greater/less-than thresholds are typed as the user sees values (e.g. 2100 in a mm project).
        private static Func<string, NumberValue, bool>[] BuildMatchers(MarkerSet set, Units units, out string error)
        {
            error = null;
            var result = new Func<string, NumberValue, bool>[set.Entries.Count];
            for (int i = 0; i < set.Entries.Count; i++)
            {
                var e = set.Entries[i];
                if (!e.Enabled) continue;
                string want = (e.Value ?? "").Trim();
                if (IsNumericMatch(e.Match))
                {
                    if (!TryParseLoose(want, out double plain))
                    {
                        error = $"Entry {i + 1}: \"{DescribeMatch(e)}\" needs a number.";
                        return result;
                    }
                    var cmp = NumericComparer(e.Match);
                    // Threshold per spec, parsed once: "2100" → 2100 mm in internal feet, "6'-10\"" works too.
                    var bySpec = new Dictionary<string, double>();
                    result[i] = (v, n) =>
                    {
                        if (!n.Has) return false;
                        double t = plain;
                        if (n.Spec != null)
                        {
                            if (!bySpec.TryGetValue(n.Spec.TypeId, out t))
                            {
                                try
                                {
                                    if (!UnitFormatUtils.TryParse(units, n.Spec, want, out t))
                                        t = UnitUtils.ConvertToInternalUnits(plain, units.GetFormatOptions(n.Spec).GetUnitTypeId());
                                }
                                catch { t = plain; }
                                bySpec[n.Spec.TypeId] = t;
                            }
                        }
                        return cmp(n.Value, t);
                    };
                    continue;
                }
                switch (e.Match)
                {
                    case MarkerSet.MatchKind.Equals:
                        result[i] = (v, n) => string.Equals(v.Trim(), want, StringComparison.OrdinalIgnoreCase);
                        break;
                    case MarkerSet.MatchKind.Contains:
                        result[i] = (v, n) => v.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0;
                        break;
                    case MarkerSet.MatchKind.AnyValue:
                        result[i] = (v, n) => !string.IsNullOrWhiteSpace(v);
                        break;
                    case MarkerSet.MatchKind.Empty:
                        result[i] = (v, n) => string.IsNullOrWhiteSpace(v);
                        break;
                    case MarkerSet.MatchKind.Regex:
                        try
                        {
                            var rx = new Regex(e.Value ?? "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                                               TimeSpan.FromMilliseconds(50));
                            result[i] = (v, n) => { try { return rx.IsMatch(v); } catch (RegexMatchTimeoutException) { return false; } };
                        }
                        catch (ArgumentException ex)
                        {
                            error = $"Entry {i + 1}: invalid pattern ({ex.Message})";
                            return result;
                        }
                        break;
                }
            }
            return result;
        }

        // Tolerance so "≥ 2100" holds for a value Revit shows as 2100 (internal feet don't round-trip exactly).
        private static Func<double, double, bool> NumericComparer(MarkerSet.MatchKind m)
        {
            double eps(double t) => Math.Max(1e-9, Math.Abs(t) * 1e-9);
            switch (m)
            {
                case MarkerSet.MatchKind.GreaterThan:    return (v, t) => v > t + eps(t);
                case MarkerSet.MatchKind.GreaterOrEqual: return (v, t) => v >= t - eps(t);
                case MarkerSet.MatchKind.LessThan:       return (v, t) => v < t - eps(t);
                default:                                 return (v, t) => v <= t + eps(t);
            }
        }

        // ── Parameter access (shared with the panel's inspection) ──────────────

        private static readonly string[] PseudoFields = { "Family", "Type", "Family and Type", "Category", "Level", "Model" };

        /// <summary>Instance parameter, else type parameter, else pseudo field. found=false when none exists.</summary>
        internal static string ReadValue(Document doc, Element el, string name, Dictionary<string, string> row, out bool found)
        {
            found = false;
            if (string.IsNullOrWhiteSpace(name)) return "";
            if (row != null && row.TryGetValue(name, out string cached)) { found = true; return cached; }

            Parameter p = FindParameter(el, name);
            if (p == null)
            {
                var type = doc.GetElement(el.GetTypeId());
                p = type == null ? null : FindParameter(type, name);
            }
            if (p != null) { found = true; return ParamText(p); }

            string pseudo = Pseudo(doc, el, name);
            if (pseudo != null) { found = true; return pseudo; }
            return "";
        }

        private static readonly HashSet<string> _duplicatesLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The element's parameter of that name. Several parameters can share a name (a family parameter and a project /
        /// Perseus shared parameter, or a Perseus parameter replaced when its lock changed); LookupParameter returns an
        /// arbitrary one, often the empty copy, so the first with a value wins.
        /// </summary>
        internal static Parameter FindParameter(Element el, string name)
        {
            IList<Parameter> all;
            try { all = el.GetParameters(name); } catch { all = null; }
            if (all == null || all.Count == 0) return el.LookupParameter(name);
            if (all.Count == 1) return all[0];
            lock (_duplicatesLogged)
                if (_duplicatesLogged.Add(name))
                    Log.Info($"[MarkerEngine] {all.Count} parameters named '{name}' on {el.Category?.Name} {el.Id.GetIdValue()} " +
                             $"({string.Join(", ", all.Select(x => (x.IsShared ? "shared " + x.GUID : "not shared") + (x.HasValue && ParamText(x).Length > 0 ? " = value" : " = empty")))}); " +
                             "reading the one with a value");
            return all.FirstOrDefault(x => x.HasValue && ParamText(x).Trim().Length > 0) ?? all[0];
        }

        private static string Pseudo(Document doc, Element el, string name)
        {
            var type = doc.GetElement(el.GetTypeId()) as ElementType;
            string family = (el as FamilyInstance)?.Symbol?.FamilyName ?? type?.FamilyName ?? "";
            switch (name.Trim().ToLowerInvariant())
            {
                case "family":          return family;
                case "type":            return type?.Name ?? "";
                case "family and type": return family + ": " + (type?.Name ?? "");
                case "category":        return el.Category?.Name ?? "";
                case "level":           return (doc.GetElement(el.LevelId) as Level)?.Name ?? "";
                case "model":           return doc.Title ?? ""; // host or linked model the element is in
                default:                return null;
            }
        }

        internal static string ParamText(Parameter p)
        {
            try
            {
                if (!p.HasValue) return "";
                switch (p.StorageType)
                {
                    case StorageType.String: return p.AsString() ?? "";
                    case StorageType.Integer: return p.AsValueString() ?? p.AsInteger().ToString();
                    default: return p.AsValueString() ?? "";
                }
            }
            catch { return ""; }
        }

        /// <summary>All type then instance parameters (instance wins) plus pseudo fields, case-insensitive.</summary>
        internal static Dictionary<string, string> BuildRow(Document doc, Element el)
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var type = doc.GetElement(el.GetTypeId());
            // Same-named parameters: a value never gets replaced by an empty copy.
            void Add(Parameter p, bool instance)
            {
                if (p.Definition == null) return;
                string text = ParamText(p);
                string name = p.Definition.Name;
                if (text.Trim().Length == 0 && row.TryGetValue(name, out var had) && had.Trim().Length > 0) return;
                row[name] = text;
            }
            if (type != null)
                foreach (Parameter p in type.Parameters) Add(p, false);
            foreach (Parameter p in el.Parameters) Add(p, true);
            foreach (var f in PseudoFields)
                if (!row.ContainsKey(f)) row[f] = Pseudo(doc, el, f) ?? "";
            return row;
        }

        internal static List<BuiltInCategory> ParseCategories(IEnumerable<string> names)
        {
            var list = new List<BuiltInCategory>();
            foreach (var n in names ?? Enumerable.Empty<string>())
                if (Enum.TryParse(n, out BuiltInCategory bic) && bic != BuiltInCategory.INVALID) list.Add(bic);
            return list;
        }

        internal static System.Windows.Media.Color ParseColor(string hex)
        {
            try
            {
                var o = System.Windows.Media.ColorConverter.ConvertFromString(hex ?? "");
                if (o is System.Windows.Media.Color c) return c;
            }
            catch { /* fall through */ }
            return System.Windows.Media.Color.FromRgb(0xE6, 0x00, 0x7E);
        }

        // ── Inspection for the panel (whole model, not just the view) ──────────

        internal class Inspection
        {
            internal int Considered, Matched;
            internal int Models = 1; // host + loaded linked models searched
            internal string Error;
            internal List<string> ParameterNames = new List<string>();
            internal List<KeyValuePair<string, int>> Values = new List<KeyValuePair<string, int>>(); // set's parameter
            /// <summary>Distinct values (most common first) of every parameter the set or its entries read.</summary>
            internal Dictionary<string, List<KeyValuePair<string, int>>> ValuesByParameter =
                new Dictionary<string, List<KeyValuePair<string, int>>>(StringComparer.OrdinalIgnoreCase);

            internal List<KeyValuePair<string, int>> ValuesOf(string parameter) =>
                parameter != null && ValuesByParameter.TryGetValue(parameter.Trim(), out var v) ? v : new List<KeyValuePair<string, int>>();
        }

        /// <summary>
        /// Parameter names available on the set's elements and the distinct values of its parameter, across the
        /// whole model and (if the set includes links) every loaded linked model, so a set can be set up from any view.
        /// Needs an API context.
        /// </summary>
        internal static Inspection Inspect(Document doc, MarkerSet set)
        {
            var info = new Inspection();
            var cats = ParseCategories(set.Categories);
            if (doc == null || cats.Count == 0) return info;

            var names = new HashSet<string>(PseudoFields, StringComparer.OrdinalIgnoreCase);
            var wanted = new List<string>();
            foreach (var p in set.DefaultParameters.Concat(set.Entries.Select(e => e.Parameter)))
                if (!string.IsNullOrWhiteSpace(p) && !wanted.Contains(p.Trim(), StringComparer.OrdinalIgnoreCase)) wanted.Add(p.Trim());
            var values = wanted.ToDictionary(p => p, p => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                                             StringComparer.OrdinalIgnoreCase);
            bool hasFilter = !string.IsNullOrWhiteSpace(set.Filter);

            var catFilter = new ElementMulticategoryFilter(cats);
            var docs = new List<Document> { doc };
            if (set.IncludeLinks)
            {
                var seenDocs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (RevitLinkInstance inst in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)))
                {
                    Document ld = null;
                    try { ld = inst.GetLinkDocument(); } catch { /* unloaded / inaccessible */ }
                    if (ld != null && seenDocs.Add(ld.PathName + "|" + ld.Title)) docs.Add(ld);
                }
            }
            info.Models = docs.Count;

            foreach (var src in docs)
            {
                var seenTypes = new HashSet<ElementId>(); // ids are per document
                int namesFromThisDoc = 0;
                var collector = new FilteredElementCollector(src).WherePasses(catFilter).WhereElementIsNotElementType();
                foreach (Element el in collector)
                {
                    if (info.Considered >= 20000 || info.Error != null) break;
                    info.Considered++;
                    Dictionary<string, string> row = null;
                    if (hasFilter)
                    {
                        row = BuildRow(src, el);
                        if (!FilterEvaluator.TryEvaluate(set.Filter, row, out bool pass, out string err))
                        {
                            info.Error = "Filter: " + err;
                            break;
                        }
                        if (!pass) continue;
                    }
                    info.Matched++;

                    if (++namesFromThisDoc <= 300)
                    {
                        foreach (Parameter p in el.Parameters)
                            if (p.Definition != null) names.Add(p.Definition.Name);
                        var typeId = el.GetTypeId();
                        if (typeId != ElementId.InvalidElementId && seenTypes.Add(typeId))
                        {
                            var type = src.GetElement(typeId);
                            if (type != null)
                                foreach (Parameter p in type.Parameters)
                                    if (p.Definition != null) names.Add(p.Definition.Name);
                        }
                    }

                    foreach (var kv in values)
                    {
                        string v = ReadValue(src, el, kv.Key, row, out _).Trim();
                        kv.Value.TryGetValue(v, out int n);
                        kv.Value[v] = n + 1;
                    }
                }
            }

            info.ParameterNames = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var kv in values)
                info.ValuesByParameter[kv.Key] = kv.Value.OrderByDescending(x => x.Value).ThenBy(x => x.Key).ToList();
            info.Values = info.ValuesOf(set.Parameter);
            return info;
        }

        /// <summary>A view markers can be shown in, for the panel's view list.</summary>
        internal class ViewItem
        {
            internal string UniqueId;
            internal string Name;
            internal string Kind; // "Floor Plan", "Section"...
        }

        /// <summary>Views of the document markers can show in (plans, sections, elevations, details; no templates), by name.</summary>
        internal static List<ViewItem> ModelViews(Document doc)
        {
            var list = new List<ViewItem>();
            if (doc == null || doc.IsFamilyDocument) return list;
            foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)))
            {
                try
                {
                    if (v.IsTemplate || !ViolationScreenPositionEvent.IsProjectableView(v.ViewType)) continue;
                    list.Add(new ViewItem { UniqueId = v.UniqueId, Name = v.Name, Kind = KindName(v.ViewType) });
                }
                catch { /* odd views: skip */ }
            }
            return list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string KindName(ViewType t)
        {
            switch (t)
            {
                case ViewType.FloorPlan: return "Floor Plan";
                case ViewType.CeilingPlan: return "Ceiling Plan";
                case ViewType.AreaPlan: return "Area Plan";
                case ViewType.EngineeringPlan: return "Structural Plan";
                case ViewType.DraftingView: return "Drafting";
                default: return t.ToString();
            }
        }

        /// <summary>Model categories in the document, by name, for the panel's category list.</summary>
        internal static List<KeyValuePair<string, string>> ModelCategories(Document doc)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (doc == null) return list;
            foreach (Category c in doc.Settings.Categories)
            {
                try
                {
                    if (c.CategoryType != CategoryType.Model || c.IsTagCategory) continue;
                    var bic = (BuiltInCategory)(int)c.Id.GetIdValue();
                    if (!Enum.IsDefined(typeof(BuiltInCategory), bic) || bic == BuiltInCategory.INVALID) continue;
                    list.Add(new KeyValuePair<string, string>(bic.ToString(), c.Name));
                }
                catch { /* odd categories: skip */ }
            }
            return list.OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
