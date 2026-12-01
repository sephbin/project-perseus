using System;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ProjectPerseus.config;
using ProjectPerseus.graph;
using ProjectPerseus.logging;
using ProjectPerseus.revit;
using ProjectPerseus.ui;

namespace ProjectPerseus.commands
{
    /// <summary>
    /// Ribbon: Button_EdgeTypes ("Relationship Types", Graph panel; also the Graph panel's "Relationship Types…" button).
    /// Opens ui/EdgeTypesWindow to edit the Graph relationship types on the server (this model / project / server-wide).
    /// Takes a sample of the model first (graph/ElementFacts.ModelSample) so the From / To filter editor can suggest
    /// values; after a save the model's edge types are reloaded and an open Graph panel refreshes.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class EditEdgeTypesCommand : IExternalCommand
    {
        private const string Caption = "Perseus — Relationship Types";

        /// <summary>
        /// A type's storage changed (plugin data <-> parameter) and the model holds relationships of it in the old store:
        /// offer to move them now (only on request; until then both stores are read, so nothing is lost).
        /// </summary>
        private static void OfferMove(Document doc)
        {
            try
            {
                GraphIndex.Invalidate(doc);
                var index = GraphIndex.For(doc);
                var misplaced = index?.All.Where(e => e.Misplaced).ToList() ?? new System.Collections.Generic.List<GraphIndex.StoredEdge>();
                if (misplaced.Count == 0 || doc.IsReadOnly) return;
                var byType = misplaced.GroupBy(e => e.Type.Key).Select(g => $"• {g.First().Type.Label}: {g.Count()} → {(g.First().Type.Storage == models.GraphEdgeType.Parameter ? "parameter" : "plugin data")}");
                var td = new TaskDialog(Caption)
                {
                    MainInstruction = $"Move {misplaced.Count} relationship(s) to their new storage?",
                    MainContent = string.Join("\n", byType) + "\n\nThey still count where they are; moving them makes schedules / the parameter (or plugin data) match " +
                                  "the setting. Moving to a parameter checks the 'from' elements out. You can also do it later from the Relationship Viewer.",
                    CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
                    DefaultButton = TaskDialogResult.No,
                };
                if (td.Show() != TaskDialogResult.Yes) return;
                var editor = new EdgeEditor(doc, index);
                foreach (var t in misplaced.Select(e => e.Type).GroupBy(t => t.Key).Select(g => g.First())) editor.MoveToConfiguredStore(t);
                int n = editor.Apply("Perseus: Move relationships to their store");
                if (editor.Refused.Count > 0)
                    TaskDialog.Show(Caption, $"{n} moved. {editor.Refused.Count} not moved, e.g.: {editor.Refused[0]}");
            }
            catch (Exception ex) { Log.Warn($"[EditEdgeTypesCommand] move offer: {ex.Message}"); }
        }

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                if (FeatureSwitches.IsOff("graph"))
                {
                    TaskDialog.Show(Caption, "Graph is switched off on this computer (disabled_features.txt).");
                    return Result.Cancelled;
                }
                var uiapp = commandData.Application;
                var doc = uiapp.ActiveUIDocument?.Document;
                if (doc == null || doc.IsFamilyDocument)
                {
                    TaskDialog.Show(Caption, "Open a project model to edit its relationship types.");
                    return Result.Cancelled;
                }
                string baseUrl = Config.Instance.BaseUrl;
                if (string.IsNullOrEmpty(baseUrl))
                {
                    TaskDialog.Show(Caption, "Please configure the server URL in Settings first.");
                    return Result.Failed;
                }
                string docGuid = ModelGuidStorage.GetOrCreate(doc);
                if (string.IsNullOrEmpty(docGuid) || ModelGuidStorage.IsError(docGuid))
                {
                    TaskDialog.Show(Caption, "This model has no Perseus identity yet (it couldn't be written to). Open it editable, or sync it once, then try again.");
                    return Result.Cancelled;
                }

                ElementFacts.Snapshot sample = null;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try { sample = ElementFacts.ModelSample(doc); }
                catch (Exception ex) { Log.Info($"[EditEdgeTypesCommand] model sample: {ex.Message}"); }
                Log.Info($"[EditEdgeTypesCommand] model sample of {sample?.Rows.Count ?? 0} / {sample?.Total ?? 0} elements in {clock.ElapsedMilliseconds} ms");

                var dlg = new EdgeTypesWindow(baseUrl, docGuid, doc.Title, sample);
                new System.Windows.Interop.WindowInteropHelper(dlg).Owner = uiapp.MainWindowHandle;
                dlg.ShowDialog();
                if (dlg.Saved)
                {
                    EdgeTypesCache.LoadNow(docGuid, baseUrl);
                    OfferMove(doc);
                    GraphWindow.Instance?.Refresh();
                }
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
