using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.revit;
using Element = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.ownership
{
    /// <summary>
    /// Reads element and workset ownership from Revit's local worksharing cache (no call to central). Elements
    /// that are owned only because their owner holds the whole workset are reported as the workset, not one by one,
    /// so the lists stay about what people borrowed. Read-only; call on the main thread in an API context.
    /// </summary>
    internal static class OwnershipScanner
    {
        /// <summary>
        /// Elements this user owns individually, plus worksets they own, in one go. The status-bar badge uses
        /// <see cref="MineCounter"/> instead (time-sliced at idle); this is for one-off counts (OwnershipForm).
        /// </summary>
        internal static int CountMine(Document doc, out int myWorksets)
        {
            var counter = StartCountMine(doc);
            counter.Step(null, int.MaxValue);
            myWorksets = counter.Worksets;
            return counter.Count;
        }

        /// <summary>
        /// Starts a resumable count of what this user owns: the element id list is taken now, then consumed by
        /// <see cref="MineCounter.Step"/> in slices (OwnershipTracker, ~40 ms per Idling tick) so a big model never
        /// freezes the UI for the whole count. The caller abandons it when the model changes.
        /// </summary>
        internal static MineCounter StartCountMine(Document doc) => new MineCounter(doc);

        internal sealed class MineCounter
        {
            internal readonly Document Doc;
            internal readonly int Epoch;          // revit/DocumentSettle.Epoch when the id list was taken
            internal int Count { get; private set; }
            internal int Worksets { get; private set; }
            internal bool Done { get; private set; }
            internal long WorkMs { get; private set; } // time spent in Step so far (all slices)
            internal int Total => _ids?.Count ?? 0;

            private readonly IList<ElementId> _ids;
            private readonly string _me;
            private readonly Dictionary<int, string> _worksetOwners;
            private int _pos;

            internal MineCounter(Document doc)
            {
                Doc = doc;
                Epoch = DocumentSettle.Epoch(doc);
                if (doc == null || !doc.IsWorkshared) { Done = true; return; }
                var clock = Stopwatch.StartNew();
                _me = doc.Application.Username ?? "";
                _worksetOwners = WorksetOwners(doc);
                int ws = 0;
                foreach (var owner in _worksetOwners.Values) if (SameUser(owner, _me)) ws++;
                Worksets = ws;
                _ids = AllElements(doc).ToElementIds().ToList();
                WorkMs = clock.ElapsedMilliseconds;
            }

            /// <summary>Counts until done or budgetMs has passed on <paramref name="clock"/> (null: a fresh one).
            /// Returns true when the count is complete.</summary>
            internal bool Step(Stopwatch clock, int budgetMs)
            {
                if (Done) return true;
                var own = Stopwatch.StartNew();
                if (clock == null) clock = own;
                int count = Count;
                while (_pos < _ids.Count)
                {
                    ElementId id = _ids[_pos++];
                    if (WorksharingUtils.GetCheckoutStatus(Doc, id) == CheckoutStatus.OwnedByCurrentUser
                        && !(Worksets > 0 && ViaWorkset(Doc, id, _me, _worksetOwners)))
                        count++;
                    // Checking the clock every 256 elements keeps its cost negligible.
                    if ((_pos & 0xFF) == 0 && clock.ElapsedMilliseconds >= budgetMs) break;
                }
                Count = count;
                WorkMs += own.ElapsedMilliseconds;
                if (_pos >= _ids.Count) Done = true;
                return Done;
            }
        }

        /// <summary>Everything every user owns, for the ownership panel.</summary>
        internal static OwnershipSnapshot Scan(Document doc)
        {
            var clock = Stopwatch.StartNew();
            var snap = new OwnershipSnapshot
            {
                DocumentTitle = doc?.Title ?? "",
                CurrentUser = doc?.Application.Username ?? "",
                TakenAt = DateTime.Now,
            };
            if (doc == null || !doc.IsWorkshared) return snap;

            var worksetOwners = WorksetOwners(doc);
            var worksetNames = new Dictionary<int, string>();
            foreach (Workset ws in new FilteredWorksetCollector(doc).ToWorksets())
            {
                worksetNames[ws.Id.IntegerValue] = ws.Name;
                if (!string.IsNullOrEmpty(ws.Owner))
                    snap.Worksets.Add(new OwnershipSnapshot.WorksetRow { Name = ws.Name, Kind = KindName(ws.Kind), Owner = ws.Owner });
            }

            foreach (ElementId id in AllElements(doc).ToElementIds())
            {
                snap.ElementsScanned++;
                var status = WorksharingUtils.GetCheckoutStatus(doc, id, out string owner);
                if (status == CheckoutStatus.NotOwned || string.IsNullOrEmpty(owner)) continue;
                if (ViaWorkset(doc, id, owner, worksetOwners)) continue;

                Element el = doc.GetElement(id);
                if (el == null) continue;
                worksetNames.TryGetValue(el.WorksetId.IntegerValue, out string wsName);
                snap.Elements.Add(new OwnershipSnapshot.ElementRow
                {
                    Id = id.GetIdValue(),
                    UniqueId = el.UniqueId,
                    Owner = owner,
                    Category = el.Category?.Name ?? (el is ElementType ? "Type" : el.GetType().Name),
                    Name = SafeName(el),
                    Workset = wsName ?? "",
                    IsType = el is ElementType,
                });
            }

            snap.ElapsedMs = clock.ElapsedMilliseconds;
            Log.Info($"[Ownership] scanned {snap.ElementsScanned} elements in {snap.ElapsedMs} ms: " +
                     $"{snap.Elements.Count} owned individually, {snap.Worksets.Count} owned workset(s)");
            return snap;
        }

        // Instances and types: both can be borrowed.
        private static FilteredElementCollector AllElements(Document doc) =>
            new FilteredElementCollector(doc).WherePasses(
                new LogicalOrFilter(new ElementIsElementTypeFilter(false), new ElementIsElementTypeFilter(true)));

        private static Dictionary<int, string> WorksetOwners(Document doc)
        {
            var owners = new Dictionary<int, string>();
            foreach (Workset ws in new FilteredWorksetCollector(doc).ToWorksets())
                if (!string.IsNullOrEmpty(ws.Owner)) owners[ws.Id.IntegerValue] = ws.Owner;
            return owners;
        }

        // True when the element's owner holds it by owning its workset rather than by borrowing it.
        private static bool ViaWorkset(Document doc, ElementId id, string owner, Dictionary<int, string> worksetOwners)
        {
            if (worksetOwners.Count == 0) return false;
            Element el = doc.GetElement(id);
            if (el == null) return false;
            return worksetOwners.TryGetValue(el.WorksetId.IntegerValue, out string wsOwner) && SameUser(wsOwner, owner);
        }

        internal static bool SameUser(string a, string b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

        private static string SafeName(Element el)
        {
            try
            {
                if (el is ElementType t && !string.IsNullOrEmpty(t.FamilyName)) return t.FamilyName + ": " + t.Name;
                if (el is FamilyInstance fi) return fi.Symbol.FamilyName + ": " + ElementNames.Of(fi);
                return el.Name ?? "";
            }
            catch { return ""; }
        }

        private static string KindName(WorksetKind kind)
        {
            switch (kind)
            {
                case WorksetKind.UserWorkset: return "User workset";
                case WorksetKind.FamilyWorkset: return "Family";
                case WorksetKind.StandardWorkset: return "Project standards";
                case WorksetKind.ViewWorkset: return "View";
                default: return kind.ToString();
            }
        }
    }
}
