using System;
using System.IO;
using Newtonsoft.Json;
using ProjectPerseus.logging;

namespace ProjectPerseus.config
{
    /// <summary>
    /// The status-bar eyes (ui/StatusBadgeController), three switches:
    ///   Visible ("Perseus overlays", the main eye): every Perseus overlay in the model views - parameter markers,
    ///     violation highlights and symbols, and federator/ChangeHighlightServer (Link Changes, Link Sync, relationship
    ///     arrows). Kept in %AppData%\ProjectPerseus\overlays.json.
    ///   MarkersVisible ("Parameter markers"): markers only (markers/MarkerSetStore.ShowMarkers, also the marker panel's
    ///     "Show markers").
    ///   RelationshipsVisible ("Relationships"): Relationship Viewer arrows and relationship sets only
    ///     (graph/RelationshipSetStore.ShowRelationships).
    /// A child shows only while the main eye is open too (MarkersShown / RelationshipsShown); each keeps its own setting
    /// for when the main eye opens again. Hiding only stops drawing: nothing is switched off.
    /// </summary>
    internal static class OverlayVisibility
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectPerseus", "overlays.json");

        private class FileModel { public bool Visible { get; set; } = true; }
        private static FileModel _data;

        /// <summary>Raised on the main thread after any of the switches changed (callers refresh the active view).</summary>
        internal static event Action Changed;

        /// <summary>The main eye: every Perseus overlay.</summary>
        internal static bool Visible
        {
            get { Load(); return _data.Visible; }
            set
            {
                Load();
                if (_data.Visible == value) return;
                _data.Visible = value;
                Save();
                Log.Info($"[Overlays] Perseus overlays {(value ? "shown" : "hidden")} (main eye).");
                AfterChange();
            }
        }

        /// <summary>The parameter markers eye (its own setting; drawn only while the main eye is open too).</summary>
        internal static bool MarkersVisible
        {
            get { try { return markers.MarkerSetStore.ShowMarkers; } catch { return true; } }
            set
            {
                if (MarkersVisible == value) return;
                markers.MarkerSetStore.ShowMarkers = value;
                Log.Info($"[Overlays] parameter markers {(value ? "shown" : "hidden")} (markers eye).");
                AfterChange();
            }
        }

        /// <summary>The relationships eye (its own setting; drawn only while the main eye is open too).</summary>
        internal static bool RelationshipsVisible
        {
            get { try { return graph.RelationshipSetStore.ShowRelationships; } catch { return true; } }
            set
            {
                if (RelationshipsVisible == value) return;
                graph.RelationshipSetStore.ShowRelationships = value;
                Log.Info($"[Overlays] relationship arrows {(value ? "shown" : "hidden")} (relationships eye).");
                AfterChange();
            }
        }

        /// <summary>Markers are drawn: main eye and markers eye open.</summary>
        internal static bool MarkersShown => Visible && MarkersVisible;

        /// <summary>Relationship arrows are drawn: main eye and relationships eye open.</summary>
        internal static bool RelationshipsShown => Visible && RelationshipsVisible;

        /// <summary>Some marker set is switched on (the markers eye is worth showing).</summary>
        internal static bool MarkersToShow
        {
            get { try { return markers.MarkerSetStore.AnyEnabled; } catch { return false; } }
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

        /// <summary>Something could be drawn (the main eye is worth showing).</summary>
        internal static bool AnyToShow
        {
            get
            {
                try
                {
                    return MarkersToShow || RelationshipsToShow
                           || federator.ChangeHighlightServer.Instance.HasContent
                           || violations.ViolationHighlightController.IsEnabled;
                }
                catch { return false; }
            }
        }

        // Redraw what depends on the switches: the highlight batches, the markers (engine re-evaluates), listeners.
        private static void AfterChange()
        {
            try { federator.ChangeHighlightServer.Instance.Invalidate(); } catch { /* not registered */ }
            try { markers.MarkerSetStore.NotifyDisplayChanged(); } catch { /* markers off */ }
            try { Changed?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[Overlays] change handler failed: {ex.Message}"); }
        }

        private static void Load()
        {
            if (_data != null) return;
            try
            {
                if (File.Exists(FilePath)) _data = JsonConvert.DeserializeObject<FileModel>(File.ReadAllText(FilePath));
            }
            catch (Exception ex) { Log.Info($"[Overlays] {FilePath} unreadable ({ex.Message}); overlays shown."); }
            if (_data == null) _data = new FileModel();
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(_data, Formatting.Indented));
            }
            catch (Exception ex) { Log.Warn($"[Overlays] save failed: {ex.Message}"); }
        }
    }
}
