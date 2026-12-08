// =============================================================================
// CTR.App — Circuit Report (3D Wiring, phase 1)
// =============================================================================
// Read-only: writes every circuit's panel, devices, wire connections and
// homerun device — plus the walls, rooms, ceilings, floors and levels around
// them — to one JSON file (see Wiring/CircuitReportBuilder.cs for the format).
// It is the data the planned 3D wire router works from, and a check that the
// model's circuiting is complete enough to route: the results dialog lists
// circuits with no panel, no wires, no homerun arrow, or devices the wires
// never reach. Nothing in the model changes.
// =============================================================================

using System.Diagnostics;
using System.IO;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Wiring;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.ReadOnly)]
public sealed class CircuitReportCommand : IExternalCommand
{
    private const string DialogTitle = "Circuit Report";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Exception ex)
        {
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "The circuit report failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }
        if (doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Open a project, not a family.");
            return Result.Cancelled;
        }
        if (!CircuitReportBuilder.HasCircuits(doc))
        {
            TaskDialog.Show(DialogTitle,
                "This model has no electrical circuits. Circuit the devices to a panel "
              + "(and draw their wires with homerun arrows), then run the report.");
            return Result.Cancelled;
        }

        // ---- Where to write -----------------------------------------------------
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title            = "Save circuit report",
            Filter           = "Circuit report (*.json)|*.json",
            DefaultExt       = ".json",
            AddExtension     = true,
            OverwritePrompt  = true,
            FileName         = SafeFileName(doc.Title) + ".circuits.json",
            InitialDirectory = InitialFolder(doc),
        };
        if (dlg.ShowDialog() != true) return Result.Cancelled;
        string path = dlg.FileName;

        // ---- Build + write --------------------------------------------------------
        var summary = new CircuitReportSummary();
        var sw = Stopwatch.StartNew();
        var root = CircuitReportBuilder.Build(doc, summary);
        File.WriteAllText(path, root.ToIndentedJson(), new UTF8Encoding(false));
        sw.Stop();

        ShowResults(path, summary, sw.Elapsed);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Results
    // -------------------------------------------------------------------------

    private static void ShowResults(string path, CircuitReportSummary s, TimeSpan elapsed)
    {
        var main = new StringBuilder();
        main.AppendLine($"Circuits:  {s.Circuits}  ({s.CircuitsReady} ready to route)");
        main.AppendLine($"Panels:  {s.Panels}     Devices:  {s.Devices}     Wires:  {s.Wires}");
        if (s.Uncircuited > 0)
            main.AppendLine($"Devices on no circuit:  {s.Uncircuited}");
        main.AppendLine($"Walls:  {s.Walls}     Rooms:  {s.Rooms}");
        main.AppendLine();
        main.Append(s.Errors + s.Warnings == 0
            ? "No problems found in the circuiting."
            : $"{s.Errors} error(s), {s.Warnings} warning(s), {s.Notes} note(s) — see below.");

        // Errors first, then warnings, then notes; the dialog shows the first
        // few and the rest are in the file's "issues" list.
        var ranked = s.Issues
            .OrderBy(i => i.Severity == "error" ? 0 : i.Severity == "warning" ? 1 : 2)
            .ToList();

        var expanded = new StringBuilder();
        const int maxLines = 40;
        foreach (var i in ranked.Take(maxLines))
        {
            string tag = i.Severity == "error" ? "ERROR" : i.Severity == "warning" ? "Warning" : "Note";
            expanded.AppendLine($"• {tag}: {(i.Circuit != null ? i.Circuit + " — " : "")}{i.Message}");
        }
        if (ranked.Count > maxLines)
            expanded.AppendLine($"…and {ranked.Count - maxLines} more in the file's \"issues\" list.");

        var td = new TaskDialog(DialogTitle)
        {
            MainInstruction = "Circuit report written",
            MainContent     = main.ToString(),
            FooterText      = $"{path}  ({elapsed.TotalSeconds:0.0} s)",
            CommonButtons   = TaskDialogCommonButtons.Close,
            DefaultButton   = TaskDialogResult.Close,
        };
        if (expanded.Length > 0)
            td.ExpandedContent = expanded.ToString();
        td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Show the file in Explorer");

        if (td.Show() == TaskDialogResult.CommandLink1)
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch { /* best effort — the footer shows the path */ }
        }
    }

    // -------------------------------------------------------------------------
    // File name helpers
    // -------------------------------------------------------------------------

    private static string InitialFolder(Document doc)
    {
        try
        {
            string? dir = string.IsNullOrEmpty(doc.PathName) ? null : Path.GetDirectoryName(doc.PathName);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir!;
        }
        catch { /* cloud / unsaved model — fall through */ }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name)
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '-' : ch);
        string cleaned = sb.ToString().Trim();
        if (cleaned.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^4];
        return cleaned.Length == 0 ? "Model" : cleaned;
    }
}
