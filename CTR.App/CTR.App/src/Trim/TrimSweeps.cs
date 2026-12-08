// =============================================================================
// CTR.App — trim as hosted sweeps (Slab Edge / Fascia / Gutter) on model lines
// =============================================================================
// User decision 2026-10-09, after the beam route could not miter: "the type of
// element is not critical — the corners must miter and the element must stay
// editable". A hosted sweep is ONE element over a chain of connected
// references, and Revit miters every corner between its segments itself.
//
// Per run:
//   1. The planned pieces (room / profile side on the LEFT of each path, at
//      level + elevation, corners known from the planner's miters) are grouped
//      into CHAINS of pieces that meet end to start at a planned corner.
//   2. Each chain becomes model lines on a horizontal sketch plane — the
//      paths shifted by the dialog placement's offsets (Horz to the left /
//      into the room, Vert up), corner points re-intersected so the offset
//      chain stays connected — in the "CT-R Trim" line style.
//   3. One hosted sweep per chain over those lines: Slab Edge first, then
//      Fascia, then Gutter (whichever accepts the profile and model lines;
//      the first kind that works is used for the rest of the run). Types are
//      "CT-R Trim - <profile family> - <type> [- <material>]", duplicated from
//      any type of that kind in the project, profile + material set and
//      verified. A profile no kind accepts gets its Profile Usage switched to
//      Generic (EditFamily) and the run is retried once. Every trim type is put
//      in the "CT-R Trim" SUBCATEGORY (Floors › CT-R Trim for slab edges,
//      Roofs › CT-R Trim for fascias / gutters — a category itself can never
//      change), so Object Styles and V/G control trim apart from real slab
//      edges; a user-made subcategory someone picked for a type is kept.
//   4. Placement: the dialog's rotation / flip are mapped onto the sweep's
//      Angle and Horizontal / Vertical Flip. Revit's convention for a sweep on
//      a model line is not documented, so the FIRST sweep is calibrated: every
//      flip / angle-sign combination is tried and its measured cross-section
//      compared with the dialog's final profile; the best one is applied to
//      all, then each sweep is checked once more (side flip only).
//
// The model lines stay: they host the sweep, so moving / stretching a line
// moves the trim, and Revit's "Add/Remove Segments" edits a run. Sweeps carry
// Comments "CTR.TrimFamily.<mode> lines:<ids>" (Auto Trim's Replace finds
// them and their lines by it); lines carry "CTR.TrimLine.<sweep id>".
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using CTR.App.UI;

namespace CTR.App.Trim;

/// <summary>What one placement run needs (everything snapshotted by the caller).</summary>
public sealed class TrimSweepRequest
{
    public IList<WallTrimRecord>      Pieces          { get; init; } = new List<WallTrimRecord>();
    /// <summary>Final 2D profile (X into the room, Y up, feet) — what the sweeps are calibrated against.</summary>
    public IList<CurveLoop>           FinalLoops      { get; init; } = new List<CurveLoop>();
    public TrimFamily.SweepPlacement  Placement       { get; init; }
    public ElementId                  ProfileId       { get; init; } = ElementId.InvalidElementId;
    public ElementId                  MaterialId      { get; init; } = ElementId.InvalidElementId;
    public TrimMode                   Mode            { get; init; } = TrimMode.Base;
    public string                     TransactionName { get; init; } = "CT | Revit — Trim";
    /// <summary>Inside the transaction, before placing (Auto Trim's Replace). Returns a count for the report.</summary>
    public Func<Document, int>?       BeforePlace     { get; init; }
    /// <summary>Inside the transaction, after at least one sweep was placed (delete the user's sketch lines).</summary>
    public Action<Document, TrimSweepResult>? AfterPlace { get; init; }
}

public sealed class TrimSweepResult
{
    public List<ElementId> Sweeps    { get; } = new();
    public List<ElementId> HostLines { get; } = new();
    public List<string>    Failures  { get; } = new();
    public List<string>    Notes     { get; } = new();
    public double          TotalLength { get; set; }
    public int             Pieces    { get; set; }
    public int             Chains    { get; set; }
    public int             Replaced  { get; set; }
    /// <summary>"Slab Edge" / "Fascia" / "Gutter" — the kind the run used.</summary>
    public string?         Kind      { get; set; }
    /// <summary>No kind's type accepted the profile (the Profile Usage fallback applies).</summary>
    public bool            ProfileRefused { get; set; }
}

public static class TrimSweeps
{
    public const string LineStyleName   = "CT-R Trim";
    public const string TypePrefix      = "CT-R Trim";
    public const string SubcategoryName = "CT-R Trim";
    public const string LineTag         = "CTR.TrimLine";

