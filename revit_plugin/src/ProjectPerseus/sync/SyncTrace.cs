using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using ProjectPerseus.logging;
using ProjectPerseus.revit;

namespace ProjectPerseus.sync
{
    /// <summary>
    /// Stage 0 of INCREMENTAL_SYNC_PLAN.md: file-log evidence for how document versions and change sets behave, to find
    /// why an incremental sync missed the user's own edits (2026-12-17, TBY). Logging only, nothing here changes what
    /// is uploaded.
    /// - Every save / Sync with Central / Reload Latest start and end: the document's VersionGUID + NumberOfSaves.
    /// - DocumentChanged inside a sync or reload: counts + transaction names (other features ignore these).
    /// - Between uploads: the element ids this session saw change, split into own (outside sync / reload) and incoming
    ///   (inside them). <see cref="CompareWithChangeSet"/> logs what Revit's change set left out of them, i.e. what the
    ///   planned session change journal (stage 2) would add.
    /// Ids only in DocumentChanged (no element reads). Main thread only (Revit events).
    /// </summary>
    internal static class SyncTrace
    {
        private class State
        {
            public string Window;                          // "sync", "reload" or null
            public readonly HashSet<long> Own = new HashSet<long>();
            public readonly HashSet<long> OwnDeleted = new HashSet<long>();
            public readonly HashSet<long> Incoming = new HashSet<long>();
            public readonly HashSet<long> IncomingDeleted = new HashSet<long>();
            public int OwnTransactions;
            public int WindowEvents, WindowAdded, WindowModified, WindowDeleted;
            public readonly HashSet<string> WindowNames = new HashSet<string>();
        }

        private static readonly Dictionary<Document, State> _docs = new Dictionary<Document, State>();

        internal static void Subscribe(UIControlledApplication app)
        {
            var c = app.ControlledApplication;
            c.DocumentSaving += OnSaving;
            c.DocumentSaved += OnSaved;
            c.DocumentSynchronizingWithCentral += OnSyncing;
            c.DocumentSynchronizedWithCentral += OnSynced;
            c.DocumentReloadingLatest += OnReloading;
            c.DocumentReloadedLatest += OnReloaded;
            c.DocumentChanged += OnChanged;
            c.DocumentClosing += OnClosing;
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            var c = app.ControlledApplication;
            c.DocumentSaving -= OnSaving;
            c.DocumentSaved -= OnSaved;
            c.DocumentSynchronizingWithCentral -= OnSyncing;
            c.DocumentSynchronizedWithCentral -= OnSynced;
            c.DocumentReloadingLatest -= OnReloading;
            c.DocumentReloadedLatest -= OnReloaded;
            c.DocumentChanged -= OnChanged;
            c.DocumentClosing -= OnClosing;
            _docs.Clear();
        }

        /// <summary>"v=&lt;VersionGUID&gt; saves=&lt;NumberOfSaves&gt;" of the document, or the reason it can't be read.</summary>
        internal static string Version(Document doc)
        {
            try
            {
                var v = Document.GetDocumentVersion(doc);
                return v == null ? "v=(none)" : $"v={v.VersionGUID} saves={v.NumberOfSaves}";
            }
            catch (Exception ex)
            {
                return $"v=(error: {ex.GetType().Name})";
            }
        }

        private static bool Tracked(Document doc) => doc != null && !doc.IsFamilyDocument && !doc.IsLinked;

        private static State For(Document doc)
        {
            if (!_docs.TryGetValue(doc, out var st)) _docs[doc] = st = new State();
            return st;
        }

        private static void Mark(Document doc, string what)
        {
            try
            {
                if (!Tracked(doc)) return;
                Log.Info($"[SyncTrace] {what} '{doc.Title}' {Version(doc)}");
            }
            catch (Exception ex)
            {
                Log.Info($"[SyncTrace] {what}: {ex.Message}");
            }
        }

        private static void Open(Document doc, string window, string what)
        {
            try
            {
                if (!Tracked(doc)) return;
                var st = For(doc);
                Mark(doc, $"{what} (session since last upload: own {st.Own.Count} changed / {st.OwnDeleted.Count} deleted " +
                          $"in {st.OwnTransactions} transaction(s), incoming {st.Incoming.Count} / {st.IncomingDeleted.Count})");
                st.Window = window;
                st.WindowEvents = st.WindowAdded = st.WindowModified = st.WindowDeleted = 0;
                st.WindowNames.Clear();
            }
            catch (Exception ex)
            {
                Log.Info($"[SyncTrace] {what}: {ex.Message}");
            }
        }

        private static void Close(Document doc, string what)
        {
            try
            {
                if (!Tracked(doc)) return;
                var st = For(doc);
                Mark(doc, $"{what} (DocumentChanged during it: {st.WindowEvents} event(s), +{st.WindowAdded} " +
                          $"~{st.WindowModified} -{st.WindowDeleted}; {string.Join(" | ", st.WindowNames.Take(8))})");
                st.Window = null;
            }
            catch (Exception ex)
            {
                Log.Info($"[SyncTrace] {what}: {ex.Message}");
            }
        }

