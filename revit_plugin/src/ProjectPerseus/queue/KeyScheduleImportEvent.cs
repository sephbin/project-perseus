using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ProjectPerseus.logging;
using ProjectPerseus.sync;
using ProjectPerseus.ui;

namespace ProjectPerseus.queue
{
    // Raised by SyncOrchestrator when a model imports key schedules on sync and the Excel file changed. The import
    // writes the model (new / changed key rows), which must not happen inside DocumentSynchronizingWithCentral: it
    // used to run there and a first import of 581 rows held the user's sync for 8 minutes with Revit frozen
    // (2026-12-15). So the sync was cancelled; here, outside the sync event, the import runs, then the sync is
    // restarted with the user's own options. IsResyncAfterKeyImport skips the key schedule check on that one pass.
    public class KeyScheduleImportEvent : IExternalEventHandler
    {
        private static readonly object _lock = new object();
        private static Document _doc;

        /// <summary>The model whose sync was cancelled for the import (set before raising the event).</summary>
        internal static void Queue(Document doc)
        {
            lock (_lock) _doc = doc;
        }

        public void Execute(UIApplication app)
        {
            Document doc;
            lock (_lock) { doc = _doc; _doc = null; }
            if (doc == null || !doc.IsValidObject) return;

            try
            {
                SyncStatusToast.Show("Importing key schedules from Excel before your sync...");
                KeyScheduleAutoImporter.RunSyncImport(doc);

                Log.Info("Triggering re-sync after the pre-sync key schedule import.");
                SyncStatusToast.Show("Key schedules imported. Restarting your sync now...");
                DeferredSyncEvent.Schedule(new DeferredSyncEvent.Request
                {
                    Doc = doc,
                    What = "key schedule import",
                    Options = () => SyncOrchestrator.LastUserSyncOptions.Build(),
                    Before = () => SyncOrchestrator.IsResyncAfterKeyImport = true,
                    Failed = ReportFailure,
                });
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        private static void ReportFailure(Exception ex)
        {
            SyncOrchestrator.IsResyncAfterKeyImport = false;
            Log.Error($"Pre-sync key schedule import / re-sync failed: {ex.Message}");
            SyncStatusToast.Hide();
            TaskDialog.Show("Perseus - Sync", "Perseus paused your sync to import key schedules but could not restart it:\n" +
                            ex.Message + "\n\nPlease press Sync with Central again.");
        }

        public string GetName() => "Perseus Pre-Sync Key Schedule Import";
    }
}
