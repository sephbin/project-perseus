using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.naming;
using ProjectPerseus.util;

namespace ProjectPerseus.ids
{
    /// <summary>
    /// Creates and binds the shared parameters Perseus writes IDs into.
    ///
    /// Definitions live in a Perseus-managed shared parameter file
    /// (%AppData%\ProjectPerseus\Perseus_SharedParams.txt) so the firm's own file is never touched.
    /// GUIDs are derived from the parameter name, so every user and every model gets the same GUID
    /// and parameters stay consistent across worksets, transfers and schedules.
    /// The user's shared parameter file path is swapped only for the duration of the call and restored.
    /// Locked rule parameters (IdRuleDto.ReadOnly) are created with UserModifiable = false (greyed out in Properties and
    /// schedules, still written by Perseus) under their own GUID and file group; Revit can't change that flag on an
    /// existing parameter, so SwitchLock replaces the parameter and copies its values.
    /// </summary>
    internal static class SharedParameterManager
    {
        private const string GroupName = "Perseus";
        private const string LockedGroupName = "Perseus locked";

        internal class Requirement
        {
            public string Name;
            public string Key;             // naming/ParameterNames key for Perseus's own parameters (recorded on creation)
            public string RecordName;      // name recorded under Key (default Name; collection slots record their pattern)
            public bool TypeBinding;       // type parameter (reference collections living on types); default instance
            public HashSet<string> Categories; // null = every model category that accepts parameters
            public string Group = "other"; // key from Django's ID_PARAMETER_GROUPS; Perseus parameters default to "Other"
            public bool ReadOnly;          // UserModifiable = false (locked against hand edits)
        }

#if REVIT2024_OR_GREATER
        internal static ForgeTypeId GroupFor(string key)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "identity_data": return GroupTypeId.IdentityData;
                case "general": return GroupTypeId.General;
                case "data": return GroupTypeId.Data;
                case "text": return GroupTypeId.Text;
                case "construction": return GroupTypeId.Construction;
                case "graphics": return GroupTypeId.Graphics;
                case "constraints": return GroupTypeId.Constraints;
                case "phasing": return GroupTypeId.Phasing;
                case "materials": return GroupTypeId.Materials;
                case "visibility": return GroupTypeId.Visibility;
                case "geometry": return GroupTypeId.Geometry;
                case "ifc": return GroupTypeId.Ifc;
                default: return new ForgeTypeId(); // "other" / unknown: empty id is the "Other" group
            }
        }
#else
        internal static BuiltInParameterGroup GroupFor(string key)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "identity_data": return BuiltInParameterGroup.PG_IDENTITY_DATA;
                case "general": return BuiltInParameterGroup.PG_GENERAL;
                case "data": return BuiltInParameterGroup.PG_DATA;
                case "text": return BuiltInParameterGroup.PG_TEXT;
                case "construction": return BuiltInParameterGroup.PG_CONSTRUCTION;
                case "graphics": return BuiltInParameterGroup.PG_GRAPHICS;
                case "constraints": return BuiltInParameterGroup.PG_CONSTRAINTS;
                case "phasing": return BuiltInParameterGroup.PG_PHASING;
                case "materials": return BuiltInParameterGroup.PG_MATERIALS;
                case "visibility": return BuiltInParameterGroup.PG_VISIBILITY;
                case "geometry": return BuiltInParameterGroup.PG_GEOMETRY;
                case "ifc": return BuiltInParameterGroup.PG_IFC;
                default: return BuiltInParameterGroup.INVALID; // "other" / unknown
            }
        }
