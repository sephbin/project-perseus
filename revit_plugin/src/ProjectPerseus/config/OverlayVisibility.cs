using System;
using ProjectPerseus.logging;

namespace ProjectPerseus.config
{
    /// <summary>
    /// The status-bar eye (ui/StatusBadgeController): one switch for every Perseus overlay in the model views -
    /// parameter markers (markers/MarkerEngine), violation highlights and symbols, and everything drawn by
    /// federator/ChangeHighlightServer (Link Changes, Link Sync, the Relationship Viewer and relationship sets). Kept in
    /// markers/MarkerSetStore's ShowMarkers setting (it was the markers-only switch before 2026-12-02), so the user's
    /// choice survives restarts and older settings carry over. Hiding only stops drawing: nothing is switched off.
    /// </summary>
    internal static class OverlayVisibility
    {
        /// <summary>Raised on the main thread after the switch changed (callers refresh the active view).</summary>
        internal static event Action Changed;

        internal static bool Visible
        {
            get
            {
                try { return markers.MarkerSetStore.ShowMarkers; }
                catch { return true; }
            }
            set
            {
                if (Visible == value) return;
                markers.MarkerSetStore.ShowMarkers = value;
                Log.Info($"[Overlays] Perseus overlays {(value ? "shown" : "hidden")} (status-bar eye).");
                try { Changed?.Invoke(); }
                catch (Exception ex) { Log.Warn($"[Overlays] change handler failed: {ex.Message}"); }
            }
        }

        /// <summary>
        /// The relationships eye: Relationship Viewer arrows and relationship sets only (federator/ChangeHighlightServer's
        /// arrow layers). Both eyes must be open for arrows to show. Stored in graph/RelationshipSetStore.
        /// </summary>
        internal static bool RelationshipsVisible
        {
            get
            {
                try { return graph.RelationshipSetStore.ShowRelationships; }
                catch { return true; }
            }
            set
            {
                if (RelationshipsVisible == value) return;
                graph.RelationshipSetStore.ShowRelationships = value;
                federator.ChangeHighlightServer.Instance.Invalidate();
                Log.Info($"[Overlays] relationship arrows {(value ? "shown" : "hidden")} (relationships eye).");
                try { Changed?.Invoke(); }
                catch (Exception ex) { Log.Warn($"[Overlays] change handler failed: {ex.Message}"); }
            }
        }

        /// <summary>Relationship arrows could be drawn: relationship sets switched on, the Relationship Viewer open, or arrows set.</summary>
        internal static bool RelationshipsToShow
        {
            get
            {
                try { return graph.RelationshipSetStore.AnyEnabled || ui.GraphWindow.Instance != null || federator.ChangeHighlightServer.Instance.HasLinks; }
                catch { return false; }
            }
        }

        /// <summary>Something could be drawn (so the eye is worth showing): marker or relationship sets switched on,
        /// highlights / arrows set, violation highlights on, or the Relationship Viewer open.</summary>
        internal static bool AnyToShow
        {
            get
            {
                try
                {
                    return markers.MarkerSetStore.AnyEnabled
                           || graph.RelationshipSetStore.AnyEnabled
                           || federator.ChangeHighlightServer.Instance.HasContent
                           || violations.ViolationHighlightController.IsEnabled
                           || ui.GraphWindow.Instance != null;
                }
                catch { return false; }
            }
        }
    }
}