    private enum Kind { SlabEdge, Fascia, Gutter }
    private static readonly Kind[] Kinds = { Kind.SlabEdge, Kind.Fascia, Kind.Gutter };

    private static string Label(Kind k) => k switch
    {
        Kind.SlabEdge => "Slab Edge",
        Kind.Fascia   => "Fascia",
        _             => "Gutter",
    };

    // =========================================================================
    // Entry point
    // =========================================================================

    /// <summary>
    /// Place the pieces as hosted sweeps in ONE transaction (call OUTSIDE any
    /// transaction — the Profile Usage fallback edits the profile family).
    /// Nothing is committed when no sweep could be placed.
    /// </summary>
    public static TrimSweepResult Run(Document doc, TrimSweepRequest req, StringBuilder log)
    {
        var r = RunOnce(doc, req, log);
        if (r.Sweeps.Count > 0 || !r.ProfileRefused) return r;

        // No kind accepted the profile: switch its usage to Generic and retry once.
        if (doc.GetElement(req.ProfileId) is not FamilySymbol profile) return r;
        if (!MakeProfileGeneric(doc, profile.Family, log, out string? why))
        {
            r.Failures.Add($"No Slab Edge, Fascia or Gutter type accepts the profile \"{profile.FamilyName} : {profile.Name}\", "
                         + "and its Profile Usage could not be switched to Generic"
                         + (why != null ? $" ({why})" : "") + ". Set Profile Usage to Generic in that profile family and retry.");
            return r;
        }
        var again = RunOnce(doc, req, log);
        again.Notes.Insert(0, $"The profile family \"{profile.FamilyName}\" had its Profile Usage switched to Generic so the trim could use it.");
        return again;
    }

    private static TrimSweepResult RunOnce(Document doc, TrimSweepRequest req, StringBuilder log)
    {
        var r = new TrimSweepResult { Pieces = req.Pieces.Count };
        if (doc.GetElement(req.ProfileId) is not FamilySymbol profile)
        {
            r.Failures.Add("The chosen profile no longer exists.");
            return r;
        }

        using var tx = new Transaction(doc, req.TransactionName);
        var fho = tx.GetFailureHandlingOptions();
        fho.SetFailuresPreprocessor(new WarningSwallower(log));
        fho.SetForcedModalHandling(false);
        tx.SetFailureHandlingOptions(fho);
        tx.Start();

        try
        {
            if (req.BeforePlace != null) r.Replaced = req.BeforePlace(doc);
            PlaceAll(doc, req, profile, r, log);
        }
        catch (Exception ex)
        {
            r.Failures.Add(ex.Message);
            log.AppendLine("  placement FAILED: " + ex);
            r.Sweeps.Clear();
        }

        if (r.Sweeps.Count == 0)
        {
            tx.RollBack();
            r.HostLines.Clear();
            r.TotalLength = 0;
            return r;
        }

        try { req.AfterPlace?.Invoke(doc, r); }
        catch (Exception ex) { r.Notes.Add(ex.Message); }

        if (tx.Commit() != TransactionStatus.Committed)
        {
            r.Failures.Add("Revit refused to commit the transaction.");
            r.Sweeps.Clear();
            r.HostLines.Clear();
            r.TotalLength = 0;
        }
        return r;
    }

    // =========================================================================
    // Placement
    // =========================================================================

