// =============================================================================
// CTR.App — 3D Wiring (phase 2)
// =============================================================================
// Draws each circuit's wiring as conduit runs from how Revit's wires connect
// its devices (Wiring/*.cs):
//
//   1. Read the model exactly like the Circuit Report (CircuitReportBuilder.Run):
//      circuits, wire links, homerun devices, box heights (Device.Elevation),
//      the wall each box is in — and the project's conduit types and sizes
//      (ConduitCatalog).
//   2. Wiring3DDialog: tick circuits (unroutable ones greyed with the reason),
//      routing options, the conduit type + size, or remove every run drawn.
//   3. WiringRun: WiringPlanReader → WireRouter (the rules, jogs straightened,
//      crossings stacked) → ConduitBuilder — each cable one run of connected
//      conduit pieces and bends, in ONE transaction; the ticked circuits'
//      previous runs are replaced except those kept by Wire.Edited (drawn from
//      lines, or ticked by hand). From then on the runs are edited with
//      Revit's own conduit tools.
//   4. The new runs are selected and a results dialog lists lengths by
//      circuit and anything that couldn't be routed or bent.
// =============================================================================

using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Trim;
using CTR.App.UI;
using CTR.App.Wiring;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class Wiring3DCommand : IExternalCommand
{
    private const string DialogTitle = "3D Wiring";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData.Application.ActiveUIDocument);
        }
        catch (Exception ex)
        {
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "3D Wiring failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(UIDocument? uidoc)
    {
        var doc = uidoc?.Document;
        if (uidoc == null || doc == null)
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
                "This model has no electrical circuits. Circuit the devices to a panel and draw their wires "
              + "(with a homerun arrow on each circuit), then run 3D Wiring.");
            return Result.Cancelled;
        }

        // ---- Read the model (same pass as the Circuit Report) ----------------------------
        var (scene, _) = CircuitReportBuilder.Run(doc, new CircuitReportSummary());
        var circuits = scene.CircuitInfos.Values
            .OrderBy(c => c.Label, NaturalComparer.Instance)
            .ToList();

        var items = circuits.Select(c => new Wiring3DDialog.CircuitItem(
                c.Id, Display(c), ToolTip(c), IsRoutable(c)))
            .ToList();

        // ---- Options -------------------------------------------------------------------------
        var settings = Wiring3DSettings.Load();
        var types = ConduitCatalog.Read(doc);
        int existing = ConduitBuilder.Existing(doc).Count + ConduitBuilder.Legacy(doc).Count;
        var dlg = new Wiring3DDialog(doc, items, settings, types, existing);
        if (dlg.ShowAsRevitDialog() != true) return Result.Cancelled;

        if (dlg.RemoveAllRequested)
            return RemoveAll(doc);

        settings.Save();
        var spec = ConduitCatalog.Resolve(types, settings.ConduitType, settings.ConduitSize);
        if (spec == null)
        {
            TaskDialog.Show(DialogTitle, "This project has no conduit type with a bend. Transfer conduit types from "
                                       + "an electrical template (Manage → Transfer Project Standards → Conduit Types).");
            return Result.Cancelled;
        }
        var selected = dlg.SelectedCircuits.ToHashSet();
        var chosen = circuits.Where(c => selected.Contains(c.Id)).ToList();

        var res = WiringRun.Draw(doc, scene, chosen, settings, spec, settings.Replace);

        try { if (res.Created.Count > 0) uidoc.Selection.SetElementIds(res.Created); } catch { /* a nicety */ }
        ShowResults(doc, circuits, res);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Remove
    // -------------------------------------------------------------------------

    private static Result RemoveAll(Document doc)
    {
        var runs = ConduitBuilder.Existing(doc);
        var legacy = ConduitBuilder.Legacy(doc);
        using (var t = new Transaction(doc, "CT | Revit — Remove 3D Wiring"))
        {
            t.Start();
            ConduitBuilder.Delete(doc, runs.SelectMany(r => r.Ids));
            ConduitBuilder.Delete(doc, legacy);
            t.Commit();
        }
        TaskDialog.Show(DialogTitle, $"Removed {runs.Count + legacy.Count} run(s).");
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Dialog rows
    // -------------------------------------------------------------------------

    private static bool IsRoutable(CircuitReportBuilder.CircuitInfo c)
        => c.PanelId >= 0 && (c.Topo.Links.Count > 0 || c.Topo.Homeruns.Count > 0);

    private static string Display(CircuitReportBuilder.CircuitInfo c)
    {
        string load = string.IsNullOrWhiteSpace(c.LoadName) ? "" : $"   {c.LoadName}";
        string state = c.Status switch
        {
            "ready"      => "",
            "incomplete" => "   (incomplete — see Circuit Report)",
            "noHomerun"  => "   (no homerun arrow — homerun not drawn)",
            "noWires"    => "   (no wires drawn)",
            "noPanel"    => "   (no panel)",
            "empty"      => "   (no devices)",
            _            => $"   ({c.Status})",
        };
        return $"{c.Label}{load} · {c.Devices} device(s){state}";
    }

    private static string ToolTip(CircuitReportBuilder.CircuitInfo c)
        => $"{c.Topo.Links.Count} device-to-device cable(s), {c.Topo.Homeruns.Count} homerun(s)";

    // -------------------------------------------------------------------------
    // Results
    // -------------------------------------------------------------------------

    private static void ShowResults(Document doc, List<CircuitReportBuilder.CircuitInfo> circuits, WiringRunResult res)
    {
        var main = new StringBuilder();
        string conduit = res.Conduit != null ? $"{res.Conduit.SizeLabel} {res.Conduit.TypeName}" : "conduit";
        main.AppendLine($"{res.Runs} run(s) of {conduit} in {res.PerCircuit.Count} circuit(s): "
                      + $"{res.Runs - res.Homeruns} device to device, {res.Homeruns} homerun(s).");
        main.AppendLine($"Total length: {LengthText.Format(doc, res.Total)}");
        main.AppendLine();
        main.AppendLine("Routes: " + string.Join(", ", res.ByRoute.OrderBy(kv => kv.Key)
            .Select(kv => $"{WiringRun.RouteText(kv.Key).ToLowerInvariant()} {kv.Value}")));
        if (res.Straightened > 0)
            main.AppendLine($"Straightened {res.Straightened} jog(s) too short for two bends.");
        if (res.Raised > 0)
            main.AppendLine($"Raised {res.Raised} run(s) where they cross others (up to {res.MaxTier} × "
                          + $"{LengthText.Format(doc, res.TierStep)}).");
        if (res.OpenBends > 0)
            main.AppendLine($"{res.OpenBends} of {res.Bends + res.OpenBends} bend(s) didn't fit and were left open — "
                          + "see below; join those pieces with Revit's conduit tools.");
        if (res.Removed > 0) main.AppendLine($"Replaced {res.Removed} run(s) drawn earlier.");
        if (res.Kept > 0) main.AppendLine($"Kept {res.Kept} run(s) marked Wire.Edited (drawn from lines or changed by hand).");
        if (res.Failed > 0) main.AppendLine($"{res.Failed} run(s) could not be drawn — see below.");
        main.AppendLine();
        main.Append("Edit the runs with Revit's own tools — move a piece and its bends follow. "
                  + "Lengths: a Conduit Runs schedule by Wire.Circuit (Wire.Run / Wire.From / Wire.To are on every piece too).");

        var expanded = new StringBuilder();
        foreach (var c in circuits.Where(c => res.PerCircuit.ContainsKey(c.Id)))
        {
            var (count, length) = res.PerCircuit[c.Id];
            expanded.AppendLine($"{c.Label}: {count} run(s), {LengthText.Format(doc, length)}");
        }
        if (res.Notes.Count > 0)
        {
            expanded.AppendLine();
            foreach (var n in res.Notes.Take(40)) expanded.AppendLine("• " + n);
            if (res.Notes.Count > 40) expanded.AppendLine($"…and {res.Notes.Count - 40} more.");
        }

        new TaskDialog(DialogTitle)
        {
            MainInstruction = res.Runs > 0 ? "3D wiring drawn" : "No runs were drawn",
            MainContent     = main.ToString(),
            ExpandedContent = expanded.ToString(),
        }.Show();
    }

    /// <summary>"…-2" before "…-10".</summary>
    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            x ??= ""; y ??= "";
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    int si = i, sj = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;
                    var a = x[si..i].TrimStart('0');
                    var b = y[sj..j].TrimStart('0');
                    int c = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
                    if (c != 0) return c;
                }
                else
                {
                    int c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            return (x.Length - i).CompareTo(y.Length - j);
        }
    }
}
