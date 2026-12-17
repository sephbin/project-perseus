using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using ProjectPerseus.logging;

namespace ProjectPerseus.sync
{
    /// <summary>
    /// The document version an upload must be stamped with (source_state, the next incremental sync's diff start).
    /// Revit gives a document a NEW VersionGUID at the first edit after an open / sync / reload and keeps it for every
    /// later edit until the next sync; GetChangedElements(thatGuid) then reports none of those edits. Stamping an upload
    /// made while the model has unsynced edits with the current GUID therefore hid every edit of that session from the
    /// next incremental sync: the 2026-12-17 TBY lost edits (a "Keynoting Settings" edit at 10:14, full upload at 10:15,
    /// signs edited until 10:33, incremental at 10:35 found nothing). Reproduced with the dev CLI; INCREMENTAL_SYNC_PLAN.md.
    /// So: with unsynced edits, stamp the last CLEAN version (seen at open / sync / reload, before any edit); the next diff
    /// then starts before those edits and re-sends them (harmless). Main thread only (Revit events).
    /// </summary>
    internal static class UploadVersion
    {
        private static readonly Dictionary<Document, Guid> _clean = new Dictionary<Document, Guid>();
        private static Guid _logged;

        internal static void Subscribe(UIControlledApplication app)
        {
            var c = app.ControlledApplication;
            c.DocumentOpened += OnOpened;
            c.DocumentSynchronizedWithCentral += OnSynced;
            c.DocumentReloadedLatest += OnReloaded;
            c.DocumentClosing += OnClosing;
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            var c = app.ControlledApplication;
            c.DocumentOpened -= OnOpened;
            c.DocumentSynchronizedWithCentral -= OnSynced;
            c.DocumentReloadedLatest -= OnReloaded;
            c.DocumentClosing -= OnClosing;
            _clean.Clear();
        }

        /// <summary>Version to stamp on an upload of this document now.</summary>
        internal static Guid For(Document doc)
        {
            var current = Current(doc);
            bool modified;
            try { modified = doc.IsModified; } catch { modified = false; }
            if (!modified) return current;
            if (_clean.TryGetValue(doc, out var clean) && clean != Guid.Empty)
            {
                if (clean != current && _logged != current)   // once per version (called per element)
                {
                    _logged = current;
                    Log.Info($"[UploadVersion] '{doc.Title}' has unsynced edits (version {current}): upload stamped with the " +
                             $"last synced version {clean} so the next incremental sync includes them.");
                }
                return clean;
            }
            if (_logged == current) return current;
            _logged = current;
            Log.Warn($"[UploadVersion] '{doc.Title}' has unsynced edits and no synced version is known this session: " +
                     $"stamping {current}; edits made before this upload may be missed by the next incremental sync.");
            return current;
        }

        private static Guid Current(Document doc)
        {
            try { return Document.GetDocumentVersion(doc)?.VersionGUID ?? Guid.Empty; }
            catch { return Guid.Empty; }
        }

        private static void Remember(Document doc)
        {
            try
            {
                if (doc == null || doc.IsFamilyDocument) return;
                var v = Current(doc);
                if (v != Guid.Empty) _clean[doc] = v;
            }
            catch (Exception ex)
            {
                Log.Info($"[UploadVersion] {ex.Message}");
            }
        }

        private static void OnOpened(object s, DocumentOpenedEventArgs e) => Remember(e.Document);
        private static void OnSynced(object s, DocumentSynchronizedWithCentralEventArgs e) => Remember(e.Document);
        private static void OnReloaded(object s, DocumentReloadedLatestEventArgs e) => Remember(e.Document);

        private static void OnClosing(object s, DocumentClosingEventArgs e)
        {
            if (e.Document != null) _clean.Remove(e.Document);
        }
    }
}
