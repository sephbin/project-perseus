using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ProjectPerseus.logging;
using ProjectPerseus.queue;
using ProjectPerseus.revit;
using ProjectPerseus.ui;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Separator = System.Windows.Controls.Separator;
using Element = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Makes the relationship arrows in the active view clickable (Relationship Viewer and relationship sets, panel open or
    /// not): ui/BadgeHitOverlay targets over each arrow's midpoint disc (federator/ChangeHighlightServer records them with
    /// keys "g|type|from|to"). Click = select the 'from' element in Revit (Ctrl = add); right-click = a menu: for a door's /
    /// window's To room and From room arrows "Flip To/From room" (FamilyInstance.FlipFromToRoom on every chosen door, one
    /// undo step), then select either end or both, zoom, open the Relationship Viewer. Positioned from a 150 ms API-context
    /// tick while both eyes are open and arrows exist. Started at the first idle (graph/RelationshipSetEngine).
    /// </summary>
    internal static class GraphBadges
    {
        private const string Prefix = "g|";
        private static BadgeHitOverlay _overlay;
        private static DispatcherTimer _timer;
        private static bool _busy, _logged;
        private static string _viewSig;
        private static readonly HashSet<string> _chosen = new HashSet<string>();   // keys picked with click / Ctrl+click

        internal static void EnsureStarted(IntPtr revitMain)
        {
            if (_overlay != null || revitMain == IntPtr.Zero) return;
            try
            {
                _overlay = new BadgeHitOverlay(revitMain, OnClicked, Tip, Menu) { Title = "Perseus relationship arrows" };
                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                _timer.Tick += (s, e) => { try { Tick(); } catch (Exception ex) { Log.Info($"[GraphBadges] tick: {ex.Message}"); } };
                _timer.Start();
            }
            catch (Exception ex) { Log.Warn($"[GraphBadges] not started: {ex.Message}"); _overlay = null; }
        }

        private static void Tick()
        {
            if (_overlay == null || _busy) return;
            bool on = config.OverlayVisibility.Visible && config.OverlayVisibility.RelationshipsVisible &&
                      federator.ChangeHighlightServer.Instance.HasLinks && BadgeHitOverlay.RevitIsForeground();
            if (!on) { _overlay.HideTargets(); _viewSig = null; return; }
            _busy = true;
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var doc = app.ActiveUIDocument?.Document;
                    if (_overlay == null || doc == null) return;
                    if (!BadgeHitOverlay.Targets(app, doc, GraphWindow.Instance, k => k.StartsWith(Prefix, StringComparison.Ordinal), ref _viewSig,
                                                 out var rect, out var targets, out var sig, out var info))
                    { _overlay.HideTargets(); return; }
                    if (!_logged) { _logged = true; Log.Info($"[GraphBadges] arrow targets: {info}"); }
                    _overlay.Place(rect[0], rect[1], rect[2], rect[3], targets, sig);
                }
                catch (Exception ex) { Log.Info($"[GraphBadges] place: {ex.Message}"); }
                finally { _busy = false; }
            });
        }

        /// <summary>"g|type|from|to" -> parts; false when it isn't an arrow key.</summary>
        internal static bool Parse(string key, out string type, out long from, out long to)
        {
            type = null; from = to = 0;
            if (key == null || !key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            var parts = key.Substring(Prefix.Length).Split('|');
            return parts.Length == 3 && long.TryParse(parts[1], out from) && long.TryParse(parts[2], out to) && (type = parts[0]) != null;
        }

        private static bool IsRoomFlip(string type) => type == DerivedEdgeTypes.ToRoom || type == DerivedEdgeTypes.FromRoom;

        private static GraphEdgeTypeLabel LabelOf(string type)
        {
            var t = EdgeTypeCatalog.For(RelationshipSetStore.ActiveSource).Get(type);
            return new GraphEdgeTypeLabel { Label = t?.Label ?? type, Inverse = t?.InverseLabel ?? "" };
        }

        private struct GraphEdgeTypeLabel { internal string Label, Inverse; }

        private static void OnClicked(string key, bool add)
        {
            if (!Parse(key, out _, out long from, out _)) return;
            if (!add) _chosen.Clear();
            if (add && _chosen.Contains(key)) _chosen.Remove(key); else _chosen.Add(key);
            var ids = _chosen.Select(k => Parse(k, out _, out long f, out _) ? f : 0).Where(f => f != 0).Distinct().ToList();
            Select(ids);
        }

        private static string Tip(string key)
        {
            if (!Parse(key, out string type, out _, out _)) return null;
            var l = LabelOf(type);
            return $"{l.Label}" + (string.IsNullOrEmpty(l.Inverse) ? "" : $" ({l.Inverse} from the other end)") +
                   "\nClick: select the element it starts from · Ctrl+click: add · right-click: actions" +
                   (IsRoomFlip(type) ? " (flip the door's To / From room)" : "");
        }

        private static ContextMenu Menu(string key)
        {
            if (!Parse(key, out string type, out long from, out long to)) return null;
            if (!_chosen.Contains(key)) OnClicked(key, false);
            // The doors to flip: every chosen To / From room arrow's door (each door once).
            var doors = _chosen.Where(k => Parse(k, out string t, out _, out _) && IsRoomFlip(t))
                               .Select(k => Parse(k, out _, out long f, out _) ? f : 0).Where(f => f != 0).Distinct().ToList();
            var cm = new ContextMenu();
            MenuItem Item(string header, string tip, Action act, bool enabled = true)
            {
                var mi = new MenuItem { Header = header, ToolTip = tip, IsEnabled = enabled };
                mi.Click += (s, e) => act();
                cm.Items.Add(mi);
                return mi;
            }
            if (IsRoomFlip(type))
            {
                Item(doors.Count > 1 ? $"Flip To/From room of {doors.Count} doors" : "Flip To/From room",
                     "Swap which room is the door's To room and which its From room (Revit's own flip; one undo step)", () => Flip(doors));
                cm.Items.Add(new Separator());
            }
            var l = LabelOf(type);
            Item("Select the element it starts from", null, () => Select(new List<long> { from }));
            Item("Select the element it points at", l.Label, () => Select(new List<long> { to }), to != 0);
            Item("Select both", null, () => Select(new List<long> { from, to }.Where(x => x != 0).ToList()));
            Item("Zoom to both", null, () => Zoom(new List<long> { from, to }.Where(x => x != 0).ToList()));
            cm.Items.Add(new Separator());
            Item("Show in the Relationship Viewer", "Opens the panel on the element it starts from", () =>
            {
                Select(new List<long> { from });
                OwnershipUiEvent.Run(app => { try { GraphWindow.Open(app); } catch (Exception ex) { Log.Info($"[GraphBadges] open viewer: {ex.Message}"); } });
            });
            return cm;
        }

        private static void Select(List<long> ids)
        {
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    var doc = uidoc?.Document;
                    if (doc == null) return;
                    uidoc.Selection.SetElementIds(ids.Select(RevitExtensions.CreateId).Where(id => doc.GetElement(id) != null).ToList());
                }
                catch (Exception ex) { Log.Info($"[GraphBadges] select: {ex.Message}"); }
            });
        }

        private static void Zoom(List<long> ids)
        {
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    var doc = uidoc?.Document;
                    var existing = ids.Select(RevitExtensions.CreateId).Where(id => doc?.GetElement(id) != null).ToList();
                    if (existing.Count > 0) uidoc.ShowElements(existing);
                }
                catch (Exception ex) { Log.Info($"[GraphBadges] zoom: {ex.Message}"); }
            });
        }

        /// <summary>Flips the To / From rooms of doors / windows (one transaction); doors checked out by others are skipped.</summary>
        internal static void Flip(List<long> doorIds)
        {
            if (doorIds == null || doorIds.Count == 0) return;
            OwnershipUiEvent.Run(app =>
            {
                var doc = app.ActiveUIDocument?.Document;
                if (doc == null) return;
                if (doc.IsReadOnly) { TaskDialog.Show("Perseus", "This model is read-only."); return; }
                var skipped = new List<string>();
                int flipped = 0;
                try
                {
                    using (var tx = new Transaction(doc, "Perseus: Flip To/From room"))
                    {
                        tx.Start();
                        foreach (var id in doorIds)
                        {
                            var fi = doc.GetElement(RevitExtensions.CreateId(id)) as FamilyInstance;
                            if (fi == null) continue;
                            if (doc.IsWorkshared && WorksharingUtils.GetCheckoutStatus(doc, fi.Id, out string owner) == CheckoutStatus.OwnedByOtherUser)
                            { skipped.Add($"{GraphCollector.Describe(fi)} (checked out by {owner})"); continue; }
                            fi.FlipFromToRoom();
                            flipped++;
                        }
                        if (flipped > 0) tx.Commit(); else tx.RollBack();
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[GraphBadges] flip failed: {ex.Message}");
                    TaskDialog.Show("Perseus", "Couldn't flip the rooms: " + ex.Message);
                    return;
                }
                Log.Info($"[GraphBadges] flipped To/From room of {flipped} door(s)" + (skipped.Count > 0 ? $"; skipped {skipped.Count}" : ""));
                if (skipped.Count > 0)
                    TaskDialog.Show("Perseus", $"{flipped} flipped. Not flipped:\n" + string.Join("\n", skipped.Take(10)));
            });
        }
    }
}
