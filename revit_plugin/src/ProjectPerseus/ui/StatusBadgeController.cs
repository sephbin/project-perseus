using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using ProjectPerseus.logging;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// Owns the status-bar badges and keeps them sitting in Revit's status bar, just left of the status bar's own
    /// controls on the right (worksets, design options, selection filter...):
    ///     [ eye ] [ ⚠ 12 ] [ 345 ]   | worksets | design options | ...
    ///    markers  violations  ownership
    /// Revit gives add-ins no way to add to the status bar, so each badge is a separate owned window placed over it
    /// and re-placed every 500 ms (cheap: only moves when something moved). Runs on the Revit main thread, which means
    /// the timer also fires inside Windows' modal move / size loop while the user drags Revit: while the Revit frame
    /// is moving nothing is touched (the badges catch up one tick after it stops), and the status bar's geometry is
    /// cached so the child-window walk only reruns when the bar itself changed.
    /// The ownership badge is fed by OwnershipTracker; the violation badge by ViolationHighlightController.Update.
    /// Badge state is kept here even before Initialize, so updates that arrive early still show.
    /// </summary>
    internal static class StatusBadgeController
    {
        private const int Gap = 6; // px between the two badges

        private static readonly Color OwnershipFill  = Color.FromRgb(0x00, 0xA0, 0xE0); // PerseusCyan
        private static readonly Color OwnershipHover = Color.FromRgb(0x00, 0x86, 0xBD);

        // _markers = the main "Perseus overlays" eye; _markerSets = the parameter markers eye; _graph = the relationships eye.
        private static StatusBadge _ownership, _violations, _markers, _markerSets, _graph;

        // Parameter markers on / off (config/OverlayVisibility.MarkersVisible): magenta ring when shown, grey when hidden.
        private static readonly Color MarkerSetsOnFill  = Color.FromRgb(0xD6, 0x1F, 0x7E);
        private static readonly Color MarkerSetsOnHover = Color.FromRgb(0xB5, 0x14, 0x67);
        private static readonly Geometry MarkersOn = FrozenGeometry(
            "M 8,1.2 A 4.8,4.8 0 1 1 7.99,1.2 Z M 8,4.4 A 1.6,1.6 0 1 1 7.99,4.4 Z");
        private static readonly Geometry MarkersOff = FrozenGeometry(
            "M 8,1.2 A 4.8,4.8 0 1 1 7.99,1.2 Z M 2,0.5 L 14,11.5");

        // Relationship arrows on / off (config/OverlayVisibility.RelationshipsVisible): cyan when shown, grey when hidden.
        private static readonly Color GraphOnFill   = Color.FromRgb(0x00, 0xA3, 0xC4);
        private static readonly Color GraphOnHover  = Color.FromRgb(0x00, 0x86, 0xA3);
        // Two nodes joined by an arrow; crossed out when hidden.
        private static readonly Geometry RelOn = FrozenGeometry(
            "M 3.5,8.5 A 2,2 0 1 1 3.49,8.5 Z M 13,3.5 A 2,2 0 1 1 12.99,3.5 Z M 5.2,7.4 L 10.6,4.4 M 8.6,3.6 L 10.6,4.4 L 10,6.5");
        private static readonly Geometry RelOff = FrozenGeometry(
            "M 3.5,8.5 A 2,2 0 1 1 3.49,8.5 Z M 13,3.5 A 2,2 0 1 1 12.99,3.5 Z M 5.2,7.4 L 10.6,4.4 M 2,1 L 15,11");

        // Perseus overlays on / off (config/OverlayVisibility: markers, arrows, highlights): open eye in purple, closed eye in grey.
        private static readonly Color MarkersOnFill   = Color.FromRgb(0x7B, 0x4F, 0xD6);
        private static readonly Color MarkersOnHover  = Color.FromRgb(0x65, 0x3D, 0xB8);
        private static readonly Color MarkersOffFill  = Color.FromRgb(0x8A, 0x93, 0xA3);
        private static readonly Color MarkersOffHover = Color.FromRgb(0x6F, 0x78, 0x88);
        private static readonly Geometry EyeOpen = FrozenGeometry(
            "M 1,6 C 3.5,1.5 12.5,1.5 15,6 C 12.5,10.5 3.5,10.5 1,6 Z M 8,3.6 A 2.4,2.4 0 1 1 7.99,3.6 Z");
        private static readonly Geometry EyeClosed = FrozenGeometry(
            "M 1,4 C 3.5,8.5 12.5,8.5 15,4 M 4,7.2 L 3,9.4 M 8,8.4 L 8,10.8 M 12,7.2 L 13,9.4");

        private static Geometry FrozenGeometry(string data)
        {
            var g = Geometry.Parse(data);
            g.Freeze();
            return g;
        }
        private static DispatcherTimer _timer;
        private static IntPtr _revit;
        private static IntPtr _statusBar;
        private static bool _loggedLayout;

        // Move / resize detection: the Revit frame's rect on the previous Place.
        private static RECT _lastRevitRect;
        // Cached status bar geometry: RightClusterLeft is an EnumChildWindows walk, rerun only when the bar handle or
        // rect changes (or every BarRefreshMs, in case a status-bar control appeared without the bar moving).
        private const int BarRefreshMs = 10000;
        private static IntPtr _cachedBar;
        private static RECT _cachedBarRect;
        private static int _cachedClusterLeft;
        private static long _cachedBarTicks;

        // Wanted state (applied by Place).
        private static bool _ownershipWanted;
        private static string _ownershipText = "0", _ownershipTip;
        private static int _violationCount;
        private static string _violationSeverity, _violationTip, _violationDocKey;
        private static string _activeDocKey;

        internal static Action OnOwnershipClick;
        internal static Action OnViolationsClick;

        /// <summary>Identifies a document across the two feeds (ownership tracker, violation poller).</summary>
        internal static string DocKey(Autodesk.Revit.DB.Document doc) =>
            doc == null ? null : doc.PathName + "|" + doc.Title;

        internal static void Initialize(IntPtr revitHwnd)
        {
            if (_ownership != null || revitHwnd == IntPtr.Zero) return;
            try
            {
                _revit = revitHwnd;
                _ownership = new StatusBadge(revitHwnd, OwnershipFill, OwnershipHover);
                _ownership.Clicked += () => SafeInvoke(OnOwnershipClick, "ownership");
                Color fill, hover;
                SeverityColors(null, out fill, out hover);
                _violations = new StatusBadge(revitHwnd, fill, hover);
                _violations.Clicked += () => SafeInvoke(OnViolationsClick, "violations");
                _markers = new StatusBadge(revitHwnd, MarkersOnFill, MarkersOnHover);
                _markers.Clicked += () => SafeInvoke(ToggleMarkers, "markers");
                _markerSets = new StatusBadge(revitHwnd, MarkerSetsOnFill, MarkerSetsOnHover);
                _markerSets.Clicked += () => SafeInvoke(ToggleMarkerSets, "parameter markers");
                _graph = new StatusBadge(revitHwnd, GraphOnFill, GraphOnHover);
                _graph.Clicked += () => SafeInvoke(ToggleRelationships, "relationships");
                markers.MarkerSetStore.Changed += Place;

                GetWindowRect(_revit, out _lastRevitRect);
                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _timer.Tick += (s, e) => Place();
                _timer.Start();
                Place();
            }
            catch (Exception ex)
            {
                Log.Warn($"[StatusBadge] init failed: {ex.Message}");
                _ownership = _violations = null;
            }
        }

        // ── Ownership badge ──

        internal static void ShowOwnership(int elements, int worksets, string docTitle)
        {
            // The number is everything the user holds: individually borrowed elements plus whole worksets (each
            // owned workset counts as one; elements held only through it aren't counted again).
            int total = elements + worksets;
            _ownershipText = total.ToString("N0");
            _ownershipTip = $"You own {total:N0} item(s) in {docTitle}: {elements:N0} element(s)" +
                            $" and {worksets:N0} workset(s).\nOther users can't edit them until you sync or relinquish.\nClick to see who owns what.";
            _ownershipWanted = true;
            Place();
        }

        internal static void HideOwnership()
        {
            _ownershipWanted = false;
            Place();
        }

        // ── Violation badge ──

        /// <summary>
        /// Latest violation counts for a document. Hidden when there are none, or while another document is active.
        /// worstSeverity: "error" / "warning" / anything else = info.
        /// </summary>
        internal static void ShowViolations(string docKey, string docTitle, int errors, int warnings, int infos)
        {
            int total = errors + warnings + infos;
            _violationDocKey = docKey;
            _violationCount = total;
            _violationSeverity = errors > 0 ? "error" : warnings > 0 ? "warning" : "info";
            var parts = new List<string>();
            if (errors > 0) parts.Add($"{errors:N0} error{(errors == 1 ? "" : "s")}");
            if (warnings > 0) parts.Add($"{warnings:N0} warning{(warnings == 1 ? "" : "s")}");
            if (infos > 0) parts.Add($"{infos:N0} info");
            _violationTip = $"{total:N0} rule violation{(total == 1 ? "" : "s")} in {docTitle}" +
                            (parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "") +
                            ".\nClick to open the violation list.";
            Place();
        }

        /// <summary>The document now active in Revit (null: none / family / Home). Call from Idling.</summary>
        internal static void SetActiveDocument(string docKey)
        {
            if (_activeDocKey == docKey) return;
            _activeDocKey = docKey;
            Place();
        }

        internal static void Shutdown()
        {
            try
            {
                _timer?.Stop();
                markers.MarkerSetStore.Changed -= Place;
                _ownership?.Close(); _violations?.Close(); _markers?.Close(); _markerSets?.Close(); _graph?.Close();
            }
            catch { /* shutting down */ }
            _ownership = _violations = _markers = _markerSets = _graph = null;
        }

        // The relationships eye: Relationship Viewer arrows and relationship sets only. Clicked while the main eye is shut:
        // opens the main eye and shows relationships (the other child keeps its own setting).
        private static void ToggleRelationships()
        {
            if (!config.OverlayVisibility.Visible) { config.OverlayVisibility.RelationshipsVisible = true; config.OverlayVisibility.Visible = true; }
            else config.OverlayVisibility.RelationshipsVisible = !config.OverlayVisibility.RelationshipsVisible;
            RefreshView();
        }

        // The parameter markers eye, the same way.
        private static void ToggleMarkerSets()
        {
            if (!config.OverlayVisibility.Visible) { config.OverlayVisibility.MarkersVisible = true; config.OverlayVisibility.Visible = true; }
            else config.OverlayVisibility.MarkersVisible = !config.OverlayVisibility.MarkersVisible;
            RefreshView();
        }

        private static void RefreshView()
        {
            queue.OwnershipUiEvent.Run(a => { try { a.ActiveUIDocument?.RefreshActiveView(); } catch { /* no view */ } });
            Place();
        }

        // The eye: every Perseus overlay (config/OverlayVisibility). DirectContext3D drawings need a view refresh.
        private static void ToggleMarkers()
        {
            config.OverlayVisibility.Visible = !config.OverlayVisibility.Visible;
            RefreshView();
        }

        private static void SafeInvoke(Action action, string what)
        {
            try { action?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[StatusBadge] {what} click failed: {ex.Message}"); }
        }

        // Same hues as the overlay rings (ViolationHighlightServer.SeverityColor), darkened a touch so white
        // text stays readable on the small pill.
        private static void SeverityColors(string severity, out Color fill, out Color hover)
        {
            switch (severity)
            {
                case "error":   fill = Color.FromRgb(0xD2, 0x3A, 0x3A); hover = Color.FromRgb(0xB3, 0x2C, 0x2C); break;
                case "warning": fill = Color.FromRgb(0xC9, 0x7A, 0x0E); hover = Color.FromRgb(0xA8, 0x64, 0x08); break;
                default:        fill = Color.FromRgb(0x4A, 0x86, 0xC0); hover = Color.FromRgb(0x3A, 0x70, 0xA6); break;
            }
        }

        // ── Placement ──

        private static void Place()
        {
            if (_ownership == null) return;
            try
            {
                bool revitShown = !IsIconic(_revit) && IsWindowVisible(_revit);
                bool docShown = _activeDocKey != null;
                bool showOwnership = revitShown && docShown && _ownershipWanted;
                bool showViolations = revitShown && docShown && _violationCount > 0 && _violationDocKey == _activeDocKey;
                bool showMarkers = revitShown && docShown && _markers != null && config.OverlayVisibility.AnyToShow;
                bool showGraph = revitShown && docShown && _graph != null && config.OverlayVisibility.RelationshipsToShow;
                bool showMarkerSets = revitShown && docShown && _markerSets != null && config.OverlayVisibility.MarkersToShow;

                if (!showOwnership && _ownership.IsVisible) _ownership.Hide();
                if (!showViolations && _violations.IsVisible) _violations.Hide();
                if (!showMarkers && _markers != null && _markers.IsVisible) _markers.Hide();
                if (!showGraph && _graph != null && _graph.IsVisible) _graph.Hide();
                if (!showMarkerSets && _markerSets != null && _markerSets.IsVisible) _markerSets.Hide();
                if (!showOwnership && !showViolations && !showMarkers && !showGraph && !showMarkerSets) return;

                // Revit being dragged / resized: leave the badges alone until its rect is stable for one tick.
                // SetWindowPos against an owner mid-move, every badge, every tick, is what made dragging Revit stutter.
                if (GetWindowRect(_revit, out RECT revitRect) && !SameRect(revitRect, _lastRevitRect))
                {
                    _lastRevitRect = revitRect;
                    return;
                }

                if (_statusBar == IntPtr.Zero || !IsWindow(_statusBar) || !IsWindowVisible(_statusBar))
                    _statusBar = FindStatusBar(_revit);

                RECT bar;
                int anchorRight;
                if (_statusBar != IntPtr.Zero && GetWindowRect(_statusBar, out bar))
                {
                    long now = Environment.TickCount;
                    if (_statusBar != _cachedBar || !SameRect(bar, _cachedBarRect) || now - _cachedBarTicks > BarRefreshMs || now < _cachedBarTicks)
                    {
                        _cachedBar = _statusBar;
                        _cachedBarRect = bar;
                        _cachedClusterLeft = RightClusterLeft(_statusBar, bar);
                        _cachedBarTicks = now;
                    }
                    anchorRight = _cachedClusterLeft - 8;
                }
                else
                {
                    // No status bar found: use the bottom strip of Revit's client area.
                    GetClientRect(_revit, out RECT client);
                    var origin = new POINT();
                    ClientToScreen(_revit, ref origin);
                    bar = new RECT { Left = origin.X, Top = origin.Y + client.Bottom - 26, Right = origin.X + client.Right, Bottom = origin.Y + client.Bottom };
                    anchorRight = bar.Right - 420;
                }

                int right = anchorRight;
                if (showOwnership)
                {
                    _ownership.SetContent(_ownershipText, _ownershipTip);
                    right = PlaceBadge(_ownership, right, bar) - Gap;
                }
                if (showViolations)
                {
                    Color fill, hover;
                    SeverityColors(_violationSeverity, out fill, out hover);
                    _violations.SetColors(fill, hover);
                    _violations.SetContent("\u26A0 " + _violationCount.ToString("N0"), _violationTip);
                    right = PlaceBadge(_violations, right, bar) - Gap;
                }
                if (showMarkers)
                {
                    bool on = config.OverlayVisibility.Visible;
                    _markers.SetColors(on ? MarkersOnFill : MarkersOffFill, on ? MarkersOnHover : MarkersOffHover);
                    _markers.SetIcon(on ? EyeOpen : EyeClosed,
                        on ? "Perseus overlays are shown (markers, relationship arrows, link changes, violations).\nClick to hide them all."
                           : "Perseus overlays are hidden (markers and relationships too).\nClick to show them."); 
                    right = PlaceBadge(_markers, right, bar) - Gap;
                }
                // Children: shown as off while the main eye is shut (a click then opens the main eye and that child).
                if (showMarkerSets)
                {
                    bool on = config.OverlayVisibility.MarkersShown;
                    _markerSets.SetColors(on ? MarkerSetsOnFill : MarkersOffFill, on ? MarkerSetsOnHover : MarkersOffHover);
                    _markerSets.SetIcon(on ? MarkersOn : MarkersOff,
                        on ? "Parameter markers are shown.\nClick to hide them."
                           : !config.OverlayVisibility.Visible ? "Parameter markers are hidden: all Perseus overlays are off.\nClick to show overlays and markers."
                           : "Parameter markers are hidden.\nClick to show them.");
                    right = PlaceBadge(_markerSets, right, bar) - Gap;
                }
                if (showGraph)
                {
                    bool on = config.OverlayVisibility.RelationshipsShown;
                    _graph.SetColors(on ? GraphOnFill : MarkersOffFill, on ? GraphOnHover : MarkersOffHover);
                    _graph.SetIcon(on ? RelOn : RelOff,
                        on ? "Relationship arrows are shown (Relationship Viewer and relationship sets).\nClick to hide them."
                           : !config.OverlayVisibility.Visible ? "Relationship arrows are hidden: all Perseus overlays are off.\nClick to show overlays and relationships."
                           : "Relationship arrows are hidden.\nClick to show them.");
                    PlaceBadge(_graph, right, bar);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[StatusBadge] placement failed: {ex.Message}");
            }
        }

        // Puts the badge's right edge at `right`, vertically centred on the bar, at its exact content size.
        // Returns its left edge.
        private static int PlaceBadge(StatusBadge badge, int right, RECT bar)
        {
            IntPtr hwnd = badge.Handle;
            badge.GetPixelSize(out int w, out int h);
            int x = Math.Max(bar.Left + 4, right - w);
            int y = bar.Top + ((bar.Bottom - bar.Top) - h) / 2;

            // Show first: WPF applies its own placement on a window's first Show, which would undo ours.
            if (!badge.IsVisible) badge.Show();
            GetWindowRect(hwnd, out RECT me);
            if (me.Left != x || me.Top != y || me.Right - me.Left != w || me.Bottom - me.Top != h)
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
            return x;
        }

        // Revit's status bar: a "msctls_statusbar32" child of the main window, or failing that the widest visible
        // child strip sitting on the bottom edge of the main window's client area.
        private static IntPtr FindStatusBar(IntPtr main)
        {
            IntPtr byClass = IntPtr.Zero, byShape = IntPtr.Zero;
            int bestWidth = 0;
            GetClientRect(main, out RECT client);
            var origin = new POINT { X = 0, Y = client.Bottom };
            ClientToScreen(main, ref origin);
            int clientBottom = origin.Y;
            int clientWidth = client.Right;

            EnumChildWindows(main, (h, l) =>
            {
                if (!IsWindowVisible(h)) return true;
                string cls = ClassOf(h);
                if (cls.IndexOf("statusbar", StringComparison.OrdinalIgnoreCase) >= 0) { byClass = h; return false; }
                if (GetWindowRect(h, out RECT r))
                {
                    int width = r.Right - r.Left, height = r.Bottom - r.Top;
                    if (Math.Abs(r.Bottom - clientBottom) <= 4 && height >= 16 && height <= 48 &&
                        width >= clientWidth * 0.6 && width > bestWidth)
                    {
                        bestWidth = width;
                        byShape = h;
                    }
                }
                return true;
            }, IntPtr.Zero);

            IntPtr found = byClass != IntPtr.Zero ? byClass : byShape;
            if (found != IntPtr.Zero && !_loggedLayout)
            {
                _loggedLayout = true;
                GetWindowRect(found, out RECT r);
                var kids = new List<string>();
                EnumChildWindows(found, (h, l) =>
                {
                    if (IsWindowVisible(h) && GetWindowRect(h, out RECT k)) kids.Add($"{ClassOf(h)}@{k.Left - r.Left}..{k.Right - r.Left}");
                    return true;
                }, IntPtr.Zero);
                Log.Info($"[StatusBadge] status bar [{ClassOf(found)}] {r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top} " +
                         $"(found by {(byClass != IntPtr.Zero ? "class" : "shape")}); children: {string.Join(", ", kids)}");
            }
            else if (found == IntPtr.Zero && !_loggedLayout)
            {
                _loggedLayout = true;
                Log.Warn("[StatusBadge] Revit status bar not found; placing the badge at the bottom-right of the Revit window.");
            }
            return found;
        }

        // Left edge of the controls grouped at the right of the status bar (children in its right 60%), so the
        // badge sits just before them. Falls back to the bar's right edge.
        private static int RightClusterLeft(IntPtr bar, RECT barRect)
        {
            int threshold = barRect.Left + (int)((barRect.Right - barRect.Left) * 0.4);
            int left = barRect.Right;
            EnumChildWindows(bar, (h, l) =>
            {
                if (IsWindowVisible(h) && GetWindowRect(h, out RECT r) && r.Left >= threshold && r.Left < left) left = r.Left;
                return true;
            }, IntPtr.Zero);
            return left;
        }

        private static bool SameRect(RECT a, RECT b) =>
            a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

        private static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(128);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    }
}
