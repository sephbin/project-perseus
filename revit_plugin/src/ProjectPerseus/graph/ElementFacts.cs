using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.revit;
using Element = Autodesk.Revit.DB.Element;
using StorageType = Autodesk.Revit.DB.StorageType;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// What a util/RuleFilter rule reads from an element: Category, Family, Type, Name (as the Graph panel lists it),
    /// Level, Workset, Id, or a parameter by name (the element's own, else its type's; display text as Revit shows it).
    /// Snapshot() reads those for a sample of elements (plus every parameter they carry) so the filter editor can
    /// suggest values and count matches without an API context. API context only.
    /// </summary>
    internal static class ElementFacts
    {
        internal static Func<string, string, string> Of(Element el)
        {
            var cache = new Dictionary<string, string>();
            return (field, param) =>
            {
                string key = field == "Parameter" ? "param:" + param : field;
                if (!cache.TryGetValue(key, out var v)) cache[key] = v = Value(el, field, param);
                return v;
            };
        }

        internal static string Value(Element el, string field, string param)
        {
            if (el == null) return null;
            try
            {
                switch (field)
                {
                    case "Category": return GraphCollector.CategoryOf(el);
                    case "Family": return FamilyOf(el);
                    case "Type": return el is ElementType ? el.Name : ElementNames.Of(el);
                    case "Name": return GraphCollector.Describe(el);
                    case "Level": return new DerivedRelations(el.Document).LevelOf(el)?.Name;
                    case "Workset": return WorksetOf(el);
                    case "Id": return el.Id.GetIdValue().ToString();
                    case "Parameter": return ParamText(el, param);
                    default: return null;
                }
            }
            catch { return null; }
        }

        private static string FamilyOf(Element el)
        {
            if (el is FamilyInstance fi) return fi.Symbol?.FamilyName;
            if (el is ElementType et) return et.FamilyName;
            var type = el.Document.GetElement(el.GetTypeId()) as ElementType;
            return type?.FamilyName;
        }

        private static string WorksetOf(Element el)
        {
            var doc = el.Document;
            if (!doc.IsWorkshared) return null;
            var id = el.WorksetId;
            return id == null || id == WorksetId.InvalidWorksetId ? null : doc.GetWorksetTable().GetWorkset(id)?.Name;
        }

        private static string ParamText(Element el, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var p = el.LookupParameter(name);
            if (p == null)
            {
                var type = el.Document.GetElement(el.GetTypeId());
                p = type?.LookupParameter(name);
            }
            return p == null ? null : Text(p);
        }

        private static string Text(Parameter p)
        {
            if (!p.HasValue) return null;
            switch (p.StorageType)
            {
                case StorageType.String: return p.AsString();
                case StorageType.ElementId:
                    return p.AsValueString() ?? p.AsElementId()?.GetIdValue().ToString();
                default: return p.AsValueString() ?? (p.StorageType == StorageType.Integer ? p.AsInteger().ToString() : p.AsDouble().ToString("G6"));
            }
        }

        /// <summary>Field / parameter values of sample elements, read once for the filter editor (no API needed after).</summary>
        internal sealed class Snapshot
        {
            /// <summary>Per element: "Category", "Family", ... and "param:&lt;name&gt;" -> text.</summary>
            internal readonly List<Dictionary<string, string>> Rows = new List<Dictionary<string, string>>();
            internal readonly SortedSet<string> ParameterNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>How many elements the sample was taken from (Rows.Count may be smaller).</summary>
            internal int Total;

            internal Func<string, string, string> Accessor(Dictionary<string, string> row) =>
                (field, param) => row.TryGetValue(field == "Parameter" ? "param:" + param : field, out var v) ? v : null;

            /// <summary>Distinct values of a field (or parameter) in the sample, most common first.</summary>
            internal List<string> Values(string field, string param, int max = 200)
            {
                string key = field == "Parameter" ? "param:" + param : field;
                return Rows.Select(r => r.TryGetValue(key, out var v) ? v : null).Where(v => !string.IsNullOrWhiteSpace(v))
                           .GroupBy(v => v, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                           .Take(max).Select(g => g.Key).ToList();
            }
        }

        /// <summary>Reads up to <paramref name="max"/> of the elements (all standard fields + their instance and type parameters).</summary>
        internal static Snapshot Take(Document doc, IEnumerable<long> ids, int max = 800)
        {
            var snap = new Snapshot();
            var list = ids?.Distinct().ToList() ?? new List<long>();
            snap.Total = list.Count;
            // Spread the sample over the list instead of only its start.
            int step = Math.Max(1, list.Count / Math.Max(1, max));
            var typeParams = new Dictionary<long, Dictionary<string, string>>();
            for (int i = 0; i < list.Count && snap.Rows.Count < max; i += step)
            {
                var el = doc.GetElement(RevitExtensions.CreateId(list[i]));
                if (el == null) continue;
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in util.RuleFilter.Fields)
                    if (f != "Parameter") row[f] = Value(el, f, null);
                try
                {
                    // Type parameters first, instance parameters override (what ParamText reads).
                    long typeId = el.GetTypeId().GetIdValue();
                    if (typeId > 0)
                    {
                        if (!typeParams.TryGetValue(typeId, out var tp))
                        {
                            tp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            var type = doc.GetElement(el.GetTypeId());
                            if (type != null) foreach (Parameter p in type.Parameters) Put(tp, p);
                            typeParams[typeId] = tp;
                        }
                        foreach (var kv in tp) row["param:" + kv.Key] = kv.Value;
                    }
                    var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Parameter p in el.Parameters) Put(own, p);
                    foreach (var kv in own) row["param:" + kv.Key] = kv.Value;
                }
                catch { /* parameters unavailable: standard fields only */ }
                foreach (var k in row.Keys) if (k.StartsWith("param:", StringComparison.Ordinal)) snap.ParameterNames.Add(k.Substring(6));
                snap.Rows.Add(row);
            }
            return snap;
        }

        /// <summary>
        /// A sample of the whole model for the relationship type editor: up to <paramref name="perCategory"/> elements of
        /// every model category (so small categories such as Rooms are never missed), at most <paramref name="max"/> in all.
        /// </summary>
        internal static Snapshot ModelSample(Document doc, int perCategory = 30, int max = 1500)
        {
            var byCat = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            foreach (var el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                var cat = el.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model || el.ViewSpecific) continue;
                total++;
                if (!byCat.TryGetValue(cat.Name, out var list)) byCat[cat.Name] = list = new List<long>();
                if (list.Count < perCategory) list.Add(el.Id.GetIdValue());
            }
            // Round-robin over the categories so the cap keeps every category represented.
            var ids = new List<long>();
            for (int i = 0; ids.Count < max; i++)
            {
                bool any = false;
                foreach (var list in byCat.Values)
                    if (i < list.Count) { ids.Add(list[i]); any = true; if (ids.Count >= max) break; }
                if (!any) break;
            }
            var snap = Take(doc, ids, max);
            snap.Total = total;
            return snap;
        }

        private static void Put(Dictionary<string, string> into, Parameter p)
        {
            try
            {
                string name = p.Definition?.Name;
                if (string.IsNullOrEmpty(name) || into.ContainsKey(name)) return;
                into[name] = Text(p);
            }
            catch { /* skip unreadable parameter */ }
        }
    }
}
