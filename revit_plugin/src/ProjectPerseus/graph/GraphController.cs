using System;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using ProjectPerseus.logging;
using ProjectPerseus.ui;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Revit events the Graph panel follows while it's open: selection changes (Selection scope re-collects the edges
    /// around the new selection), view switches and document changes (edges re-read: a door moved to another room).
    /// Subscribed once at startup like federator/FederatorController; the handlers do nothing while ui/GraphWindow is
    /// closed. They run in an API context. Feature switch "graph".
    /// </summary>
    internal static class GraphController
    {
        internal static void Subscribe(UIControlledApplication app)
        {
            app.SelectionChanged += OnSelectionChanged;
            app.ViewActivated += OnViewActivated;
            app.ControlledApplication.DocumentChanged += OnDocumentChanged;
            app.ControlledApplication.DocumentSynchronizedWithCentral += OnSynced;
            app.ControlledApplication.DocumentReloadedLatest += OnReloaded;
            app.ControlledApplication.DocumentClosing += OnClosing;
        }

        internal static void Unsubscribe(UIControlledApplication app)
        {
            app.SelectionChanged -= OnSelectionChanged;
            app.ViewActivated -= OnViewActivated;
            app.ControlledApplication.DocumentChanged -= OnDocumentChanged;
            app.ControlledApplication.DocumentSynchronizedWithCentral -= OnSynced;
            app.ControlledApplication.DocumentReloadedLatest -= OnReloaded;
            app.ControlledApplication.DocumentClosing -= OnClosing;
        }

        // Other users' relationships arrive with a sync / Reload Latest: rebuild the index on next use.
        private static void OnSynced(object sender, Autodesk.Revit.DB.Events.DocumentSynchronizedWithCentralEventArgs e) => GraphIndex.Invalidate(e.Document);
        private static void OnReloaded(object sender, Autodesk.Revit.DB.Events.DocumentReloadedLatestEventArgs e) => GraphIndex.Invalidate(e.Document);
        private static void OnClosing(object sender, Autodesk.Revit.DB.Events.DocumentClosingEventArgs e) => GraphIndex.Forget(e.Document);

        private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try { GraphWindow.Instance?.OnRevitSelection(e.GetDocument(), e.GetSelectedElements()); }
            catch (Exception ex) { Log.Info($"[Graph] selection changed: {ex.Message}"); }
        }

        private static void OnViewActivated(object sender, ViewActivatedEventArgs e)
        {
            try { GraphWindow.Instance?.OnViewActivated(e.Document); }
            catch (Exception ex) { Log.Info($"[Graph] view activated: {ex.Message}"); }
        }

        // Only notes that something changed (ids are not read here): the relationship index is rebuilt on next use and the
        // window re-collects once things settle.
        private static void OnDocumentChanged(object sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs e)
        {
            try
            {
                GraphIndex.Invalidate(e.GetDocument());
                RelationshipSetEngine.OnModelChanged();
                GraphWindow.Instance?.OnDocumentChanged(e.GetDocument());
            }
            catch (Exception ex) { Log.Info($"[Graph] document changed: {ex.Message}"); }
        }
    }
}