    private static void PlaceAll(Document doc, TrimSweepRequest req, FamilySymbol profile, TrimSweepResult r, StringBuilder log)
    {
        var sp     = req.Placement;
        var want   = ProfileMath.BoundsOf(ProfileMath.Tessellate(req.FinalLoops));
        double reach = 2 * new[] { want.MinX, want.MaxX, want.MinY, want.MaxY }.Max(Math.Abs) + 0.25;
        var style  = LineStyle(doc, log);
        var chains = Chains(req.Pieces);
        r.Chains = chains.Count;
        log.AppendLine($"  {req.Pieces.Count} piece(s) in {chains.Count} run(s); placement {sp.Key}");

        var types   = new Dictionary<Kind, ElementType?>();
        var subs    = new Dictionary<Kind, Category?>();
        var typeSub = new Dictionary<Kind, SubResult>();
        int inSub   = 0;
        int kindAt = 0;
        bool anyTypeTookProfile = false;
        var planes = new Dictionary<long, SketchPlane>();
        var placed = new List<(HostedSweep sweep, WallTrimRecord probe)>();
        (bool h, bool v, double a) state = (sp.Flipped, false, sp.AngleRad);

        int n = 0;
        foreach (var (pieces, closed) in chains)
        {
            n++;
            var curves = OffsetChain(pieces.Select(p => p.Path).ToList(), closed, sp.Horz, sp.Vert);
            if (curves == null)
            {
                r.Failures.Add($"run {n}: the offset path collapsed (a piece shorter than the profile offset)");
                continue;
            }

            // Host lines on a horizontal plane at the run's height.
            double z = curves[0].GetEndPoint(0).Z;
            long zKey = (long)Math.Round(z * 1e5);
            if (!planes.TryGetValue(zKey, out var plane))
            {
                plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z)));
                planes[zKey] = plane;
            }
            var lines = new List<ModelCurve>();
            try
            {
                foreach (var c in curves)
                {
                    var mc = doc.Create.NewModelCurve(c, plane);
                    if (style != null) { try { mc.LineStyle = style; } catch { } }
                    lines.Add(mc);
                }
            }
            catch (Exception ex)
            {
                r.Failures.Add($"run {n}: its host lines could not be created — {ex.Message}");
                SafeDelete(doc, lines.Select(l => l.Id));
                continue;
            }
            doc.Regenerate();

            var refs = new ReferenceArray();
            foreach (var mc in lines) refs.Append(mc.GeometryCurve.Reference);

            // The first kind that accepts the profile AND model lines wins.
            HostedSweep? sweep = null;
            for (int k = kindAt; k < Kinds.Length && sweep == null; k++)
            {
                var kind = Kinds[k];
                if (!types.TryGetValue(kind, out var type))
                {
                    var sub = subs[kind] = TrimSubcategory(doc, kind, log);
                    type = EnsureType(doc, kind, profile, req.MaterialId, sub, log, out var ts);
                    types[kind] = type;
                    typeSub[kind] = ts;
                }
                if (type == null) continue;
                anyTypeTookProfile = true;
                try
                {
                    sweep = Create(doc, kind, type, refs);
                    if (sweep == null) log.AppendLine($"  {Label(kind)} on model lines: Revit returned nothing");
                    else
                    {
                        if (r.Kind == null) log.AppendLine($"  using {Label(kind)} (type \"{type.Name}\")");
                        kindAt = k;
                        r.Kind = Label(kind);

                        // The subcategory rides on the type; per sweep only when the type has no such parameter.
                        var ts = typeSub[kind];
                        if (ts == SubResult.NoParameter && subs[kind] is Category sc)
                        {
                            ts = AssignSubcategory(sweep, kind, sc);
                            log.AppendLine($"  sweep {sweep.Id}: subcategory {Describe(ts)}");
                        }
                        if (ts is SubResult.Done or SubResult.UserChoice) inSub++;
                    }
                }
                catch (Exception ex)
                {
                    log.AppendLine($"  {Label(kind)} on model lines refused: {ex.Message}");
                }
            }
            if (sweep == null)
            {
                r.Failures.Add($"run {n}: no Slab Edge, Fascia or Gutter could be placed on its lines");
                SafeDelete(doc, lines.Select(l => l.Id));
                continue;
            }

            Apply(sweep, state);
            try { sweep.HorizontalOffset = 0; sweep.VerticalOffset = 0; } catch { }
            string ids = string.Join(",", lines.Select(l => l.Id.Value));
            try { sweep.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"{TrimFamily.CommentsFor(req.Mode)} lines:{ids}"); } catch { }
            foreach (var mc in lines)
            {
                try { mc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"{LineTag}.{sweep.Id.Value}"); } catch { }
            }

            r.Sweeps.Add(sweep.Id);
            r.HostLines.AddRange(lines.Select(l => l.Id));
            r.TotalLength += pieces.Sum(p => p.Path.Length);
            placed.Add((sweep, pieces[0]));
        }
        r.ProfileRefused = r.Sweeps.Count == 0 && !anyTypeTookProfile;
        if (placed.Count == 0) return;
        if (inSub < r.Sweeps.Count)
            r.Notes.Add($"{r.Sweeps.Count - inSub} of {r.Sweeps.Count} trim run(s) could not be put in the \"{SubcategoryName}\" "
                      + $"subcategory and draw as ordinary {r.Kind}s (details in the trim log).");

        // ---- calibrate on the first sweep, apply to all, check each ------------
        doc.Regenerate();
        state = Calibrate(doc, placed[0].sweep, placed[0].probe.Path, want, reach, sp.AngleRad, log, r);
        foreach (var (s, _) in placed.Skip(1)) Apply(s, state);
        doc.Regenerate();
        foreach (var (s, probe) in placed.Skip(1)) CheckSide(doc, s, probe.Path, want, reach, log);
    }

    private static HostedSweep? Create(Document doc, Kind kind, ElementType type, ReferenceArray refs) => kind switch
    {
        Kind.SlabEdge => doc.Create.NewSlabEdge((SlabEdgeType)type, refs),
        Kind.Fascia   => doc.Create.NewFascia((FasciaType)type, refs),
        _             => doc.Create.NewGutter((GutterType)type, refs),
    };

    private static void Apply(HostedSweep s, (bool h, bool v, double a) st)
    {
        try { if (s.HorizontalFlipped != st.h) s.HorizontalFlip(); } catch { }
        try { if (s.VerticalFlipped   != st.v) s.VerticalFlip();   } catch { }
        try { s.Angle = Normalize(st.a); } catch { }
    }

    private static double Normalize(double a)
    {
        double two = 2 * Math.PI;
        a %= two;
        if (a < 0) a += two;
        return Math.Abs(a - two) < 1e-9 ? 0 : a;
    }

    /// <summary>Sum of the four extent differences (feet); infinity when nothing could be measured.</summary>
    private static double Error(Bounds2? g, string how, Bounds2 want)
    {
        if (g == null || how != "solids") return double.PositiveInfinity;
        var b = g.Value;
        return Math.Abs(b.MinX - want.MinX) + Math.Abs(b.MaxX - want.MaxX)
             + Math.Abs(b.MinY - want.MinY) + Math.Abs(b.MaxY - want.MaxY);
    }

    /// <summary>
    /// Try every flip / angle-sign combination on <paramref name="s"/>, keep
    /// the one whose measured section matches the dialog's final profile best.
    /// </summary>
    private static (bool h, bool v, double a) Calibrate(Document doc, HostedSweep s, Curve probe, Bounds2 want,
                                                        double reach, double angle, StringBuilder log, TrimSweepResult r)
    {
        var angles = Math.Abs(angle) < 1e-6 ? new[] { 0.0 } : new[] { angle, -angle };
        (bool h, bool v, double a) best = (false, false, angle);
        double bestErr = double.PositiveInfinity;
        log.AppendLine($"  calibration (want {TrimFamily.Inches(want)}):");
        foreach (bool h in new[] { false, true })
        foreach (bool v in new[] { false, true })
        foreach (double a in angles)
        {
            Apply(s, (h, v, a));
            try { doc.Regenerate(); } catch { }
            var g = TrimFamily.MeasureSection(s, probe, out string how, reach);
            double err = Error(g, how, want);
            log.AppendLine($"    H{(h ? 1 : 0)} V{(v ? 1 : 0)} A{a * 180 / Math.PI:0.##}: "
                         + (g == null ? "no geometry" : $"{TrimFamily.Inches(g.Value)} ({how})")
                         + (double.IsInfinity(err) ? "" : $", off by {err * 12:0.##}\""));
            if (err < bestErr) { bestErr = err; best = (h, v, a); }
        }
        Apply(s, best);
        try { doc.Regenerate(); } catch { }
        if (double.IsInfinity(bestErr))
        {
            log.AppendLine("  calibration: nothing measurable — default orientation kept");
            r.Notes.Add("The trim's orientation could not be measured; check that the profile sits on the room side.");
        }
        else
        {
            log.AppendLine($"  calibration: H{(best.h ? 1 : 0)} V{(best.v ? 1 : 0)} A{best.a * 180 / Math.PI:0.##}, off by {bestErr * 12:0.##}\"");
            if (bestErr > 0.5 / 12)
                r.Notes.Add($"The trim sits up to {bestErr * 12:0.#}\" away from the preview's placement; check the first run.");
        }
        return best;
    }

    /// <summary>One more look per sweep: when its section is off, try the side flip and keep the better.</summary>
    private static void CheckSide(Document doc, HostedSweep s, Curve probe, Bounds2 want, double reach, StringBuilder log)
    {
        var g = TrimFamily.MeasureSection(s, probe, out string how, reach);
        double err = Error(g, how, want);
        if (err <= 0.5 / 12 || double.IsInfinity(err)) return;
        try { s.HorizontalFlip(); doc.Regenerate(); } catch { return; }
        var g2 = TrimFamily.MeasureSection(s, probe, out string how2, reach);
        double err2 = Error(g2, how2, want);
        if (err2 < err)
        {
            log.AppendLine($"  sweep {s.Id}: side flipped (off by {err * 12:0.##}\" → {err2 * 12:0.##}\")");
            return;
        }
        try { s.HorizontalFlip(); doc.Regenerate(); } catch { }
        log.AppendLine($"  sweep {s.Id}: off by {err * 12:0.##}\" either way — left as calibrated");
    }

    // =========================================================================
    // Types
    // =========================================================================

    private static Type ClassOf(Kind k) => k switch
    {
        Kind.SlabEdge => typeof(SlabEdgeType),
        Kind.Fascia   => typeof(FasciaType),
        _             => typeof(GutterType),
    };

    private static string ProfileBipName(Kind k) => k switch
    {
        Kind.SlabEdge => "SLAB_EDGE_PROFILE_PARAM",
        Kind.Fascia   => "FASCIA_PROFILE_PARAM",
        _             => "GUTTER_PROFILE_PARAM",
    };

    /// <summary>
    /// The "CT-R Trim" type of <paramref name="kind"/> for this profile +
    /// material: reused by name, else duplicated from any type of that kind.
    /// Null (logged) when the project has no type of that kind or the type
    /// refuses the profile. The type goes in <paramref name="sub"/> (and so do
    /// earlier CT-R Trim types of that kind made before the subcategory
    /// existed). Inside a transaction.
    /// </summary>
    private static ElementType? EnsureType(Document doc, Kind kind, FamilySymbol profile, ElementId materialId,
                                           Category? sub, StringBuilder log, out SubResult subResult)
    {
        subResult = SubResult.NoParameter;
        var all = new FilteredElementCollector(doc).OfClass(ClassOf(kind)).Cast<ElementType>()
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (all.Count == 0)
        {
            log.AppendLine($"  {Label(kind)}: the project has no {Label(kind)} type to copy");
            return null;
        }

        string matName = materialId != ElementId.InvalidElementId ? doc.GetElement(materialId)?.Name ?? "" : "";
        string name = TypeSafe($"{TypePrefix} - {profile.FamilyName} - {profile.Name}" + (matName.Length > 0 ? $" - {matName}" : ""));
        var type = all.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
        bool fresh = false;
        if (type == null)
        {
            try { type = all[0].Duplicate(name); fresh = true; }
            catch (Exception ex)
            {
                log.AppendLine($"  {Label(kind)}: type \"{name}\" could not be made — {ex.Message}");
                return null;
            }
        }

        if (!SetProfile(type, kind, profile, log))
        {
            if (fresh) SafeDelete(doc, new[] { type.Id });
            return null;
        }
        SetMaterial(type, materialId, log);

        if (sub != null)
        {
            subResult = AssignSubcategory(type, kind, sub);
            log.AppendLine($"  type \"{type.Name}\": subcategory {Describe(subResult)}");
            if (subResult != SubResult.NoParameter)
            {
                foreach (var t in all.Where(t => t.Id != type.Id && t.Name.StartsWith(TypePrefix + " - ", StringComparison.Ordinal)))
                    AssignSubcategory(t, kind, sub);
            }
        }
        return type;
    }

    private static bool SetProfile(ElementType type, Kind kind, FamilySymbol profile, StringBuilder log)
    {
        var candidates = new List<Parameter>();
        if (Enum.TryParse(ProfileBipName(kind), out BuiltInParameter bip))
        {
            try { var p = type.get_Parameter(bip); if (p != null) candidates.Add(p); } catch { }
        }
        try { var p = type.LookupParameter("Profile"); if (p != null) candidates.Add(p); } catch { }

        foreach (var p in candidates)
        {
            try
            {
                if (p.StorageType != StorageType.ElementId || p.IsReadOnly) continue;
                p.Set(profile.Id);
                if (p.AsElementId() == profile.Id) return true;
            }
            catch (Exception ex)
            {
                log.AppendLine($"  {Label(kind)}: profile refused — {ex.Message}");
                return false;
            }
        }
        log.AppendLine($"  {Label(kind)}: the type would not take the profile \"{profile.FamilyName} : {profile.Name}\"");
        return false;
    }

    private static void SetMaterial(ElementType type, ElementId materialId, StringBuilder log)
    {
        Parameter? p = null;
        try { p = type.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM); } catch { }
        try { p ??= type.LookupParameter("Material"); } catch { }
        if (p == null || p.IsReadOnly || p.StorageType != StorageType.ElementId)
        {
            log.AppendLine("  material: the type has no material parameter");
            return;
        }
        try { p.Set(materialId); }
        catch (Exception ex) { log.AppendLine("  material not set: " + ex.Message); }
    }

    // =========================================================================
    // Subcategory
    // =========================================================================

    private enum SubResult { Done, UserChoice, NoParameter, Refused }

    /// <summary>Slab edges are a subcategory of Floors; fascias and gutters of Roofs.</summary>
    private static BuiltInCategory SubParent(Kind k) => k == Kind.SlabEdge ? BuiltInCategory.OST_Floors : BuiltInCategory.OST_Roofs;

    /// <summary>"Subcategory of Floors" / "Subcategory of Roofs".</summary>
    private static BuiltInParameter SubParam(Kind k) => k == Kind.SlabEdge
        ? BuiltInParameter.SWEEP_BASE_FLOOR_SUBCATEGORY_ID
        : BuiltInParameter.SWEEP_BASE_ROOF_SUBCATEGORY_ID;

    private static BuiltInCategory OwnCategory(Kind k) => k switch
    {
        Kind.SlabEdge => BuiltInCategory.OST_EdgeSlab,
        Kind.Fascia   => BuiltInCategory.OST_Fascia,
        _             => BuiltInCategory.OST_Gutter,
    };

    private static string Describe(SubResult s) => s switch
    {
        SubResult.Done        => $"\"{SubcategoryName}\"",
        SubResult.UserChoice  => "kept (already in another user-made subcategory)",
        SubResult.NoParameter => "parameter not on this element",
        _                     => "refused by Revit",
    };

    /// <summary>
    /// The "CT-R Trim" subcategory of Floors (slab edges) or Roofs (fascias,
    /// gutters), made on first use with the look of the kind's own category
    /// so new trim draws as it did before. Null (logged) when Revit refuses it.
    /// </summary>
    private static Category? TrimSubcategory(Document doc, Kind kind, StringBuilder log)
    {
        try
        {
            var cats   = doc.Settings.Categories;
            var parent = cats.get_Item(SubParent(kind));
            if (parent == null) return null;
            if (parent.SubCategories.Contains(SubcategoryName)) return parent.SubCategories.get_Item(SubcategoryName);
            if (!parent.CanAddSubcategory)
            {
                log.AppendLine($"  subcategory: {parent.Name} does not take new subcategories");
                return null;
            }
            var sub = cats.NewSubcategory(parent, SubcategoryName);
            Category? own = null;
            try { own = cats.get_Item(OwnCategory(kind)); } catch { }
            if (own != null) CopyLook(own, sub);
            log.AppendLine($"  subcategory \"{parent.Name} › {SubcategoryName}\" created"
                         + (own != null ? $" (look copied from {own.Name})" : ""));
            return sub;
        }
        catch (Exception ex)
        {
            log.AppendLine($"  subcategory \"{SubcategoryName}\" not available: {ex.Message}");
            return null;
        }
    }

    private static void CopyLook(Category from, Category to)
    {
        foreach (var gst in new[] { GraphicsStyleType.Projection, GraphicsStyleType.Cut })
        {
            try { int? w = from.GetLineWeight(gst); if (w.HasValue) to.SetLineWeight(w.Value, gst); } catch { }
            try
            {
                var lp = from.GetLinePatternId(gst);
                if (lp != null && lp != ElementId.InvalidElementId) to.SetLinePatternId(lp, gst);
            }
            catch { }
        }
        try { to.LineColor = from.LineColor; } catch { }
        try { if (from.Material != null) to.Material = from.Material; } catch { }
    }

    /// <summary>
    /// Put <paramref name="e"/> (a trim type, or a sweep when the parameter is
    /// per instance) in <paramref name="sub"/> — unless it already sits in
    /// another USER-MADE subcategory of the same parent: someone chose that.
    /// </summary>
    private static SubResult AssignSubcategory(Element e, Kind kind, Category sub)
    {
        Parameter? p = null;
        try { p = e.get_Parameter(SubParam(kind)); } catch { }
        if (p == null || p.StorageType != StorageType.ElementId) return SubResult.NoParameter;

        var cur = p.AsElementId();
        if (cur == sub.Id) return SubResult.Done;
        if (cur != null && cur != ElementId.InvalidElementId)
        {
            var c = Category.GetCategory(e.Document, cur);
            if (c?.Parent != null && c.Parent.Id == sub.Parent?.Id && c.BuiltInCategory == BuiltInCategory.INVALID)
                return SubResult.UserChoice;
        }
        if (p.IsReadOnly) return SubResult.Refused;
        try { p.Set(sub.Id); } catch { return SubResult.Refused; }
        return p.AsElementId() == sub.Id ? SubResult.Done : SubResult.Refused;
    }

    /// <summary>Characters Revit does not allow in element names, replaced by "-".</summary>
    private static string TypeSafe(string s)
    {
        const string bad = "\\:{}[]|;<>?`~";
        return new string(s.Select(ch => bad.IndexOf(ch) >= 0 ? '-' : ch).ToArray()).Trim();
    }

    /// <summary>
    /// Switch a profile family's Profile Usage to Generic (EditFamily →
    /// FAM_PROFILE_USAGE → LoadFamily). OUTSIDE any transaction.
    /// </summary>
    private static bool MakeProfileGeneric(Document doc, Family family, StringBuilder log, out string? why)
    {
        why = null;
        Document? fd = null;
        try
        {
            fd = doc.EditFamily(family);
            using (var t = new Transaction(fd, "Profile usage → Generic"))
            {
                t.Start();
                var p = fd.OwnerFamily?.get_Parameter(BuiltInParameter.FAM_PROFILE_USAGE);
                if (p == null || p.IsReadOnly || p.StorageType != StorageType.Integer)
                {
                    why = "the family has no editable Profile Usage";
                    t.RollBack();
                    return false;
                }
                string before = p.AsValueString() ?? p.AsInteger().ToString();
                bool ok = false;

                // The API enum's value first, then every small integer until the
                // parameter reads "Generic" (the enum is not documented as the
                // parameter's storage).
                var enumType = typeof(Element).Assembly.GetType("Autodesk.Revit.DB.ProfileFamilyUsage");
                if (enumType != null && Enum.TryParse(enumType, "Generic", true, out object? val) && val != null)
                {
                    try { p.Set(Convert.ToInt32(val)); ok = IsGeneric(p); } catch { }
                }
                for (int i = 0; !ok && i < 32; i++)
                {
                    try { p.Set(i); ok = IsGeneric(p); } catch { }
                }
                if (!ok)
                {
                    why = "no value of Profile Usage reads Generic";
                    t.RollBack();
                    return false;
                }
                t.Commit();
                log.AppendLine($"  profile \"{family.Name}\": Profile Usage {before} → Generic");
            }
            fd.LoadFamily(doc, new OverwriteFamilyLoadOptions());
            return true;
        }
        catch (Exception ex)
        {
            why = ex.Message;
            log.AppendLine("  profile usage change FAILED: " + ex.Message);
            return false;
        }
        finally
        {
            try { fd?.Close(false); } catch { }
        }
    }

    private static bool IsGeneric(Parameter p)
    {
        string s = (p.AsValueString() ?? "").Trim().Trim('<', '>').Trim();
        return string.Equals(s, "Generic", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Chains and host lines
    // =========================================================================

    /// <summary>
    /// Pieces that meet end to start at a planned corner (both ends mitered by
    /// the planner, points within 1/8") form one chain; a chain whose last
    /// piece meets its first is closed. Every piece lands in exactly one chain.
    /// </summary>
    internal static List<(List<WallTrimRecord> pieces, bool closed)> Chains(IList<WallTrimRecord> recs)
    {
        const double tol = 1.0 / 12 / 8;
        var next    = new Dictionary<WallTrimRecord, WallTrimRecord>();
        var hasPrev = new HashSet<WallTrimRecord>();
        foreach (var a in recs)
        {
            if (a.SquareEnd || a.EndMiter == null) continue;
            var p = a.Path.GetEndPoint(1);
            foreach (var b in recs)
            {
                if (ReferenceEquals(a, b) || b.SquareStart || b.StartMiter == null || hasPrev.Contains(b)) continue;
                var q = b.Path.GetEndPoint(0);
                if (Math.Abs(p.X - q.X) > tol || Math.Abs(p.Y - q.Y) > tol || Math.Abs(p.Z - q.Z) > 0.05) continue;
                next[a] = b;
                hasPrev.Add(b);
                break;
            }
        }

        var seen   = new HashSet<WallTrimRecord>();
        var chains = new List<(List<WallTrimRecord>, bool)>();
        void Walk(WallTrimRecord start)
        {
            var list = new List<WallTrimRecord>();
            bool closed = false;
            var cur = start;
            while (seen.Add(cur))
            {
                list.Add(cur);
                if (!next.TryGetValue(cur, out var nx)) break;
                if (ReferenceEquals(nx, start)) { closed = true; break; }
                cur = nx;
            }
            if (list.Count > 0) chains.Add((list, closed));
        }
        foreach (var r in recs) if (!hasPrev.Contains(r) && !seen.Contains(r)) Walk(r);
        foreach (var r in recs) if (!seen.Contains(r)) Walk(r);   // closed loops
        return chains;
    }

    /// <summary>
    /// The chain's paths shifted <paramref name="horz"/> to the LEFT (into the
    /// room) and <paramref name="vert"/> up, with each shared corner moved to
    /// where the shifted neighbours meet so the chain stays connected. Null
    /// when a piece collapses (shorter than the offset).
    /// </summary>
    internal static List<Curve>? OffsetChain(List<Curve> src, bool closed, double horz, double vert)
    {
        var lift = Transform.CreateTranslation(new XYZ(0, 0, vert));
        var off = new List<Curve>();
        foreach (var c in src)
        {
            var o = Math.Abs(horz) < 1e-9 ? c : OffsetLeft(c, horz);
            if (o == null) return null;
            off.Add(Math.Abs(vert) < 1e-9 ? o : o.CreateTransformed(lift));
        }
        if (Math.Abs(horz) < 1e-9) return off;

        int n = off.Count;
        var starts = off.Select(c => c.GetEndPoint(0)).ToArray();
        var ends   = off.Select(c => c.GetEndPoint(1)).ToArray();
        int joints = closed ? n : n - 1;
        for (int i = 0; i < joints; i++)
        {
            int j = (i + 1) % n;
            var near = (ends[i] + starts[j]) / 2;
            var p = Meet(off[i], off[j], near) ?? near;
            ends[i] = p;
            starts[j] = p;
        }

        var result = new List<Curve>();
        for (int i = 0; i < n; i++)
        {
            var c = Rebuild(off[i], starts[i], ends[i]);
            if (c == null) return null;
            result.Add(c);
        }
        return result;
    }

    private static Curve? OffsetLeft(Curve c, double d)
    {
        try
        {
            var mid  = c.Evaluate(0.5, true);
            var tan  = c.ComputeDerivatives(0.5, true).BasisX;
            var t    = new XYZ(tan.X, tan.Y, 0).Normalize();
            var left = XYZ.BasisZ.CrossProduct(t);
            if (c is Line) return c.CreateTransformed(Transform.CreateTranslation(left * d));
            double ad = Math.Abs(d);
            var a = c.CreateOffset(ad, XYZ.BasisZ);
            var b = c.CreateOffset(ad, -XYZ.BasisZ);
            var want = mid + left * d;
            return a.Evaluate(0.5, true).DistanceTo(want) <= b.Evaluate(0.5, true).DistanceTo(want) ? a : b;
        }
        catch { return null; }
    }

    private static XYZ? Meet(Curve a, Curve b, XYZ near)
    {
        try
        {
            var ua = a.Clone(); ua.MakeUnbound();
            var ub = b.Clone(); ub.MakeUnbound();
            var res = ua.Intersect(ub, out IntersectionResultArray arr);
            if (res != SetComparisonResult.Overlap || arr == null || arr.IsEmpty) return null;
            XYZ? best = null;
            double bd = double.MaxValue;
            foreach (IntersectionResult o in arr)
            {
                double d = o.XYZPoint.DistanceTo(near);
                if (d < bd) { bd = d; best = o.XYZPoint; }
            }
            return best;
        }
        catch { return null; }
    }

    private static Curve? Rebuild(Curve c, XYZ s, XYZ e)
    {
        if (s.DistanceTo(e) < 1.0 / 12 / 16) return null;
        try
        {
            if (c is Arc)
                return Arc.Create(s, e, c.Evaluate(0.5, true));
            var d0 = c.GetEndPoint(1) - c.GetEndPoint(0);
            if ((e - s).DotProduct(d0) <= 0) return null;   // the corner moved past the other end
            return Line.CreateBound(s, e);
        }
        catch { return null; }
    }

    /// <summary>The "CT-R Trim" subcategory of Lines (made on first use), so the host lines can be hidden by style.</summary>
    private static GraphicsStyle? LineStyle(Document doc, StringBuilder log)
    {
        try
        {
            var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            Category sub = lines.SubCategories.Contains(LineStyleName)
                ? lines.SubCategories.get_Item(LineStyleName)
                : doc.Settings.Categories.NewSubcategory(lines, LineStyleName);
            return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
        }
        catch (Exception ex)
        {
            log.AppendLine("  line style \"" + LineStyleName + "\" not available: " + ex.Message);
            return null;
        }
    }

    private static void SafeDelete(Document doc, IEnumerable<ElementId> ids)
    {
        var list = ids.Where(id => id != ElementId.InvalidElementId && doc.GetElement(id) != null).ToList();
        if (list.Count == 0) return;
        try { doc.Delete(list); } catch { }
    }

    /// <summary>Swallows warnings but writes them to the log.</summary>
    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        private readonly StringBuilder _log;
        public WarningSwallower(StringBuilder log) { _log = log; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            foreach (var f in accessor.GetFailureMessages())
            {
                _log.AppendLine($"  Revit {f.GetSeverity()}: {f.GetDescriptionText()}");
                if (f.GetSeverity() == FailureSeverity.Warning) accessor.DeleteWarning(f);
            }
            return FailureProcessingResult.Continue;
        }
    }
}
