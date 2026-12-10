using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.revit;

namespace ProjectPerseus.collections
{
    /// <summary>
    /// Sync upload: adds the members of every collection owner in the upload as connected elements, so the server has the
    /// member elements' parameters (django-perseus schedules read e.g. a sign pack's sign types and their "Sign Type").
    /// Members are stored as text ("id|name" slots or a JSON list), not ElementId parameters, so ElementDelta.
    /// GetReferencedIds never finds them. Runs after the connected-element harvest (the owner is usually a type that only
    /// arrives through "Type Id"). Read-only; Revit API context (the sync runners' post-sync step).
    /// </summary>
    internal static class CollectionMemberHarvest
    {
        /// <summary>Appends deltas for collection members not already in <paramref name="deltas"/>. Returns how many.</summary>
        internal static int AddMemberDeltas(List<ElementDelta> deltas, Document doc, string docGuid)
        {
            var config = CollectionsCache.Get(docGuid);
            var collections = config?.Collections?.Where(c => c != null && c.Enabled).ToList();
            if (collections == null || collections.Count == 0 || deltas == null || deltas.Count == 0) return 0;

            var present = new HashSet<long>(deltas.Select(d => d.Element.Id));
            var memberIds = new HashSet<long>();
            var membersNames = collections.ToDictionary(c => c, c => CollectionStore.MembersName(doc, c));
            int owners = 0;
            foreach (long id in present)
            {
                Autodesk.Revit.DB.Element el;
                try { el = doc.GetElement(RevitExtensions.CreateId(id)); }
                catch { continue; }
                if (el == null) continue;
                foreach (var c in collections)
                {
                    try
                    {
                        if (!CollectionStore.IsOwner(el, c)) continue;
                        owners++;
                        foreach (var m in CollectionStore.ReadMembers(el, c, membersNames[c], out _))
                            if (!m.IsEmpty && m.Id > 0 && !present.Contains(m.Id))
                                memberIds.Add(m.Id);
                    }
                    catch (Exception ex)
                    {
                        Log.Info($"[CollectionMemberHarvest] {c.Name} on {id}: {ex.Message}");
                    }
                }
            }
            if (memberIds.Count > 0)
                deltas.AddRange(ElementDelta.CreateListFromIds(memberIds, doc, docGuid));
            Log.Info($"[CollectionMemberHarvest] {owners} collection owner(s) in the upload; {memberIds.Count} member element(s) added.");
            return memberIds.Count;
        }
    }
}