#endif

        internal static string FilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                         "ProjectPerseus", "Perseus_SharedParams.txt");

        internal static Guid GuidFor(string name) => GuidFor(name, false);

        /// <summary>Deterministic GUID; a locked parameter of the same name is a different parameter (different GUID).</summary>
        internal static Guid GuidFor(string name, bool readOnly)
        {
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(
                    (readOnly ? "ProjectPerseus.SharedParameter.Locked:" : "ProjectPerseus.SharedParameter:") +
                    name.Trim().ToLowerInvariant()));
                return new Guid(hash);
            }
        }

        // The Perseus file definition for a parameter (created when missing). Locked ones live in their own group so
        // both spellings of a name can sit in the file.
        private static Definition DefinitionFor(DefinitionFile file, string name, bool readOnly)
        {
            string groupName = readOnly ? LockedGroupName : GroupName;
            DefinitionGroup group = file.Groups.get_Item(groupName) ?? file.Groups.Create(groupName);
            Guid guid = GuidFor(name, readOnly);
            var existing = group.Definitions.get_Item(name);
            if (existing is ExternalDefinition found && (found.GUID == guid || !readOnly)) return existing; // unlocked: as before
            if (existing != null)
                throw new InvalidOperationException($"The Perseus shared parameter file holds another '{name}' in group '{groupName}'.");
            return group.Definitions.Create(new ExternalDefinitionCreationOptions(name, SpecTypeId.String.Text)
            {
                GUID = guid,
                Visible = true,
                UserModifiable = !readOnly,
            });
        }

        // Runs body with the Perseus shared parameter file open, restoring the user's file path afterwards.
        private static T WithPerseusFile<T>(Document doc, Func<DefinitionFile, T> body)
        {
            var app = doc.Application;
            string previousFile = app.SharedParametersFilename;
            try
            {
                EnsureFileExists();
                app.SharedParametersFilename = FilePath;
                DefinitionFile file = app.OpenSharedParameterFile();
                if (file == null) throw new InvalidOperationException("Could not open the Perseus shared parameter file.");
                return body(file);
            }
            finally
            {
                try { app.SharedParametersFilename = previousFile ?? ""; }
                catch (Exception ex) { Log.Warn($"[SharedParameterManager] Could not restore shared parameter file path: {ex.Message}"); }
            }
        }

        /// <summary>
        /// Runs body with the Perseus shared parameter file open. def(name, guid) = the file's text definition: guid null =
        /// Perseus's own locked parameter of that name; otherwise the definition carrying that GUID (Perseus's locked /
        /// unlocked one, or an adopted one). Used to add Perseus parameters to families (collections/FamilyParameters).
        /// </summary>
        internal static T WithDefinitions<T>(Document doc, Func<Func<string, Guid?, ExternalDefinition>, T> body) =>
            WithPerseusFile(doc, file => body((name, guid) =>
            {
                if (guid == null || guid.Value == GuidFor(name, true)) return (ExternalDefinition)DefinitionFor(file, name, true);
                if (guid.Value == GuidFor(name, false)) return (ExternalDefinition)DefinitionFor(file, name, false);
                return AdoptedDefinition(file, name, guid.Value, SpecTypeId.String.Text);
            }));

        /// <summary>A rule parameter whose lock state differs from the rule's (only Perseus's own parameters).</summary>
        internal class LockMismatch
        {
            public string Name;
            public bool WantReadOnly;
        }

        /// <summary>
        /// Enabled rules whose bound parameter is Perseus's own but locked the other way (the rule's Read-only option was
        /// changed after the parameter was created). Parameters from another shared parameter file are never touched.
        /// </summary>
        internal static List<LockMismatch> LockMismatches(Document doc, IdRulesDto rules)
        {
            var bound = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (SharedParameterElement spe in new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)))
                bound[spe.Name] = spe.GuidValue;
            var result = new List<LockMismatch>();
            foreach (var r in rules.Rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.ParameterName)))
            {
                string name = r.ParameterName.Trim();
                if (bound.TryGetValue(name, out var g) && g == GuidFor(name, !r.ReadOnly))
                    result.Add(new LockMismatch { Name = name, WantReadOnly = r.ReadOnly });
            }
            return result;
        }

        /// <summary>
        /// Replaces Perseus parameter <paramref name="name"/> with its locked (or unlocked) twin: same name, categories,
        /// group and vary-by-group setting, new GUID, every value copied across; one undo step. Refused (message
        /// returned, nothing changed) while any element holding a value is checked out by someone else or out of date
        /// with central. Schedules, filters and tags that used the old parameter lose it. Outside a transaction.
        /// </summary>
        internal static string SwitchLock(Document doc, string name, bool readOnly, out int copied, out int failed)
        {
            Guid oldGuid = GuidFor(name, !readOnly);
            var spe = new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>()
                .FirstOrDefault(s => s.GuidValue == oldGuid);
            if (spe == null) { copied = failed = 0; return $"'{name}' isn't a Perseus parameter in this model."; }
            return Replace(doc, spe, name, readOnly, null, (readOnly ? "Perseus: Lock " : "Perseus: Unlock ") + name, out copied, out failed);
        }

        /// <summary>
        /// Naming conventions: renames Perseus parameter <paramref name="key"/> from the name it has in this model to the
        /// convention's (naming/ParameterNames.Wanted) by replacing it like SwitchLock (same categories, group, vary-by-group;
        /// values copied; one undo step) and recording the new name. Refused (message, nothing changed) when the parameter
        /// isn't Perseus's own, the new name is already taken, or elements holding a value are checked out by someone else /
        /// out of date with central. Outside a transaction.
        /// </summary>
        internal static string Rename(Document doc, string key, out int copied, out int failed)
        {
            copied = failed = 0;
            string from = ParameterNames.For(doc, key), to = ParameterNames.Wanted(doc, key);
            if (string.Equals(from, to, StringComparison.Ordinal)) return null;
            var all = new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>().ToList();
            var spe = all.FirstOrDefault(s => string.Equals(s.Name, from, StringComparison.OrdinalIgnoreCase));
            if (spe == null) return $"'{from}' isn't in this model (nothing to rename; new parameters already get '{to}').";
            bool readOnly;
            if (spe.GuidValue == GuidFor(from, false)) readOnly = false;
            else if (spe.GuidValue == GuidFor(from, true)) readOnly = true;
            else return $"'{from}' doesn't come from the Perseus shared parameter file, so Perseus won't replace it.";
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                return $"'{from}' and '{to}' differ only in upper / lower case, which Revit treats as the same parameter.";
            if (all.Any(s => string.Equals(s.Name, to, StringComparison.OrdinalIgnoreCase)))
                return $"This model already has a parameter called '{to}'.";
            if (new FilteredElementCollector(doc).OfClass(typeof(ParameterElement)).Cast<ParameterElement>()
                    .Any(pe => !(pe is SharedParameterElement) && string.Equals(pe.Name, to, StringComparison.OrdinalIgnoreCase)))
                return $"This model already has a project parameter called '{to}'.";
            return Replace(doc, spe, to, readOnly, key, $"Perseus: Rename {from} to {to}", out copied, out failed);
        }

        // Replaces a bound instance parameter with the Perseus file's definition of newName (locked or not): values copied.
        // recordKey: naming key whose new name is recorded in the same undo step (null = none).
        private static string Replace(Document doc, SharedParameterElement spe, string newName, bool readOnly, string recordKey,
                                      string undoName, out int copied, out int failed)
        {
            copied = 0;
            failed = 0;
            string name = spe.Name;
            Guid oldGuid = spe.GuidValue, newGuid = GuidFor(newName, readOnly);
            InternalDefinition oldDef = spe.GetDefinition();
            if (!(doc.ParameterBindings.get_Item(oldDef) is InstanceBinding binding)) return $"'{name}' isn't bound as an instance parameter.";
            var cats = binding.Categories.Cast<Category>().ToList();
            bool varies = oldDef.VariesAcrossGroups;
#if REVIT2024_OR_GREATER
            var group = oldDef.GetGroupTypeId();
#else
            var group = oldDef.ParameterGroup;
#endif

            var values = new Dictionary<ElementId, string>();
            if (cats.Count > 0)
            {
                foreach (Autodesk.Revit.DB.Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType()
                             .WherePasses(new ElementMulticategoryFilter(cats.Select(c => c.Id).ToList())))
                {
                    string v = el.get_Parameter(oldGuid)?.AsString();
                    if (!string.IsNullOrEmpty(v)) values[el.Id] = v;
                }
            }

            if (doc.IsWorkshared)
            {
                var owners = new SortedSet<string>();
                int busy = 0, stale = 0;
                foreach (var id in values.Keys)
                {
                    if (WorksharingUtils.GetCheckoutStatus(doc, id, out string owner) == CheckoutStatus.OwnedByOtherUser)
                    {
                        busy++;
                        if (!string.IsNullOrEmpty(owner)) owners.Add(owner);
                        continue;
                    }
                    var st = WorksharingUtils.GetModelUpdatesStatus(doc, id);
                    if (st == ModelUpdatesStatus.UpdatedInCentral || st == ModelUpdatesStatus.DeletedInCentral) stale++;
                }
                if (busy > 0)
                    return $"{busy} element(s) with a '{name}' value are checked out by {string.Join(", ", owners.DefaultIfEmpty("another user"))}. " +
                           "Ask them to sync and relinquish, then try again.";
                if (stale > 0)
                    return $"{stale} element(s) with a '{name}' value changed in central since you last synced. Reload Latest, then try again.";
            }

            int ok = 0, bad = 0;
            string error = WithPerseusFile(doc, file =>
            {
                using (var tg = new TransactionGroup(doc, undoName))
                {
                    tg.Start();
                    using (var tx = new Transaction(doc, "Perseus: Remove old parameter"))
                    {
                        tx.Start();
                        doc.ParameterBindings.Remove(oldDef);
                        doc.Delete(spe.Id);
                        if (tx.Commit() != TransactionStatus.Committed) { tg.RollBack(); return "Revit refused to remove the old parameter."; }
                    }
                    using (var tx = new Transaction(doc, "Perseus: Add parameter"))
                    {
                        tx.Start();
                        CategorySet set = doc.Application.Create.NewCategorySet();
                        foreach (var c in cats) set.Insert(c);
                        Definition def = DefinitionFor(file, newName, readOnly);
                        if (!doc.ParameterBindings.Insert(def, doc.Application.Create.NewInstanceBinding(set), group))
                        { tx.RollBack(); tg.RollBack(); return "Revit refused to add the new parameter."; }
                        if (varies)
                        {
                            var added = SharedParameterElement.Lookup(doc, newGuid)?.GetDefinition();
                            added?.SetAllowVaryBetweenGroups(doc, true);
                        }
                        if (tx.Commit() != TransactionStatus.Committed) { tg.RollBack(); return "Revit refused to add the new parameter."; }
                    }
                    using (var tx = new Transaction(doc, "Perseus: Copy values"))
                    {
                        tx.Start();
                        foreach (var kv in values)
                        {
                            try
                            {
                                var p = doc.GetElement(kv.Key)?.get_Parameter(newGuid);
                                if (p != null && p.Set(kv.Value)) ok++; else bad++;
                            }
                            catch { bad++; }
                        }
                        if (recordKey != null)
                            ParameterNameRecords.Add(doc, new[] { new KeyValuePair<string, string>(recordKey, newName) }, Environment.UserName);
                        if (tx.Commit() != TransactionStatus.Committed) { tg.RollBack(); return "Revit refused to copy the values across."; }
                    }
                    tg.Assimilate();
                    return null;
                }
            });
            copied = ok;
            failed = bad;
            if (error == null)
                Log.Info($"[SharedParameterManager] {undoName}: {ok} value(s) copied, {bad} failed.");
            return error;
        }

        /// <summary>
        /// Maps each requested parameter name to the GUID of the shared parameter bound in this document.
        /// Names that are not bound as shared parameters are omitted.
        /// </summary>
        internal static Dictionary<string, Guid> ResolveGuids(Document doc, IEnumerable<string> names)
        {
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var result = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            // Shared parameters are identified by SharedParameterElement; the binding map's keys are not
            // reliably ExternalDefinition once bound to a project, so don't depend on that.
            // Several of one name (a family's own shared parameter + Perseus's): the project-bound one wins (that is the one
            // on every element of the rule's categories), then the model's own over Perseus's.
            var bound = BoundGuids(doc);
            foreach (var group in SharedOfName(doc, wanted))
            {
                var pick = group.Value
                    .OrderByDescending(s => bound.Contains(s.GuidValue))
                    .ThenBy(s => IsPerseusGuid(s.Name, s.GuidValue))
                    .First();
                result[group.Key] = pick.GuidValue;
            }
            return result;
        }

        /// <summary>True when the GUID is one Perseus made for this name (locked or not).</summary>
        internal static bool IsPerseusGuid(string name, Guid guid) => guid == GuidFor(name, false) || guid == GuidFor(name, true);

        // GUIDs of shared parameters bound at project level (Project Parameters).
        private static HashSet<Guid> BoundGuids(Document doc)
        {
            var result = new HashSet<Guid>();
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
                if (it.Key is InternalDefinition d && doc.GetElement(d.Id) is SharedParameterElement spe) result.Add(spe.GuidValue);
            return result;
        }

        // Shared parameters in the model by name (families' own ones included, bound or not).
        private static Dictionary<string, List<SharedParameterElement>> SharedOfName(Document doc, ICollection<string> names)
        {
            var result = new Dictionary<string, List<SharedParameterElement>>(StringComparer.OrdinalIgnoreCase);
            foreach (SharedParameterElement spe in new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)))
            {
                if (names != null && !names.Contains(spe.Name)) continue;
                if (!result.TryGetValue(spe.Name, out var l)) result[spe.Name] = l = new List<SharedParameterElement>();
                l.Add(spe);
            }
            return result;
        }

        private static bool IsText(SharedParameterElement spe)
        {
            try { return spe.GetDefinition().GetDataType() == SpecTypeId.String.Text; }
            catch { return false; }
        }

        /// <summary>A Perseus parameter bound beside the model's own shared parameter of the same name (made before Perseus
        /// reused existing shared parameters). Audit offers MergeDuplicate.</summary>
        internal class Duplicate
        {
            public string Name;
            public SharedParameterElement Perseus;
            public SharedParameterElement Own;
        }

        /// <summary>Rule / collection names where Perseus's parameter sits beside the model's own text shared parameter.</summary>
        internal static List<Duplicate> Duplicates(Document doc, IEnumerable<string> names)
        {
            var result = new List<Duplicate>();
            var bound = BoundGuids(doc);
            foreach (var g in SharedOfName(doc, new HashSet<string>(names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase)))
            {
                var perseus = g.Value.FirstOrDefault(s => IsPerseusGuid(s.Name, s.GuidValue) && bound.Contains(s.GuidValue));
                var own = g.Value.FirstOrDefault(s => !IsPerseusGuid(s.Name, s.GuidValue) && IsText(s));
                if (perseus != null && own != null) result.Add(new Duplicate { Name = g.Key, Perseus = perseus, Own = own });
            }
            return result;
        }

        // The Perseus file's definition carrying an existing shared parameter's GUID, so binding it binds THAT parameter.
        private const string AdoptedGroupName = "Perseus adopted";
        private static Definition AdoptedDefinition(DefinitionFile file, SharedParameterElement spe) =>
            AdoptedDefinition(file, spe.Name, spe.GuidValue, spe.GetDefinition().GetDataType());

        private static ExternalDefinition AdoptedDefinition(DefinitionFile file, string name, Guid guid, ForgeTypeId dataType)
        {
            DefinitionGroup group = file.Groups.get_Item(AdoptedGroupName) ?? file.Groups.Create(AdoptedGroupName);
            foreach (Definition d in group.Definitions)
                if (d is ExternalDefinition ed && ed.GUID == guid) return ed;
            foreach (DefinitionGroup other in file.Groups)
                foreach (Definition d in other.Definitions)
                    if (d is ExternalDefinition ed && ed.GUID == guid) return ed;
            if (group.Definitions.get_Item(name) != null)
                throw new InvalidOperationException($"The Perseus shared parameter file already holds another '{name}' in '{AdoptedGroupName}'.");
            return (ExternalDefinition)group.Definitions.Create(new ExternalDefinitionCreationOptions(name, dataType) { GUID = guid, Visible = true });
        }

        /// <summary>
        /// Moves a duplicated rule parameter onto the model's own shared parameter: Perseus's copy is unbound and removed, the
        /// model's own is bound to the same categories (added to its binding when it has one), Perseus's values copied across
        /// (the model's own value kept where Perseus had none). One undo step; refused (message, nothing changed) like
        /// SwitchLock when elements holding a value are checked out by someone else / out of date. Outside a transaction.
        /// </summary>
        internal static string MergeDuplicate(Document doc, Duplicate dup, out int copied, out int failed)
        {
            copied = failed = 0;
            InternalDefinition oldDef = dup.Perseus.GetDefinition();
            if (!(doc.ParameterBindings.get_Item(oldDef) is ElementBinding binding)) return $"Perseus's '{dup.Name}' isn't bound.";
            bool typeBinding = binding is TypeBinding;
            var cats = binding.Categories.Cast<Category>().ToList();
#if REVIT2024_OR_GREATER
            var group = oldDef.GetGroupTypeId();
#else
            var group = oldDef.ParameterGroup;
#endif
            Guid from = dup.Perseus.GuidValue, to = dup.Own.GuidValue;

            var values = new Dictionary<ElementId, string>();
            if (cats.Count > 0)
            {
                var col = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats.Select(c => c.Id).ToList()));
                foreach (Autodesk.Revit.DB.Element el in typeBinding ? col.WhereElementIsElementType() : col.WhereElementIsNotElementType())
                {
                    string v = el.get_Parameter(from)?.AsString();
                    if (!string.IsNullOrEmpty(v)) values[el.Id] = v;
                }
            }
            if (doc.IsWorkshared)
            {
                int busy = values.Keys.Count(id => WorksharingUtils.GetCheckoutStatus(doc, id) == CheckoutStatus.OwnedByOtherUser);
                if (busy > 0) return $"{busy} element(s) with a '{dup.Name}' value are checked out by another user. Ask them to sync and relinquish, then try again.";
                int stale = values.Keys.Count(id =>
                {
                    var st = WorksharingUtils.GetModelUpdatesStatus(doc, id);
                    return st == ModelUpdatesStatus.UpdatedInCentral || st == ModelUpdatesStatus.DeletedInCentral;
                });
                if (stale > 0) return $"{stale} element(s) with a '{dup.Name}' value changed in central since you last synced. Reload Latest, then try again.";
            }

            int ok = 0, bad = 0;
            string error = WithPerseusFile(doc, file =>
            {
                using (var tg = new TransactionGroup(doc, $"Perseus: Use the model's {dup.Name}"))
                {
                    tg.Start();
                    using (var tx = new Transaction(doc, "Perseus: Remove duplicate parameter"))
                    {
                        tx.Start();
                        doc.ParameterBindings.Remove(oldDef);
                        doc.Delete(dup.Perseus.Id);
                        if (tx.Commit() != TransactionStatus.Committed) { tg.RollBack(); return "Revit refused to remove Perseus's copy."; }
                    }
                    using (var tx = new Transaction(doc, "Perseus: Bind parameter"))
                    {
                        tx.Start();
                        var ownDef = dup.Own.GetDefinition();
                        var existing = doc.ParameterBindings.get_Item(ownDef) as ElementBinding;
                        CategorySet set = doc.Application.Create.NewCategorySet();
                        foreach (var c in cats) set.Insert(c);
                        if (existing != null) foreach (Category c in existing.Categories) set.Insert(c);
                        ElementBinding nb = typeBinding ? (ElementBinding)doc.Application.Create.NewTypeBinding(set) : doc.Application.Create.NewInstanceBinding(set);
                        bool done = existing != null ? doc.ParameterBindings.ReInsert(ownDef, nb) : doc.ParameterBindings.Insert(AdoptedDefinition(file, dup.Own), nb, group);
                        if (!done || tx.Commit() != TransactionStatus.Committed) { tg.RollBack(); return $"Revit refused to bind the model's '{dup.Name}'."; }
                    }
                    using (var tx = new Transaction(doc, "Perseus: Copy values"))
                    {
                        tx.Start();
                        foreach (var kv in values)
                        {
                            try
                            {
                                var p = doc.GetElement(kv.Key)?.get_Parameter(to);
                                if (p != null && !p.IsReadOnly && p.Set(kv.Value)) ok++; else bad++;
                            }
                            catch { bad++; }
                        }
                        if (tx.Commit() != TransactionStatus.Committed) { tg.RollBack(); return "Revit refused to copy the values across."; }
                    }
                    tg.Assimilate();
                    return null;
                }
            });
            copied = ok;
            failed = bad;
            if (error == null) Log.Info($"[SharedParameterManager] '{dup.Name}' now uses the model's own shared parameter {to}: {ok} value(s) copied, {bad} failed.");
            return error;
        }

        /// <summary>
        /// Makes sure Perseus_ID and every enabled rule parameter exists and is bound (instance) to its
        /// categories. Returns the number of parameters created or extended; throws on failure.
        /// Must be called outside an open transaction.
        /// </summary>
        internal static int Ensure(Document doc, IdRulesDto rules)
        {
            var requirements = new List<Requirement>
            {
                new Requirement
                {
                    Name = ParameterNames.For(doc, ParameterNames.PerseusId),
                    Key = ParameterNames.PerseusId,
                    Group = ParameterNames.Group(doc),
                    Categories = rules.PerseusId.ApplyToAll
                        ? null
                        : new HashSet<string>(rules.PerseusId.Categories, StringComparer.OrdinalIgnoreCase),
                },
            };
            foreach (var r in rules.Rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.ParameterName) &&
                                                      IdAssigner.IsUsable(r)))
            {
                requirements.Add(new Requirement
                {
                    Name = r.ParameterName.Trim(),
                    Group = r.ParameterGroup,
                    ReadOnly = r.ReadOnly,
                    Categories = r.ApplyToAll
                        ? null
                        : new HashSet<string>(r.Categories, StringComparer.OrdinalIgnoreCase),
                });
            }

            return EnsureRequirements(doc, requirements);
        }

        /// <summary>
        /// Link Sync's parameters on our mapped families (names from naming/ParameterNames): Perseus_LinkSource (link Â· consultant element id),
        /// Perseus_LinkStatus, Perseus_LinkDecision (accepted / rejected Â· who Â· when), Perseus_LinkComment (latest),
        /// Perseus_LinkAssignee; instance project parameters (shared, Perseus file) bound to these categories (added to
        /// existing bindings). Outside a transaction. Returns how many were created / extended.
        /// </summary>
        internal static int EnsureLinkSyncParameters(Document doc, IEnumerable<string> categoryNames)
        {
            var cats = new HashSet<string>(categoryNames.Where(c => !string.IsNullOrEmpty(c)), StringComparer.OrdinalIgnoreCase);
            if (cats.Count == 0) return 0;
            string group = ParameterNames.Group(doc);
            var reqs = ParameterNames.LinkSyncKeys
                .Select(k => new Requirement { Name = ParameterNames.For(doc, k), Key = k, Categories = cats, Group = group }).ToList();
            int n = EnsureRequirements(doc, reqs);
            if (group == "other")
                n += MoveToOther(doc, new[] { ParameterNames.For(doc, ParameterNames.LinkSource), ParameterNames.For(doc, ParameterNames.LinkStatus) });
            return n;
        }

        /// <summary>
        /// Puts Perseus parameters bound earlier under another group into "Other" (the Link Sync ones were first made under
        /// Identity Data). 2024+ only (group of a bound parameter by ForgeTypeId). Returns how many moved.
        /// </summary>
        private static int MoveToOther(Document doc, IEnumerable<string> names)
        {
#if REVIT2024_OR_GREATER
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var todo = new List<InternalDefinition>();
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
            {
                if (it.Key is InternalDefinition def && wanted.Contains(def.Name) && !string.IsNullOrEmpty(def.GetGroupTypeId()?.TypeId))
                    todo.Add(def);
            }
            if (todo.Count == 0) return 0;
            int moved = 0;
            using (var tx = new Transaction(doc, "Perseus: Parameters to Other"))
            {
                tx.Start();
                foreach (var def in todo)
                {
                    try { def.SetGroupTypeId(new ForgeTypeId()); moved++; }
                    catch (Exception ex) { Log.Info($"[SharedParameterManager] couldn't move '{def.Name}' to Other: {ex.Message}"); }
                }
                tx.Commit();
            }
            return moved;
#else
            return 0;
#endif
        }

        /// <summary>
        /// Creates / extends the given parameters (Perseus file, deterministic GUIDs; an existing parameter of the same name and
        /// binding kind is reused and only extended to missing categories). Used by reference collections
        /// (collections/CollectionStore). Outside a transaction; returns how many were created / extended.
        /// </summary>
        internal static int EnsureParameters(Document doc, List<Requirement> requirements) => EnsureRequirements(doc, requirements);

        private static int EnsureRequirements(Document doc, List<Requirement> requirements)
        {
            var bindable = new List<Category>();
            foreach (Category c in doc.Settings.Categories)
            {
                if (c.CategoryType == CategoryType.Model && c.AllowsBoundParameters)
                    bindable.Add(c);
            }

            var existing = new Dictionary<string, (Definition Def, ElementBinding Binding)>(StringComparer.OrdinalIgnoreCase);
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
            {
                if (!existing.ContainsKey(it.Key.Name))
                    existing[it.Key.Name] = (it.Key, it.Current as ElementBinding);
            }

            // Shared parameters the model already has but doesn't bind at project level (e.g. a family's own "Rendered
            // Message"): a requirement of that name binds THAT parameter (its GUID) instead of creating a Perseus twin, so
            // elements never carry two parameters of one name.
            var unboundShared = SharedOfName(doc, new HashSet<string>(requirements.Select(r => r.Name), StringComparer.OrdinalIgnoreCase));
            var adopt = new Dictionary<Requirement, SharedParameterElement>();

            // Work out what has to change before touching the shared parameter file or opening a transaction.
            var work = new List<(Requirement Req, List<Category> Target, Definition ExistingDef, ElementBinding ExistingBinding)>();
            foreach (var req in requirements)
            {
                if (req.Categories != null && req.Categories.Count == 0) continue; // e.g. Perseus_ID with no rules: off
                var target = bindable.Where(c => req.Categories == null || req.Categories.Contains(c.Name)).ToList();
                if (target.Count == 0)
                {
                    Log.Warn($"[SharedParameterManager] No bindable categories for '{req.Name}' â€” skipped.");
                    continue;
                }

                if (existing.TryGetValue(req.Name, out var found))
                {
                    if (req.TypeBinding ? !(found.Binding is TypeBinding) : !(found.Binding is InstanceBinding))
                    {
                        Log.Warn($"[SharedParameterManager] '{req.Name}' already exists as {(found.Binding is TypeBinding ? "a type" : "an instance")} parameter, " +
                                 $"wanted {(req.TypeBinding ? "type" : "instance")}: left unchanged.");
                        continue;
                    }
                    var bound = new HashSet<ElementId>(found.Binding.Categories.Cast<Category>().Select(c => c.Id));
                    var missing = target.Where(c => !bound.Contains(c.Id)).ToList();
                    if (missing.Count == 0) continue;
                    work.Add((req, found.Binding.Categories.Cast<Category>().Concat(missing).ToList(), found.Def, found.Binding));
                }
                else
                {
                    if (unboundShared.TryGetValue(req.Name, out var same))
                    {
                        var own = same.FirstOrDefault(s => !IsPerseusGuid(s.Name, s.GuidValue)) ?? same[0];
                        if (!IsText(own))
                        {
                            Log.Warn($"[SharedParameterManager] '{req.Name}' already exists in this model as a non-text shared parameter " +
                                     $"({own.GuidValue}); Perseus needs text, so nothing was added. Rename one of them.");
                            continue;
                        }
                        if (!IsPerseusGuid(own.Name, own.GuidValue))
                        {
                            adopt[req] = own;
                            Log.Info($"[SharedParameterManager] '{req.Name}': using the model's existing shared parameter {own.GuidValue} " +
                                     "(from a family or another shared parameter file) instead of creating Perseus's own.");
                        }
                    }
                    work.Add((req, target, null, null));
                }
            }

            if (work.Count == 0) return EnsureVaryByGroup(doc, requirements.Select(r => r.Name));

            var app = doc.Application;
            WithPerseusFile(doc, file =>
            {
                using (var tx = new Transaction(doc, "Perseus: Add Parameters"))
                {
                    tx.Start();
                    var created = new List<KeyValuePair<string, string>>();
                    foreach (var item in work)
                    {
                        CategorySet set = app.Create.NewCategorySet();
                        foreach (var c in item.Target) set.Insert(c);
                        ElementBinding binding = item.Req.TypeBinding
                            ? (ElementBinding)app.Create.NewTypeBinding(set)
                            : app.Create.NewInstanceBinding(set);

                        if (item.ExistingDef != null)
                        {
                            doc.ParameterBindings.ReInsert(item.ExistingDef, binding);
                            Log.Info($"[SharedParameterManager] Extended '{item.Req.Name}' to {item.Target.Count} categories.");
                            continue;
                        }

                        Definition def = adopt.TryGetValue(item.Req, out var ownSpe)
                            ? AdoptedDefinition(file, ownSpe)
                            : DefinitionFor(file, item.Req.Name, item.Req.ReadOnly);

                        // Group applies on creation only; Perseus_ID is automatic so it sits in "Other".
                        doc.ParameterBindings.Insert(def, binding, GroupFor(item.Req.Group));
                        Log.Info($"[SharedParameterManager] Created '{item.Req.Name}' bound to {item.Target.Count} categories.");
                        if (item.Req.Key != null)
                        {
                            var rec = new KeyValuePair<string, string>(item.Req.Key, item.Req.RecordName ?? item.Req.Name);
                            if (!created.Contains(rec)) created.Add(rec);
                        }
                    }
                    // Perseus's own parameters: remember the name they were created with (naming conventions can change).
                    ParameterNameRecords.Add(doc, created, Environment.UserName);
                    tx.Commit();
                }
                return 0;
            });

            return work.Count + EnsureVaryByGroup(doc, requirements.Select(r => r.Name));
        }

        /// <summary>
        /// Turns on "Values can vary by group instance" for the ID parameters. Without it, elements inside Revit
        /// groups must share one value across every instance of the group, so writing a unique ID to each member
        /// clashes. Also fixes parameters created before this was set. Returns how many were changed.
        /// </summary>
        private static int EnsureVaryByGroup(Document doc, IEnumerable<string> names)
        {
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var todo = new List<InternalDefinition>();
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
            {
                if (it.Key is InternalDefinition def && wanted.Contains(def.Name) && it.Current is InstanceBinding &&
                    !def.VariesAcrossGroups)
                    todo.Add(def);
            }
            if (todo.Count == 0) return 0;

            int changed = 0;
            using (var tx = new Transaction(doc, "Perseus: ID Parameters Vary By Group"))
            {
                tx.Start();
                foreach (var def in todo)
                {
                    try { def.SetAllowVaryBetweenGroups(doc, true); changed++; }
                    catch (Exception ex) { Log.Warn($"[SharedParameterManager] Could not set vary-by-group on '{def.Name}': {ex.Message}"); }
                }
                tx.Commit();
            }
            Log.Info($"[SharedParameterManager] Enabled 'values can vary by group instance' on {changed} parameter(s).");
            return changed;
        }

        internal static void EnsureFileExists()
        {
            string path = FilePath;
            if (File.Exists(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string header =
                "# This is a Revit shared parameter file.\r\n" +
                "# Do not edit manually.\r\n" +
                "*META\tVERSION\tMINVERSION\r\n" +
                "META\t2\t1\r\n" +
                "*GROUP\tID\tNAME\r\n" +
                "*PARAM\tGUID\tNAME\tDATATYPE\tDATACATEGORY\tGROUP\tVISIBLE\tDESCRIPTION\tUSERMODIFIABLE\tHIDEWHENNOVALUE\r\n";
            File.WriteAllText(path, header, new UnicodeEncoding(false, true));
        }
    }
}
