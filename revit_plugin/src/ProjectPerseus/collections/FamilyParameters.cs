using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using ProjectPerseus.ids;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.naming;
using ProjectPerseus.revit;
using Element = Autodesk.Revit.DB.Element;
using StorageType = Autodesk.Revit.DB.StorageType;

namespace ProjectPerseus.collections
{
    /// <summary>
    /// Collection members parameters stored IN THE OWNERS' FAMILIES (CollectionDto.InFamily, the default) instead of as
    /// project parameters: a shared parameter (Perseus's locked GUID) added to the family, so each family type keeps its
    /// member list when the family is saved out and loaded into another project. Members are re-matched by name there
    /// (ReferenceResolver: stale -> Fix).
    ///
    /// AddToFamily: EditFamily -> FamilyManager.AddParameter -> LoadFamily back (project values kept) -> close. API context,
    /// outside any transaction, never inside DocumentChanged. MoveToFamilies: one-off migration of a model whose members
    /// parameter was made as a project parameter (values backed up to %AppData%\ProjectPerseus\collection_backups first).
    /// </summary>
    internal static class FamilyParameters
    {
        /// <summary>The loadable, editable family of an owner (type or placed instance); null for system / in-place families.</summary>
        internal static Family FamilyOf(Element owner)
        {
            FamilySymbol sym = owner as FamilySymbol ?? (owner as FamilyInstance)?.Symbol;
            var f = sym?.Family;
            return f != null && !f.IsInPlace && f.IsEditable ? f : null;
        }

        /// <summary>Why the family can't be edited and loaded back now, or null.</summary>
        internal static string Blocker(Document doc, Family f)
        {
            if (!IdAssigner.CanEdit(doc, f.Id)) return $"the family '{f.Name}' is checked out by someone else or out of date (reload latest)";
            foreach (var id in f.GetFamilySymbolIds())
                if (!IdAssigner.CanEdit(doc, id))
                    return $"the type '{doc.GetElement(id)?.Name}' of '{f.Name}' is checked out by someone else or out of date (reload latest)";
            foreach (Document d in doc.Application.Documents)
                if (d.IsFamilyDocument && string.Equals(Path.GetFileNameWithoutExtension(d.Title), f.Name, StringComparison.OrdinalIgnoreCase))
                    return $"the family '{f.Name}' is open in the family editor; close it first";
            return null;
        }

        private static bool Has(FamilyManager fm, string name, Guid? guid)
        {
            if (fm.get_Parameter(name) != null) return true;
            if (guid == null) return false;
            foreach (FamilyParameter p in fm.Parameters)
                if (p.IsShared && p.GUID == guid.Value) return true;
            return false;
        }

        /// <summary>
        /// Adds the parameters (name, GUID; null = Perseus's locked one) the family doesn't have yet as type (isInstance
        /// false) or instance parameters, then loads it back keeping the project's values. Returns an error or null;
        /// added = how many were added (0 = the family had them all, nothing loaded).
        /// </summary>
        internal static string AddToFamily(Document doc, Family family, IList<(string Name, Guid? Guid)> parameters, bool isInstance,
                                           string groupKey, out int added)
        {
            added = 0;
            string block = Blocker(doc, family);
            if (block != null) return $"couldn't add the parameter to the family: {block}.";
            string familyName = family.Name;
            Document fam = null;
            try
            {
                fam = doc.EditFamily(family);
                var fm = fam.FamilyManager;
                var missing = parameters.Where(p => !Has(fm, p.Name, p.Guid)).ToList();
                if (missing.Count == 0) return null;
                SharedParameterManager.WithDefinitions(doc, def =>
                {
                    using (var tx = new Transaction(fam, "Perseus: Add collection parameter"))
                    {
                        tx.Start();
                        foreach (var p in missing) fm.AddParameter(def(p.Name, p.Guid), SharedParameterManager.GroupFor(groupKey), isInstance);
                        tx.Commit();
                    }
                    return 0;
                });
                added = missing.Count;
                fam.LoadFamily(doc, new KeepProjectValues());
                Log.Info($"[FamilyParameters] '{familyName}': added {string.Join(", ", missing.Select(p => p.Name))} " +
                         $"({(isInstance ? "instance" : "type")}) and loaded it back.");
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[FamilyParameters] '{familyName}': {ex.Message}");
                added = 0;
                return $"couldn't add the parameter to the family '{familyName}': {ex.Message}";
            }
            finally
            {
                try { fam?.Close(false); }
                catch (Exception ex) { Log.Info($"[FamilyParameters] closing '{familyName}': {ex.Message}"); }
            }
        }

