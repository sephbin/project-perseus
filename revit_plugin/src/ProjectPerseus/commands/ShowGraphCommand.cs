using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using ProjectPerseus.logging;

namespace ProjectPerseus.commands
{
    // Ribbon: Button_Graph (Graph panel). Opens the modeless Graph panel (ui/GraphWindow): the relationships around
    // the selected elements (in room, to / from room, hosted by...), drawn in the model as arrows.
    [Transaction(TransactionMode.Manual)]
    public class ShowGraphCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                if (config.FeatureSwitches.IsOff("graph"))
                {
                    TaskDialog.Show("Perseus", "Graph is switched off on this computer (disabled_features.txt).");
                    return Result.Cancelled;
                }
                ui.GraphWindow.Open(commandData.Application);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Log.Warn($"[ShowGraphCommand] {ex.Message}");
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
