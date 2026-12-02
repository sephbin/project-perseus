using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using ProjectPerseus.revit;
using StorageType = Autodesk.Revit.DB.StorageType;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// The relationships Revit already knows (graph/DerivedEdgeTypes), read from the API. Outgoing = the element's own
    /// relations (its room, host, level...); Incoming = what relates to an element (a room's furniture and doors, a
    /// wall's inserts, a type's instances, a group's members), searched around it and capped.
    /// Related() is also what Auto Parameters tokens ({Room.Number}, {Host.Mark}) resolve through
    /// (ids/RelatedValueResolver), so the panel shows exactly what templates read. API context only.
    /// </summary>
    internal sealed class DerivedRelations
    {
        private readonly Document _doc;

        internal DerivedRelations(Document doc) { _doc = doc; }

        /// <summary>
        /// The element related to <paramref name="el"/> by kind ("Level", "Host", "Type", "Group", "Room", "Space",
        /// "ToRoom", "FromRoom"), or null. May throw for elements the API can't answer for; callers catch.
        /// </summary>
        internal Element Related(Element el, string kind)
        {
            switch (kind)
            {
                case "Level": return LevelOf(el);
                case "Host": return (el as FamilyInstance)?.Host;
                case "Type": return Get(el.GetTypeId());
                case "Group": return Get(el.GroupId);
                case "Room": return (el as FamilyInstance)?.Room ?? RoomAt(el);
                case "Space": return (el as FamilyInstance)?.Space ?? SpaceAt(el);
                // Doors / windows: the rooms on either side (final phase). Null for other elements.
                case "ToRoom": return (el as FamilyInstance)?.ToRoom;
                case "FromRoom": return (el as FamilyInstance)?.FromRoom;
                default: return null;
            }
        }

        /// <summary>The element's derived relations: (edge type key, other element). Never the element itself.</summary>
        /// <param name="wanted">Edge type keys to work out (null = all): hidden types cost nothing (room lookups are slow).</param>
        internal List<(string key, Element to)> Outgoing(Element el, Func<string, bool> wanted = null)
        {
            var list = new List<(string, Element)>();
            if (el == null || el is ElementType) return list;
            bool spatial = el is SpatialElement;
            foreach (var t in DerivedEdgeTypes.All)
            {
                if (wanted != null && !wanted(t.Key)) continue;
                // A room's location point lies in itself; rooms / spaces / areas aren't "in" one another here.
                if (spatial && (t.Key == DerivedEdgeTypes.Room || t.Key == DerivedEdgeTypes.Space)) continue;
                Element other;
                try { other = Related(el, DerivedEdgeTypes.KindOf(t.Key)); }
                catch { other = null; }
                if (other == null || other.Id == el.Id) continue;
                list.Add((t.Key, other));
            }
            return list;
        }

        /// <summary>
        /// Elements whose derived relation points at <paramref name="target"/>: (edge type key, from element).
        /// Rooms / spaces: elements and doors around them; host objects: their hosted families; family types and
        /// other types: their instances; groups: their members. Levels are not searched (every element on them).
        /// At most <paramref name="cap"/> results; <paramref name="truncated"/> says some were left out.
        /// </summary>
        internal List<(string key, Element from)> Incoming(Element target, int cap, out bool truncated, Func<string, bool> wanted = null)
        {
            truncated = false;
            var list = new List<(string, Element)>();
            if (target == null) return list;
            bool W(string k) => wanted == null || wanted(k);
            try
            {
                if (target is Room)
                {
                    if (W(DerivedEdgeTypes.Room) || W(DerivedEdgeTypes.ToRoom) || W(DerivedEdgeTypes.FromRoom))
                        AroundSpatial((SpatialElement)target, list, cap, ref truncated, wanted);
                }
                else if (target is Space)
                {
                    if (W(DerivedEdgeTypes.Space)) AroundSpatial((SpatialElement)target, list, cap, ref truncated, wanted);
                }
                else if (target is Group group)
                {
                    if (!W(DerivedEdgeTypes.Group)) return list;
                    foreach (var id in group.GetMemberIds())
                    {
                        if (!Add(list, DerivedEdgeTypes.Group, Get(id), cap)) { truncated = true; break; }
                    }
                }
                else if (target is ElementType type)
                {
                    if (W(DerivedEdgeTypes.Type)) InstancesOf(type, list, cap, ref truncated);
                }
                else if (W(DerivedEdgeTypes.Host))
                    HostedBy(target, list, cap, ref truncated);
            }
            catch (Exception ex) { logging.Log.Info($"[Graph] incoming of {target.Id.GetIdValue()}: {ex.Message}"); }
            return list;
        }

        private static bool Add(List<(string, Element)> list, string key, Element from, int cap)
        {
            if (from == null) return true;
            if (list.Count >= cap) return false;
            list.Add((key, from));
            return true;
        }

        // Rooms / spaces: model elements whose box meets the room's box, kept when their room / space (or a door's
        // To / From room) is this one.
        private void AroundSpatial(SpatialElement target, List<(string, Element)> list, int cap, ref bool truncated, Func<string, bool> wanted = null)
        {
            var box = target.get_BoundingBox(null);
            if (box == null) return;
            bool isSpace = target is Space;
            var filter = new BoundingBoxIntersectsFilter(new Outline(box.Min, box.Max));
            var near = new FilteredElementCollector(_doc).WhereElementIsNotElementType().WherePasses(filter);
            foreach (var el in near)
            {
                if (el.Id == target.Id || el is SpatialElement || el.ViewSpecific) continue;
                var cat = el.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model) continue;
                foreach (var (key, to) in Outgoing(el, wanted))
                {
                    if (to.Id != target.Id) continue;
                    bool fits = isSpace ? key == DerivedEdgeTypes.Space
                                        : key == DerivedEdgeTypes.Room || key == DerivedEdgeTypes.ToRoom || key == DerivedEdgeTypes.FromRoom;
                    if (!fits) continue;
                    if (!Add(list, key, el, cap)) { truncated = true; return; }
                }
            }
        }

        private void InstancesOf(ElementType type, List<(string, Element)> list, int cap, ref bool truncated)
        {
            IEnumerable<Element> instances;
            if (type is FamilySymbol symbol)
                instances = new FilteredElementCollector(_doc).WherePasses(new FamilyInstanceFilter(_doc, symbol.Id));
            else
            {
                // Other types (wall / floor types...): category first (quick filter), then the type parameter.
                if (type.Category == null) return;
                var rule = ParameterFilterRuleFactory.CreateEqualsRule(new ElementId(BuiltInParameter.ELEM_TYPE_PARAM), type.Id);
                instances = new FilteredElementCollector(_doc).OfCategoryId(type.Category.Id).WhereElementIsNotElementType()
                    .WherePasses(new ElementParameterFilter(rule));
            }
            foreach (var el in instances)
                if (!Add(list, DerivedEdgeTypes.Type, el, cap)) { truncated = true; return; }
        }

        // Families hosted by this element (inserts in a wall, face-hosted fixtures on a floor or ceiling): family
        // instances around it whose Host is this element.
        private void HostedBy(Element target, List<(string, Element)> list, int cap, ref bool truncated)
        {
            if (!(target is HostObject)) return;
            var box = target.get_BoundingBox(null);
            if (box == null) return;
            var grow = new XYZ(0.5, 0.5, 0.5);
            var filter = new BoundingBoxIntersectsFilter(new Outline(box.Min - grow, box.Max + grow));
            foreach (var el in new FilteredElementCollector(_doc).OfClass(typeof(FamilyInstance)).WherePasses(filter))
            {
                var host = (el as FamilyInstance)?.Host;
                if (host == null || host.Id != target.Id) continue;
                if (!Add(list, DerivedEdgeTypes.Host, el, cap)) { truncated = true; return; }
            }
        }

        private Element Get(ElementId id) =>
            id == null || id == ElementId.InvalidElementId ? null : _doc.GetElement(id);

        internal Element LevelOf(Element el)
        {
            Element level = Get(el.LevelId);
            if (level != null) return level;

            // Hosted/level-based elements keep their level in a parameter rather than Element.LevelId.
            foreach (var bip in new[]
            {
                BuiltInParameter.SCHEDULE_LEVEL_PARAM, BuiltInParameter.FAMILY_LEVEL_PARAM,
                BuiltInParameter.WALL_BASE_CONSTRAINT,
            })
            {
                var p = el.get_Parameter(bip);
                if (p != null && p.StorageType == StorageType.ElementId)
                {
                    level = Get(p.AsElementId());
                    if (level != null) return level;
                }
            }
            return null;
        }

        /// <summary>The element's location point (curve midpoint), nudged up 0.1 ft so a point on the floor finishes
        /// inside the room volume, not on its boundary; null without a location.</summary>
        internal static XYZ PointOf(Element el)
        {
            XYZ pt = null;
            if (el.Location is LocationPoint lp) pt = lp.Point;
            else if (el.Location is LocationCurve lc) pt = lc.Curve.Evaluate(0.5, true);
            return pt == null ? null : new XYZ(pt.X, pt.Y, pt.Z + 0.1);
        }

        private Element RoomAt(Element el)
        {
            var pt = PointOf(el);
            return pt == null ? null : _doc.GetRoomAtPoint(pt);
        }

        private Element SpaceAt(Element el)
        {
            var pt = PointOf(el);
            return pt == null ? null : _doc.GetSpaceAtPoint(pt);
        }
    }
}