        /// <summary>Reload keeps the values the project holds (the new parameter starts empty).</summary>
        private class KeepProjectValues : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Project;
                overwriteParameterValues = false;
                return true;
            }
        }

        /// <summary>A project parameter bound in the model that holds a collection's members.</summary>
        internal class Bound
        {
            public InternalDefinition Def;
            public ElementBinding Binding;
            public Guid? Guid;
            public string Name => Def.Name;
        }

        /// <summary>Project parameters (bound in doc) holding the collection's members: the list parameter, or each slot.</summary>
        internal static List<Bound> ProjectBound(Document doc, CollectionDto c, string membersName)
        {
            var list = new List<Bound>();
            if (string.IsNullOrEmpty(membersName)) return list;
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
            {
                if (!(it.Key is InternalDefinition def)) continue;
                bool match = c.UsesSlots
                    ? ReferenceCodec.SlotNumber(membersName, def.Name) > 0
                    : string.Equals(def.Name, membersName, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
                list.Add(new Bound { Def = def, Binding = it.Current as ElementBinding, Guid = (doc.GetElement(def.Id) as SharedParameterElement)?.GuidValue });
            }
            return list;
        }

        internal class MoveResult
        {
            public int Families, Elements, Values;
            public string Backup;
            public List<string> Problems = new List<string>();
        }

        private class Holder
        {
            public Element El;
            public Family Family;
            public Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// One-off migration: the collection's members project parameter(s) become family parameters with the SAME GUID
        /// (schedules / tags reading the shared parameter keep working). Checks everything first and changes nothing when an
        /// element holding members is checked out by someone else, isn't a loadable family, or its family is open. Then:
        /// values backed up to a JSON file, project binding removed, parameter added to each family holding members and
        /// loaded back, values written back. Returns an error (nothing changed) or null; result says what happened.
        /// </summary>
        internal static string MoveToFamilies(Document doc, CollectionDto c, out MoveResult result)
        {
            result = new MoveResult();
            string membersName = CollectionStore.MembersName(doc, c);
            var bound = ProjectBound(doc, c, membersName);
            if (bound.Count == 0) return $"'{membersName}' isn't a project parameter in this model: nothing to move.";

            // Every element of the bound categories holding a value (owners and anything else the binding reached).
            var holders = new Dictionary<ElementId, Holder>();
            foreach (var b in bound)
            {
                var cats = b.Binding?.Categories.Cast<Category>().Select(x => x.Id).ToList() ?? new List<ElementId>();
                if (cats.Count == 0) continue;
                var col = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats));
                col = b.Binding is TypeBinding ? col.WhereElementIsElementType() : col.WhereElementIsNotElementType();
                foreach (Element el in col)
                {
                    string v = el.get_Parameter(b.Def)?.AsString();
                    if (string.IsNullOrEmpty(v)) continue;
                    if (!holders.TryGetValue(el.Id, out var h)) holders[el.Id] = h = new Holder { El = el, Family = FamilyOf(el) };
                    h.Values[b.Name] = v;
                }
            }

            // Refuse before touching anything.
            var refuse = new List<string>();
            foreach (var h in holders.Values)
            {
                if (h.Family == null) refuse.Add($"{CollectionStore.NameOf(h.El)} isn't a loadable family (system or in-place), so it can't hold the parameter itself");
                else if (!IdAssigner.CanEdit(doc, h.El.Id)) refuse.Add($"{CollectionStore.NameOf(h.El)} is checked out by someone else or out of date");
            }
            var families = holders.Values.Where(h => h.Family != null).Select(h => h.Family).GroupBy(f => f.Id).Select(g => g.First()).ToList();
            foreach (var f in families)
            {
                string why = Blocker(doc, f);
                if (why != null) refuse.Add(why);
            }
            if (refuse.Count > 0)
                return "Nothing was changed: " + string.Join("; ", refuse.Distinct().Take(5)) + (refuse.Count > 5 ? $" (+{refuse.Count - 5} more)" : "") + ".";

            result.Backup = Backup(doc, c, holders.Values);
            bool isInstance = !(bound[0].Binding is TypeBinding);
            var parameters = bound.Select(b => (b.Name, b.Guid)).ToList();

            using (var tx = new Transaction(doc, $"Perseus: Remove project parameter '{membersName}'"))
            {
                tx.Start();
                foreach (var b in bound) doc.ParameterBindings.Remove(b.Def);
                if (tx.Commit() != TransactionStatus.Committed) return "Revit didn't remove the project parameter; nothing was changed.";
            }
            Log.Info($"[FamilyParameters] {c.Name}: removed project parameter(s) {string.Join(", ", bound.Select(b => b.Name))}; " +
                     $"{holders.Count} element(s) in {families.Count} famil(ies) held values (backup {result.Backup}).");

            string group = ParameterNames.Group(doc);
            var loaded = new HashSet<ElementId>();
            foreach (var f in families)
            {
                string err = AddToFamily(doc, f, parameters, isInstance, group, out int added);
                if (err != null) { result.Problems.Add(err); continue; }
                loaded.Add(f.Id);
                if (added > 0) result.Families++;
            }

            using (var tx = new Transaction(doc, $"Perseus: Restore '{membersName}' values"))
            {
                tx.Start();
                foreach (var h in holders.Values)
                {
                    if (!loaded.Contains(h.Family.Id)) continue;
                    var el = doc.GetElement(h.El.Id);
                    int wrote = 0;
                    foreach (var kv in h.Values)
                    {
                        var b = bound.First(x => string.Equals(x.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                        var p = (b.Guid.HasValue ? el?.get_Parameter(b.Guid.Value) : null) ?? el?.LookupParameter(kv.Key);
                        if (p != null && p.StorageType == StorageType.String && p.Set(kv.Value)) { wrote++; result.Values++; }
                        else result.Problems.Add($"couldn't write '{kv.Key}' back on {CollectionStore.NameOf(el ?? h.El)}");
                    }
                    if (wrote > 0) result.Elements++;
                }
                tx.Commit();
            }
            if (result.Problems.Count > 0)
                Log.Warn($"[FamilyParameters] {c.Name} move: {string.Join("; ", result.Problems)} (values are in {result.Backup}).");
            Log.Info($"[FamilyParameters] {c.Name}: moved into {families.Count} famil(ies), {result.Values} value(s) on {result.Elements} element(s) restored.");
            return null;
        }

        private static string Backup(Document doc, CollectionDto c, IEnumerable<Holder> holders)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectPerseus", "collection_backups");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"{Safe(doc.Title)}-{Safe(c.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                var data = new
                {
                    model = doc.Title,
                    collection = c.Name,
                    saved = DateTime.Now.ToString("o"),
                    elements = holders.Select(h => new
                    {
                        unique_id = h.El.UniqueId, id = h.El.Id.GetIdValue(), name = CollectionStore.NameOf(h.El),
                        family = h.Family?.Name, values = h.Values,
                    }),
                };
                File.WriteAllText(file, JsonConvert.SerializeObject(data, Formatting.Indented));
                return file;
            }
            catch (Exception ex)
            {
                Log.Warn($"[FamilyParameters] backup failed: {ex.Message}");
                return "(backup failed: " + ex.Message + ")";
            }
        }

        private static string Safe(string s) => string.Concat((s ?? "").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
    }
}