        private static void OnSaving(object s, DocumentSavingEventArgs e) => Mark(e.Document, "save start");
        private static void OnSaved(object s, DocumentSavedEventArgs e) => Mark(e.Document, "save end");
        private static void OnSyncing(object s, DocumentSynchronizingWithCentralEventArgs e) => Open(e.Document, "sync", "sync start");
        private static void OnSynced(object s, DocumentSynchronizedWithCentralEventArgs e) => Close(e.Document, "sync end");
        private static void OnReloading(object s, DocumentReloadingLatestEventArgs e) => Open(e.Document, "reload", "reload start");
        private static void OnReloaded(object s, DocumentReloadedLatestEventArgs e) => Close(e.Document, "reload end");

        private static void OnClosing(object s, DocumentClosingEventArgs e)
        {
            if (e.Document != null) _docs.Remove(e.Document);
        }

        private static void OnChanged(object s, DocumentChangedEventArgs e)
        {
            try
            {
                var doc = e.GetDocument();
                if (!Tracked(doc)) return;
                var st = For(doc);
                var added = e.GetAddedElementIds();
                var modified = e.GetModifiedElementIds();
                var deleted = e.GetDeletedElementIds();
                if (st.Window != null)
                {
                    st.WindowEvents++;
                    st.WindowAdded += added.Count;
                    st.WindowModified += modified.Count;
                    st.WindowDeleted += deleted.Count;
                    foreach (var n in e.GetTransactionNames()) st.WindowNames.Add($"{n} ({e.Operation})");
                    foreach (var id in added) st.Incoming.Add(id.GetIdValue());
                    foreach (var id in modified) st.Incoming.Add(id.GetIdValue());
                    foreach (var id in deleted) st.IncomingDeleted.Add(id.GetIdValue());
                    return;
                }
                st.OwnTransactions++;
                foreach (var id in added) st.Own.Add(id.GetIdValue());
                foreach (var id in modified) st.Own.Add(id.GetIdValue());
                foreach (var id in deleted) st.OwnDeleted.Add(id.GetIdValue());
            }
            catch (Exception ex)
            {
                Log.Info($"[SyncTrace] DocumentChanged: {ex.Message}");
            }
        }

        /// <summary>Logs Revit's change set against what this session saw change since the last upload.</summary>
        internal static void CompareWithChangeSet(Document doc, ElementChangeSet changes)
        {
            try
            {
                var changed = new HashSet<long>(changes.CreatedElements.Concat(changes.ModifiedElements).Select(x => x.Id.Value));
                var deleted = new HashSet<long>(changes.DeletedElementIds);
                Log.Info($"[SyncTrace] incremental change set '{doc.Title}': from {changes.FromVersionGuid} to " +
                         $"{changes.ToVersionGuid} (now {Version(doc)}): created {changes.CreatedElements.Count}, " +
                         $"modified {changes.ModifiedElements.Count}, deleted {changes.DeletedElementIds.Count}");
                if (!_docs.TryGetValue(doc, out var st))
                {
                    Log.Info("[SyncTrace] no session record for this document (Revit opened since the last upload?)");
                    return;
                }
                Report("own changed", st.Own, changed, doc);
                Report("own deleted", st.OwnDeleted, deleted, doc);
                Report("incoming changed", st.Incoming, changed, doc);
                Report("incoming deleted", st.IncomingDeleted, deleted, doc);
            }
            catch (Exception ex)
            {
                Log.Info($"[SyncTrace] compare failed: {ex.Message}");
            }
        }

        private static void Report(string what, HashSet<long> seen, HashSet<long> inSet, Document doc)
        {
            if (seen.Count == 0) return;
            var missing = seen.Where(id => !inSet.Contains(id)).ToList();
            if (missing.Count == 0)
            {
                Log.Info($"[SyncTrace]   {what}: {seen.Count}, all in Revit's change set");
                return;
            }
            // Name a few so they can be looked up (deleted ones no longer exist).
            var sample = missing.Take(12).Select(id =>
            {
                try
                {
                    var el = doc.GetElement(RevitExtensions.CreateId(id));
                    return el == null ? $"{id}" : $"{id} {el.Category?.Name}";
                }
                catch { return $"{id}"; }
            });
            Log.Warn($"[SyncTrace]   {what}: {seen.Count}, {missing.Count} NOT in Revit's change set, e.g. {string.Join(", ", sample)}");
        }

        /// <summary>An upload (incremental or full) completed: start a new session record for the document.</summary>
        internal static void MarkUploaded(Document doc, string kind)
        {
            try
            {
                if (!Tracked(doc)) return;
                var st = For(doc);
                Log.Info($"[SyncTrace] {kind} upload done '{doc.Title}' {Version(doc)}; session record cleared " +
                         $"(own {st.Own.Count}/{st.OwnDeleted.Count}, incoming {st.Incoming.Count}/{st.IncomingDeleted.Count})");
                st.Own.Clear();
                st.OwnDeleted.Clear();
                st.Incoming.Clear();
                st.IncomingDeleted.Clear();
                st.OwnTransactions = 0;
            }
            catch (Exception ex)
            {
                Log.Info($"[SyncTrace] MarkUploaded: {ex.Message}");
            }
        }
    }
}
