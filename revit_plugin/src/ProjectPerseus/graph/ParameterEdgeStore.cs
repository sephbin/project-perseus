using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.collections;
using ProjectPerseus.ids;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.naming;
using ProjectPerseus.revit;
using Element = Autodesk.Revit.DB.Element;
using StorageType = Autodesk.Revit.DB.StorageType;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Authored relationships stored in a locked Perseus parameter on the 'from' element (GRAPH_PLAN.md "parameter
    /// store"): the to element's ElementId and name as "12345|Plant Room 3" (collections/ReferenceCodec slot text) when
    /// the 'from' end holds one edge, else a JSON list [{"id":..,"name":..}]. Visible in schedules; writing checks the
    /// from element out. Parameter name: the model's record (naming/ParameterNames key "graph.&lt;key&gt;"), else the
    /// server's resolved name. API context only.
    /// </summary>
    internal static class ParameterEdgeStore
    {
        internal static string NamingKey(GraphEdgeType t) => "graph." + t.Key;

        /// <summary>The parameter name this type uses in this model.</summary>
        internal static string NameIn(Document doc, GraphEdgeType t)
        {
            string recorded = ParameterNames.Recorded(doc, NamingKey(t));
            if (!string.IsNullOrWhiteSpace(recorded)) return recorded;
            if (!string.IsNullOrWhiteSpace(t.ParameterName)) return t.ParameterName.Trim();
            string baseName = string.IsNullOrWhiteSpace(t.ParameterBase) ? t.Name : t.ParameterBase;
            return ParameterNames.WithPrefix(doc, (baseName ?? "").Trim());
        }

        /// <summary>True when the 'from' end can hold several edges (stored as a JSON list).</summary>
        internal static bool Multi(GraphEdgeType t) => !EdgeFold.SingleFrom(t.Cardinality);

        /// <summary>The stored references of one element (empty when none / no parameter).</summary>
        internal static List<MemberRef> Read(Element from, string name)
        {
            var p = from?.LookupParameter(name);
            if (p == null || p.StorageType != StorageType.String) return new List<MemberRef>();
            string text = p.AsString();
            if (string.IsNullOrWhiteSpace(text)) return new List<MemberRef>();
            text = text.Trim();
            if (text.StartsWith("[")) return ReferenceCodec.DecodeList(text, out _).Where(r => !r.IsEmpty).ToList();
            var one = ReferenceCodec.DecodeSlot(text);
            return one.IsEmpty ? new List<MemberRef>() : new List<MemberRef> { one };
        }

        /// <summary>Writes the references (inside the caller's transaction); null = ok, else why not.</summary>
        internal static string Write(Element from, string name, IList<MemberRef> refs, bool multi)
        {
            var p = from?.LookupParameter(name);
            if (p == null) return $"'{ElementNames.Of(from)}' has no parameter '{name}'.";
            if (p.StorageType != StorageType.String) return $"'{name}' is not a text parameter.";
            var clean = (refs ?? new List<MemberRef>()).Where(r => !r.IsEmpty).ToList();
            string text = clean.Count == 0 ? "" : multi ? ReferenceCodec.EncodeList(clean) : ReferenceCodec.EncodeSlot(clean[0]);
            return p.Set(text) ? null : $"Revit refused the value of '{name}' on {from.Id.GetIdValue()}.";
        }

        internal static MemberRef RefTo(Element e) => e == null ? MemberRef.Empty : new MemberRef(e.Id.GetIdValue(), ElementNames.Of(e));

        /// <summary>Elements holding a value in the parameter: the categories it is bound to, read one by one.</summary>
        internal static IEnumerable<Element> Holders(Document doc, string name)
        {
            var cats = BoundCategories(doc, name);
            if (cats == null || cats.Count == 0) yield break;
            var col = new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(cats));
            foreach (var el in col)
            {
                var p = el.LookupParameter(name);
                if (p != null && p.StorageType == StorageType.String && !string.IsNullOrWhiteSpace(p.AsString())) yield return el;
            }
        }

        /// <summary>Categories the parameter is bound to (null when it isn't bound in this model).</summary>
        internal static List<ElementId> BoundCategories(Document doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
            {
                if (!(it.Key is Definition def) || !string.Equals(def.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!(it.Current is ElementBinding binding) || binding.Categories == null) return null;
                return binding.Categories.Cast<Category>().Select(c => c.Id).ToList();
            }
            return null;
        }

        /// <summary>
        /// Creates / extends the type's parameter (outside a transaction: it opens its own): instance, locked, on the
        /// categories its 'from' filter names (Category is / is one of at the top level), else every model category.
        /// </summary>
        internal static int Ensure(Document doc, GraphEdgeType t)
        {
            var req = new SharedParameterManager.Requirement
            {
                Name = NameIn(doc, t), Key = NamingKey(t), Categories = CategoriesOf(t.FromFilter),
                Group = ParameterNames.Group(doc), ReadOnly = true, TypeBinding = false,
            };
            int n = SharedParameterManager.EnsureParameters(doc, new List<SharedParameterManager.Requirement> { req });
            if (n > 0) Log.Info($"[Graph] relationship parameter '{req.Name}' ({t.Key}) created / extended" +
                                (req.Categories == null ? " on every category." : $" on {string.Join(", ", req.Categories)}."));
            return n;
        }

        /// <summary>Category names a filter limits its elements to (an enabled top-level "Category is / is one of" rule in an
        /// all-of group); null = can't tell (every category).</summary>
        internal static HashSet<string> CategoriesOf(RuleFilterNode f)
        {
            if (f == null || !f.IsGroup || f.Mode != RuleFilterNode.All) return null;
            HashSet<string> result = null;
            foreach (var r in f.Children ?? new List<RuleFilterNode>())
            {
                if (r.IsGroup || !r.Enabled || r.Field != "Category") continue;
                List<string> names = r.Op == "equals" ? new List<string> { (r.Value ?? "").Trim() }
                                   : r.Op == "one_of" ? util.RuleFilter.SplitList(r.Value) : null;
                if (names == null) continue;
                var set = new HashSet<string>(names.Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);
                result = result == null ? set : new HashSet<string>(result.Intersect(set, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            }
            return result != null && result.Count > 0 ? result : null;
        }
    }
}
