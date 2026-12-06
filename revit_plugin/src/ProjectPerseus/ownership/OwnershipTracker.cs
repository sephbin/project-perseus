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
    /// Keeps the status-bar ownership badge current for the active document. Event-driven only: edits, syncs,
    /// document switches and Perseus's own relinquish mark the count dirty and it is recounted once on Idling (which
    /// Revit raises after each user action, not while nobody is doing anything). No periodic recount (removed
    /// 2026-12-06): it was the main idle-time cost on big models. Edits respect a minimum gap that grows with how long
    /// a recount takes. Not seen: Revit's own Relinquish All Mine (no event), corrected by the next edit / sync /
    /// document switch.
    /// The badge recount is time-sliced (OwnershipScanner.MineCounter, IdleBudgetMs per Idling tick, like
    /// ids/IdIndexMaintainer): a part-finished pass is abandoned when the model changes (dirty, DocumentSettle.Epoch,
    /// another document active) and the badge only takes a completed count. A document switch recounts once after 1 s
    /// on the new model (no min gap); meanwhile the badge shows that model's last count, or hides, never another
    /// model's. With the ownership panel open the full Scan() runs in one go.
    /// </summary>
    internal static class OwnershipTracker
    {
        private static readonly TimeSpan MinGapFloor = TimeSpan.FromSeconds(10);
        private const int IdleBudgetMs = 40; // per Idling tick, so Revit stays responsive
        private static readonly TimeSpan MinGapCeiling = TimeSpan.FromSeconds(60);

        private static volatile bool _dirty = true;
        private static DateTime _lastScan = DateTime.MinValue;
        private static TimeSpan _minGap = MinGapFloor;
        private static string _lastDocKey;
        private static bool _refreshFormAfterSync;
        private static OwnershipScanner.MineCounter _pass; // badge recount in progress (sliced)

        // Document switches: one recount once the user has stayed on the model this long (no min gap; the count is
        // sliced, only taking the id list is one hit, so rapid alt-tabbing shouldn't pay it on every switch).
        private static readonly TimeSpan SwitchSettle = TimeSpan.FromSeconds(1);
        private static string _activeKey;
        private static DateTime _activeSince;
        // Last completed count per document, shown at once on a switch back (else the badge hides until counted).
        private static readonly System.Collections.Generic.Dictionary<string, (int Count, int Worksets, string Title)> _lastCounts =
            new System.Collections.Generic.Dictionary<string, (int, int, string)>();

        internal static void Subscribe(UIControlledApplication app)
        {
            OwnershipUiEvent.Create();
            StatusBadgeController.OnOwnershipClick = () => OwnershipUiEvent.Run(OwnershipForm.Open);
            StatusBadgeController.OnViolationsClick = () => OwnershipUiEvent.Run(ViolationListForm.Open);

            app.Idling += OnIdling;
            app.ControlledApplication.DocumentChanged += OnDocumentChanged;
            app.ControlledApplication.DocumentSynchronizedWithCentral += OnSynced;
            app.ControlledApplication.DocumentClosed += OnDocumentClosed;
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            app.Idling -= OnIdling;
            app.ControlledApplication.DocumentChanged -= OnDocumentChanged;
            app.ControlledApplication.DocumentSynchronizedWithCentral -= OnSynced;
            app.ControlledApplication.DocumentClosed -= OnDocumentClosed;
            StatusBadgeController.Shutdown();
        }

        internal static void MarkDirty() => _dirty = true;

        private static void OnDocumentChanged(object sender, DocumentChangedEventArgs e) => _dirty = true;
        private static void OnDocumentClosed(object sender, DocumentClosedEventArgs e) { _dirty = true; _pass = null; _lastCounts.Clear(); }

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
                    _activeKey = null;
                    return;
                }

                string key = StatusBadgeController.DocKey(doc);
                if (key != _activeKey)
                {
                    // Never show another model's count: this model's last one if known, else nothing until counted.
                    _activeKey = key;
                    _activeSince = DateTime.UtcNow;
                    if (_lastCounts.TryGetValue(key, out var last)) StatusBadgeController.ShowOwnership(last.Count, last.Worksets, last.Title);
                    else StatusBadgeController.HideOwnership();
                }

                if (!DocumentSettle.IsSettled(doc)) return; // no ownership scan during / just after save, sync, reload

                bool panel = OwnershipForm.IsOpen;

                // A sliced pass in progress: abandon it if the model changed under it (or the panel took over).
                if (_pass != null && (_dirty || panel || !_pass.Doc.IsValidObject || !_pass.Doc.Equals(doc)
                                      || _pass.Epoch != DocumentSettle.Epoch(doc)))
                    _pass = null;

                if (_pass == null)
                {
                    DateTime now = DateTime.UtcNow;
                    bool switched = key != _lastDocKey;
                    bool due = _dirty || switched || _refreshFormAfterSync;
                    if (!due) return;
                    // A switch recounts once, after SwitchSettle on the new model, ignoring the gap (sliced, so cheap per
                    // tick; switching away abandons it). Everything else respects the gap.
                    if (switched ? now - _activeSince < SwitchSettle : now - _lastScan < _minGap) return;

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
            _lastCounts[key] = (count, worksets, title);
            // A recount that takes 2 s of work waits at least 20 s before the next one.
            _minGap = TimeSpan.FromMilliseconds(Math.Min(MinGapCeiling.TotalMilliseconds,
                                                         Math.Max(MinGapFloor.TotalMilliseconds, ms * 10)));
            if (ms > 500) Log.Info($"[Ownership] badge recount took {ms} ms of idle-time work; next recount no sooner than {_minGap.TotalSeconds:0} s");
            StatusBadgeController.ShowOwnership(count, worksets, title);
        }
    }
}
