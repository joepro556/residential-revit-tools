// =============================================================================
// CTR.App — 3D Wiring parameters
// =============================================================================
// Every conduit piece and bend 3D Wiring draws — and the Conduit Run Revit
// forms from them — carries these shared INSTANCE parameters, so schedules can
// list and total the wiring per circuit:
//
//   Wire.Circuit  (Text)    the circuit ("<panel>-<number>")
//   Wire.Panel    (Text)    the panel's name
//   Wire.Run      (Text)    "Device" (device to device) or "Homerun"
//   Wire.Route    (Text)    In wall / Around corner / Above ceiling / Below floor / Between floors / Drawn
//   Wire.From     (Text)    the device the run starts at
//   Wire.To       (Text)    the device (or panel) it ends at
//   Wire.Edited   (Yes/No)  keep this run when 3D Wiring runs again (set on runs
//                           drawn from lines; tick it on any piece of a run you
//                           changed by hand to keep it too)
//
// LENGTHS are Revit's own and stay right while the conduit is edited: each
// piece's Length, and the Conduit Run's Length (a Conduit Runs schedule
// filtered / grouped by Wire.Circuit). Wire.Length (GUID …6e40) belonged to the
// earlier solid cables and is no longer written.
//
// Bound to Conduits, Conduit Fittings and (when Revit allows it) Conduit Runs.
// SIDE EFFECT: the parameters also show, empty, on other conduit in the model.
// Definitions carry FIXED GUIDs and live in the add-in's own shared parameter
// file, the same mechanism as Wall Trim / Crown Molding.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.App.Trim;

namespace CTR.App.Wiring;

internal sealed record CableMeta(string Circuit, string Panel, string Run, string Route, string From, string To);

internal static class WiringParameters
{
    public const string CircuitName = "Wire.Circuit";
    public const string PanelName   = "Wire.Panel";
    public const string RunName     = "Wire.Run";
    public const string RouteName   = "Wire.Route";
    public const string FromName    = "Wire.From";
    public const string ToName      = "Wire.To";
    public const string EditedName  = "Wire.Edited";

    /// <summary>NEVER change: identity of the shared parameters across projects (…6e40 = the retired Wire.Length).</summary>
    public static readonly Guid CircuitGuid = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e41");
    public static readonly Guid PanelGuid   = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e42");
    public static readonly Guid RunGuid     = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e43");
    public static readonly Guid RouteGuid   = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e44");
    public static readonly Guid FromGuid    = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e45");
    public static readonly Guid ToGuid      = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e46");
    public static readonly Guid EditedGuid  = new("3f6a1c52-8e0d-4b7a-9c3e-5a2d7f1b6e47");

    /// <summary>Bind them to the conduit categories (inside a transaction). Null on success, else an error.</summary>
    public static string? EnsureBindings(Document doc)
    {
        var cats = new List<BuiltInCategory> { BuiltInCategory.OST_Conduit, BuiltInCategory.OST_ConduitFitting };
        try
        {
            if (doc.Settings.Categories.get_Item(BuiltInCategory.OST_ConduitRun)?.AllowsBoundParameters == true)
                cats.Add(BuiltInCategory.OST_ConduitRun);
        }
        catch { /* runs just don't carry them */ }

        foreach (var cat in cats)
        {
            string? error = Bind(doc, cat);
            if (error != null) return error;
        }
        return null;
    }

    private static string? Bind(Document doc, BuiltInCategory category)
    {
        var group = GroupTypeId.ElectricalCircuiting;
        return WallTrimParameters.EnsureBinding(doc, category, CircuitName, CircuitGuid, SpecTypeId.String.Text, group,
                   "Circuit the wiring belongs to.")
            ?? WallTrimParameters.EnsureBinding(doc, category, PanelName, PanelGuid, SpecTypeId.String.Text, group,
                   "Panel the circuit is fed from.")
            ?? WallTrimParameters.EnsureBinding(doc, category, RunName, RunGuid, SpecTypeId.String.Text, group,
                   "Device (device to device) or Homerun (to the panel).")
            ?? WallTrimParameters.EnsureBinding(doc, category, RouteName, RouteGuid, SpecTypeId.String.Text, group,
                   "How the run goes: in wall, around a corner, above the ceiling, below the floor, drawn.")
            ?? WallTrimParameters.EnsureBinding(doc, category, FromName, FromGuid, SpecTypeId.String.Text, group,
                   "Device the run starts at.")
            ?? WallTrimParameters.EnsureBinding(doc, category, ToName, ToGuid, SpecTypeId.String.Text, group,
                   "Device or panel the run ends at.")
            ?? WallTrimParameters.EnsureBinding(doc, category, EditedName, EditedGuid, SpecTypeId.Boolean.YesNo, group,
                   "Keep this run when 3D Wiring runs again (drawn from lines, or changed by hand).");
    }

    /// <summary>Write the run's values onto a piece (inside a transaction; each best-effort).</summary>
    public static void Write(Element el, CableMeta meta, bool? edited)
    {
        if (edited.HasValue) SetInt(el, EditedGuid, edited.Value ? 1 : 0);
        Set(el, CircuitGuid, meta.Circuit);
        Set(el, PanelGuid, meta.Panel);
        Set(el, RunGuid, meta.Run);
        Set(el, RouteGuid, meta.Route);
        Set(el, FromGuid, meta.From);
        Set(el, ToGuid, meta.To);
    }

    /// <summary>Wire.Edited on a piece: true / false, or null when the parameter isn't there.</summary>
    public static bool? Edited(Element el)
    {
        try
        {
            var p = el.get_Parameter(EditedGuid);
            return p != null && p.StorageType == StorageType.Integer && p.HasValue ? p.AsInteger() == 1 : null;
        }
        catch { return null; }
    }

    private static void SetInt(Element el, Guid guid, int value)
    {
        try
        {
            var p = el.get_Parameter(guid);
            if (p != null && !p.IsReadOnly && p.StorageType == StorageType.Integer) p.Set(value);
        }
        catch { /* best effort */ }
    }

    private static void Set(Element el, Guid guid, string value)
    {
        try
        {
            var p = el.get_Parameter(guid);
            if (p != null && !p.IsReadOnly && p.StorageType == StorageType.String) p.Set(value);
        }
        catch { /* best effort */ }
    }
}
