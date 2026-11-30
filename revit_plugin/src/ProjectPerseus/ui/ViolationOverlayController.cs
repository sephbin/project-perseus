using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using ProjectPerseus.logging;

namespace ProjectPerseus.ui
{
    internal struct OverlayMarker
    {
        internal double NormX;  // centre: 0 = left edge, 1 = right edge of Revit viewport
        internal double NormY;  // centre: 0 = top edge,  1 = bottom edge
        internal double NormW;  // projected element extent as a fraction of viewport width (0 = point)
        internal double NormH;  // projected element extent as a fraction of viewport height
        internal byte R, G, B;
        internal int Ring;      // 0 = innermost; each further ring on the same element is drawn a step larger
        internal string Icon;   // ui/MarkerIcons key drawn on the ring (null = none)
        internal models.MarkerSet.DisplayKind Display; // Ring (default, also violations) / Square / Outline / IconOnly
        internal int Slot;      // icon-only / outline: position in the row of icons on this element
        internal int SlotCount; // icon-only: how many icons that row holds
        internal string Text;   // Label: the text tag (several lines allowed)
        // Outline: polylines in normalised viewport coordinates, x0,y0,x1,y1,... per polyline. Arrays are reused
        // while the view and hits are unchanged, so the overlay can compare them by reference.
        internal float[][] Outline;
    }

    // One line of the on-canvas marker legend (markers/MarkerEngine builds these).
    internal class OverlayLegendRow
    {
        internal bool IsHeader;  // set name
        internal string Label;
        internal int Count;
        internal int Selected = -1; // of Count, how many are selected in Revit (-1 = don't show)
        internal byte R, G, B;
        internal string Icon;
        internal models.MarkerSet.DisplayKind Display;
        internal string SetKey;  // MarkerSet.Key, for click-to-select
        internal int Entry = -1; // legend entry index; -1 = header (the whole set)
    }

    /// <summary>How a legend click combines with the Revit selection (plain click / Ctrl / Shift / Alt).</summary>
    internal enum LegendSelectMode { Replace, Add, Intersect, Subtract }

    // Owns the dedicated STA thread and Dispatcher for ViolationOverlay.
    // Thread safety: _overlay is written before _dispatcher (volatile publish pattern),
    // so a non-null _dispatcher read on any thread implies _overlay is also non-null.
    internal static class ViolationOverlayController
    {
        private static ViolationOverlay          _overlay;
        private static volatile Dispatcher       _dispatcher;

        /// <summary>A legend row was clicked (raised on the overlay thread): set key, entry (-1 = whole set), mode.</summary>
        internal static event Action<string, int, LegendSelectMode> LegendClicked;

        internal static void RaiseLegendClicked(string setKey, int entry, LegendSelectMode mode)
        {
            try { LegendClicked?.Invoke(setKey, entry, mode); }
            catch (Exception ex) { Log.Warn($"[ViolationOverlay] legend click failed: {ex.Message}"); }
        }

        internal static void Start(IntPtr revitHwnd)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    _overlay = new ViolationOverlay(revitHwnd);
                    // EnsureHandle creates the HWND (fires SourceInitialized / sets click-through
                    // extended styles) without making the window visible.
                    new WindowInteropHelper(_overlay).EnsureHandle();
                    // Publish after HWND is ready so Update() callers see a fully initialised overlay.
                    _dispatcher = Dispatcher.CurrentDispatcher;
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    Log.Warn($"[ViolationOverlay] STA thread failed: {ex.Message}");
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Name = "Perseus-ViolationOverlay";
            thread.Start();
        }

        internal static void Update(int blockingCount)
        {
            var disp = _dispatcher;
            var ov   = _overlay;
            if (disp == null || ov == null) return;
            try
            {
                disp.BeginInvoke(new Action(() =>
                {
                    try   { ov.SetBlockingCount(blockingCount); }
                    catch (Exception ex) { Log.Warn($"[ViolationOverlay] SetBlockingCount failed: {ex.Message}"); }
                }));
            }
            catch (Exception ex)
            {
                Log.Warn($"[ViolationOverlay] BeginInvoke failed: {ex.Message}");
            }
        }

        // markers == null clears them. The frame is stamped here (Revit thread, at projection time) so the
        // overlay can tell whether it was computed before or after the user's last pan/zoom input.
        internal static void UpdateMarkers(List<OverlayMarker> markers)
        {
            var disp = _dispatcher;
            var ov   = _overlay;
            if (disp == null || ov == null) return;
            int computedAt = Environment.TickCount;
            try
            {
                disp.BeginInvoke(new Action(() =>
                {
                    try   { ov.SetMarkers(markers, computedAt); }
                    catch (Exception ex) { Log.Warn($"[ViolationOverlay] SetMarkers failed: {ex.Message}"); }
                }));
            }
            catch { /* dispatcher shut down */ }
        }

        // The Revit view's zoom corners changed since the last tick (pan/zoom/view switch): hide the
        // markers until a frame computed on a settled view arrives.
        internal static void SetViewMoving()
        {
            var disp = _dispatcher;
            var ov   = _overlay;
            if (disp == null || ov == null) return;
            try
            {
                disp.BeginInvoke(new Action(() =>
                {
                    try   { ov.OnViewMoving(); }
                    catch (Exception ex) { Log.Warn($"[ViolationOverlay] OnViewMoving failed: {ex.Message}"); }
                }));
            }
            catch { /* dispatcher shut down */ }
        }

        // Marker legend card (null hides it).
        internal static void UpdateLegend(List<OverlayLegendRow> rows)
        {
            var disp = _dispatcher;
            var ov   = _overlay;
            if (disp == null || ov == null) return;
            try
            {
                disp.BeginInvoke(new Action(() =>
                {
                    try   { ov.SetLegend(rows); }
                    catch (Exception ex) { Log.Warn($"[ViolationOverlay] SetLegend failed: {ex.Message}"); }
                }));
            }
            catch { /* dispatcher shut down */ }
        }

        internal static void Stop()
        {
            var disp = _dispatcher;
            if (disp == null) return;
            try
            {
                disp.BeginInvoke(new Action(() =>
                {
                    try   { _overlay?.Close(); }
                    catch { /* window already disposed */ }
                    disp.InvokeShutdown();
                }));
            }
            catch { /* dispatcher already shut down */ }
        }
    }
}
