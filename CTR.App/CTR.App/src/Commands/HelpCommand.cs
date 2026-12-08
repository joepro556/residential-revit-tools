// =============================================================================
// CTR.App — Open Help Site
// =============================================================================
// One-shot URL launcher. Opens the CT | Revit ribbon help page in the user's
// default browser. Mirrors the pyRevit Help.urlbutton — that bundle had no
// script, just a `hyperlink:` in bundle.yaml that pyRevit wired up directly;
// in the C# port we do the equivalent with ProcessStartInfo { UseShellExecute }.
//
// Port of Ba.Projects.tab/Help.panel/Help.urlbutton.
// =============================================================================

using System.Diagnostics;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.ReadOnly)]
public sealed class HelpCommand : IExternalCommand
{
    private const string HelpUrl = "https://joepro556.github.io/residential-revit-tools/help/ribbon-help.html";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            // UseShellExecute=true lets the OS pick the registered browser for
            // http URLs — without it, .NET treats the URL as a bare process
            // name and throws "no such file or directory".
            Process.Start(new ProcessStartInfo
            {
                FileName        = HelpUrl,
                UseShellExecute = true,
            });
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            TaskDialog.Show("Open Help",
                $"Could not open the help site.\n\n{HelpUrl}\n\n{ex.Message}");
            return Result.Failed;
        }
    }
}
