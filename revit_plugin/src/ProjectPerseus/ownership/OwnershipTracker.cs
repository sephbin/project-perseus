using System;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using ProjectPerseus.logging;
using ProjectPerseus.queue;
using ProjectPerseus.revit;
using ProjectPerseus.ui;

namespace ProjectPerseus.ownership
{
    /// <summary>
    /// Keeps the status-bar ownership badge current for the active document. Edits, syncs, document switches and
    /// relinquishing mark the count dirty; the recount happens on Idling, debounced, and the minimum gap between
    /// recounts grows with how long a recount takes so big models stay responsive. A slow periodic recount also
    /// catches changes no event reports (e.g. Revit's own Relinquish All Mine).
    /// The badge recount is time-sliced (OwnershipScanner.MineCounter, IdleBudgetMs per Idling tick, like
    /// ids/IdIndexMaintainer): a part-finished pass is abandoned when the model changes (dirty, DocumentSettle.Epoch,
    /// another document active) and the badge only takes a completed count. Switching documents respects the minimum
    /// gap too (the old count shows for a moment). With the ownership panel open the full Scan() runs in one go.
    /// </summary>
    internal static class OwnershipTracker
    {
        private static readonly TimeSpan Periodic = TimeSpan.FromSeconds(60);
        // While the ownership panel is open it should follow changes closely, so the periodic rescan is quicker.
        private static readonly TimeSpan PeriodicWithPanel = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MinGapFloor = TimeSpan.FromSeconds(10);
        private const int IdleBudgetMs = 40; // per Idling tick, so Revit stays responsive
        private static readonly TimeSpan MinGapCeiling = TimeSpan.FromSeconds(60);

        private static volatile bool _dirty = true;
        private static DateTime _lastScan = DateTime.MinValue;
        private static TimeSpan _minGap = MinGapFloor;
        private static string _lastDocKey;
        private static bool _refreshFormAfterSync;
        private static OwnershipScanner.MineCounter _pass; // badge recount in progress (sliced)

        internal static void Subscribe(UIControlledApplication app)
        {
            OwnershipUiEvent.Create();
            StatusBadgeController.OnOwnershipClick = () => OwnershipUiEvent.Run(OwnershipForm.Open);
            StatusBadgeController.OnViolationsClick = () => OwnershipUiEvent.Run(ViolationListForm.Open);

            app.Idling += OnIdling;
            app.ViewActivated += OnViewActivated;
            app.ControlledApplication.DocumentChanged += OnDocumentChanged;
            app.ControlledApplication.DocumentSynchronizedWithCentral += OnSynced;
            app.ControlledApplication.DocumentClosed += OnDocumentClosed;
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            app.Idling -= OnIdling;
            app.ViewActivated -= OnViewActivated;
            app.ControlledApplication.DocumentChanged -= OnDocumentChanged;
            app.ControlledApplication.DocumentSynchronizedWithCentral -= OnSynced;
            app.ControlledApplication.DocumentClosed -= OnDocumentClosed;
            StatusBadgeController.Shutdown();
        }

        internal static void MarkDirty() => _dirty = true;

        private static void OnViewActivated(object sender, ViewActivatedEventArgs e) => _dirty = true;
        private static void OnDocumentChanged(object sender, DocumentChangedEventArgs e) => _dirty = true;
        private static void OnDocumentClosed(object sender, DocumentClosedEventArgs e) { _dirty = true; _pass = null; }

        private static void OnSynced(object sender, DocumentSynchronizedWithCentralEventArgs e)
        {
            _dirty = true;
            _lastScan = DateTime.MinValue; // show the post-sync count straight away
            _refreshFormAfterSync = true;
        }

        private static void OnIdling(object sender, IdlingEventArgs e)
        {
            if (!(sender is UIApplication app)) return;
            try
            {
                StatusBadgeController.Initialize(app.MainWindowHandle);

                Document doc = app.ActiveUIDocument?.Document;
                // Both badges hide with no model (or a family) active; the violation badge also checks the
                // counts it holds are for this model.
                StatusBadgeController.SetActiveDocument(doc == null || doc.IsFamilyDocument ? null : StatusBadgeController.DocKey(doc));
                if (doc == null || !doc.IsWorkshared || doc.IsFamilyDocument)
                {
                    StatusBadgeController.HideOwnership();
                    _lastDocKey = null;
                    return;
                }

                if (!DocumentSettle.IsSettled(doc)) return; // no ownership scan during / just after save, sync, reload

                string key = StatusBadgeController.DocKey(doc);
                bool panel = OwnershipForm.IsOpen;

                // A sliced pass in progress: abandon it if the model changed under it (or the panel took over).
                if (_pass != null && (_dirty || panel || !_pass.Doc.IsValidObject || !_pass.Doc.Equals(doc)
                                      || _pass.Epoch != DocumentSettle.Epoch(doc)))
                    _pass = null;

                if (_pass == null)
                {
                    DateTime now = DateTime.UtcNow;
                    bool switched = key != _lastDocKey;
                    bool due = _dirty || switched || _refreshFormAfterSync || now - _lastScan >= (panel ? PeriodicWithPanel : Periodic);
                    // Switching document no longer skips the gap: with two big models open every alt-tab was a full scan.
                    if (!due || now - _lastScan < _minGap) return;

                    if (panel)
                    {
                        // With the panel open, one full scan feeds both the badge and the panel, so the panel changes
                        // whenever the numbers do (expected cost while the panel is open).
                        var clock = Stopwatch.StartNew();
                        var snap = OwnershipScanner.Scan(doc);
                        int count = snap.Elements.Count(x => OwnershipScanner.SameUser(x.Owner, snap.CurrentUser));
                        int worksets = snap.Worksets.Count(x => OwnershipScanner.SameUser(x.Owner, snap.CurrentUser));
                        OwnershipForm.Push(snap);
                        Finish(key, clock.ElapsedMilliseconds, count, worksets, doc.Title);
                        return;
                    }

                    _dirty = false; // changes from here on abandon this pass
                    _pass = OwnershipScanner.StartCountMine(doc);
                }

                var slice = Stopwatch.StartNew();
                if (!_pass.Step(slice, IdleBudgetMs))
                {
                    e.SetRaiseWithoutDelay(); // more to do: come back on the next idle tick
                    return;
                }
                var done = _pass;
                _pass = null;
                Finish(key, done.WorkMs, done.Count, done.Worksets, doc.Title);
            }
            catch (Exception ex)
            {
                _dirty = false;
                _pass = null;
                _lastScan = DateTime.UtcNow;
                Log.Warn($"[Ownership] badge update failed: {ex.Message}");
            }
        }

        // A completed recount: badge updated, gap to the next one from how long this one took (work time only).
        private static void Finish(string key, long ms, int count, int worksets, string title)
        {
            _dirty = false;
            _refreshFormAfterSync = false;
            _lastScan = DateTime.UtcNow;
            _lastDocKey = key;
            // A recount that takes 2 s of work waits at least 20 s before the next one.
            _minGap = TimeSpan.FromMilliseconds(Math.Min(MinGapCeiling.TotalMilliseconds,
                                                         Math.Max(MinGapFloor.TotalMilliseconds, ms * 10)));
            if (ms > 500) Log.Info($"[Ownership] badge recount took {ms} ms of idle-time work; next recount no sooner than {_minGap.TotalSeconds:0} s");
            StatusBadgeController.ShowOwnership(count, worksets, title);
        }
    }
}
