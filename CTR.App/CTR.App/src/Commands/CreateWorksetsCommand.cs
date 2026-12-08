// =============================================================================
// CTR.App — Create Worksets
// =============================================================================
// One-shot autofill of the office-standard worksets into the active project.
// The list of names lives in Worksets.json under the shared library's
// _RevitStandards folder (defaults built in — see WorksetStandards) and is
// edited in Settings → Project Standards → Worksets.
//
// Behaviour:
//   • Not workshared yet → offers to enable worksharing first (Revit creates
//     its default "Shared Levels and Grids" + "Workset1" when it does).
//   • Creates only the names that don't already exist (case-insensitive), in
//     list order, in a single transaction — existing worksets are never
//     renamed or removed, so re-running is always safe.
//   • Results (created / already present / failed) render in a TaskDialog.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DockablePanes;
using CTR.App.Worksets;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class CreateWorksetsCommand : IExternalCommand
{
    private const string DialogTitle = "Worksets";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }
        if (doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Worksets apply to projects, not family documents.");
            return Result.Cancelled;
        }

        var names = WorksetStandards.Load(FamilyBrowserConfig.GetLibraryPath());
        if (names.Count == 0)
        {
            TaskDialog.Show(DialogTitle,
                "The standard workset list is empty.\n\n"
              + "Add workset names in Settings → Project Standards → Worksets.");
            return Result.Cancelled;
        }

        // ---- Worksharing guard ------------------------------------------------
        if (!doc.IsWorkshared)
        {
            if (!doc.CanEnableWorksharing())
            {
                TaskDialog.Show(DialogTitle,
                    "Worksharing can't be enabled for this document, so no "
                  + "worksets can be created.");
                return Result.Cancelled;
            }

            var ask = new TaskDialog(DialogTitle)
            {
                MainInstruction = "Enable worksharing?",
                MainContent =
                    "Worksets require a workshared project, and this project is "
                  + "not workshared yet.\n\n"
                  + "Enable worksharing now? Revit creates its default 'Shared "
                  + "Levels and Grids' and 'Workset1' worksets, then the "
                  + $"standard worksets are added:\n\n{string.Join(", ", names)}",
                CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
                DefaultButton = TaskDialogResult.Yes,
            };
            if (ask.Show() != TaskDialogResult.Yes)
                return Result.Cancelled;

            try
            {
                // Must run OUTSIDE any transaction.
                doc.EnableWorksharing("Shared Levels and Grids", "Workset1");
            }
            catch (Exception ex)
            {
                TaskDialog.Show(DialogTitle, "Could not enable worksharing:\n\n" + ex.Message);
                return Result.Failed;
            }
        }

        // ---- Create missing worksets ------------------------------------------
        var existing = new FilteredWorksetCollector(doc)
            .OfKind(WorksetKind.UserWorkset)
            .Select(w => w.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var created = new List<string>();
        var skipped = new List<string>();
        var failed  = new List<string>();

        using (var tx = new Transaction(doc, "Create Standard Worksets"))
        {
            tx.Start();

            foreach (var raw in names)
            {
                string name = raw.Trim();
                if (name.Length == 0) continue;

                // IsWorksetNameUnique also catches non-user worksets (view /
                // family worksets etc.) the collector above doesn't list.
                if (existing.Contains(name) || !WorksetTable.IsWorksetNameUnique(doc, name))
                {
                    skipped.Add(name);
                    continue;
                }

                try
                {
                    Workset.Create(doc, name);
                    existing.Add(name);
                    created.Add(name);
                }
                catch (Exception ex)
                {
                    failed.Add($"{name} — {ex.Message}");
                }
            }

            tx.Commit();
        }

        ShowReport(created, skipped, failed);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Reporting
    // -------------------------------------------------------------------------

    private static void ShowReport(List<string> created, List<string> skipped, List<string> failed)
    {
        var content = new StringBuilder();
        if (created.Count > 0)
            content.AppendLine("Created: " + string.Join(", ", created));
        if (skipped.Count > 0)
            content.AppendLine($"Already present (skipped): {skipped.Count}");
        if (failed.Count > 0)
            content.AppendLine($"Failed: {failed.Count}");
        if (created.Count == 0 && failed.Count == 0)
            content.AppendLine("Every standard workset already exists — nothing to do.");

        var td = new TaskDialog(DialogTitle)
        {
            MainInstruction = $"Created {created.Count} workset(s).",
            MainContent     = content.ToString().TrimEnd(),
            CommonButtons   = TaskDialogCommonButtons.Close,
            DefaultButton   = TaskDialogResult.Close,
        };

        var expanded = new StringBuilder();
        if (skipped.Count > 0)
            expanded.AppendLine("Already present:\n  • " + string.Join("\n  • ", skipped));
        if (failed.Count > 0)
            expanded.AppendLine("Failed:\n  • " + string.Join("\n  • ", failed));
        if (expanded.Length > 0)
            td.ExpandedContent = expanded.ToString().TrimEnd();

        td.Show();
    }
}
