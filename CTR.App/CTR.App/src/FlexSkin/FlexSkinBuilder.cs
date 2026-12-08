// =============================================================================
// CTR.App — Flex Duct Skin builder (the Revit side)
// =============================================================================
// One DirectShape per flex duct, keyed to the duct by ApplicationDataId
// "FlexSkin|<flex UniqueId>", holding:
//
//   • the PLEATED SKIN — FlexSkinGeometry's mesh through TessellatedShapeBuilder
//     (Mesh target; Solid with a Mesh fallback if Revit refuses), on the
//     "CT-R Flex Pleats" subcategory of the chosen category;
//   • the PLAN PLATE — one extruded solid per planar piece (1/32" thick, inside
//     the skin at the centreline), on the "CT-R Flex Plan" subcategory.
//
// The native flex duct is untouched and sits inside the skin. The category is
// the user's (Flex Ducts by default — in a Mechanical-discipline view a
// non-MEP category would draw halftone and hide nothing). Subcategories are
// made on first use with the parent's look; a category that refuses them is
// logged and both pieces share the category's style.
//
// Skins are pinned (so a user can click through to the duct with "Select
// pinned elements" off, and can't drag the skin away from its duct) and carry
// Comments "CTR.FlexSkin" for schedule filters.
//
// Everything here runs inside the caller's transaction. Log:
// %APPDATA%\CTR\Revit\FlexDuctSkin.log (the command overwrites it, the
// updater appends).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;

namespace CTR.App.FlexSkin;

/// <summary>A category Revit accepts for a DirectShape, and whether it takes subcategories.</summary>
internal sealed record FlexSkinCategory(BuiltInCategory Category, string Name, bool TakesSubcategories);

/// <summary>A project material (InvalidElementId + "(By category)" for none).</summary>
internal sealed record FlexSkinMaterial(ElementId Id, string Name);

internal sealed class FlexSkinOptions
{
    public double    PleatHeight { get; set; } = 3.0 / 8 / 12;
    public double    Pitch       { get; set; } = 1.0 / 12;
    public double    Collar      { get; set; } = 2.0 / 12;
    public int       Around      { get; set; } = 24;
    public int       PerPitch    { get; set; } = 6;
    public bool      Plate       { get; set; } = true;
    public ElementId CategoryId  { get; set; } = new ElementId(BuiltInCategory.OST_FlexDuctCurves);
    public ElementId MaterialId  { get; set; } = ElementId.InvalidElementId;

    public FlexSkinSpec ToSpec(double innerRadius) => new()
    {
        InnerRadius = innerRadius,
        PleatHeight = PleatHeight,
        Pitch       = Pitch,
        Collar      = Collar,
        Around      = Around,
        PerPitch    = PerPitch,
    };

    /// <summary>
    /// Options from the remembered settings. The category must be one Revit
    /// accepts (<paramref name="valid"/>, else the first valid one); the
    /// material is looked up by name.
    /// </summary>
    public static FlexSkinOptions From(FlexSkinSettings s, Document doc, IReadOnlyList<FlexSkinCategory>? valid)
    {
        var o = new FlexSkinOptions
        {
            PleatHeight = s.PleatHeight,
            Pitch       = s.Pitch,
            Collar      = s.Collar,
            Around      = Math.Clamp(s.Around, 8, 64),
            PerPitch    = Math.Clamp(s.PerPitch, 3, 16),
            Plate       = s.Plate,
        };

        valid ??= FlexSkinBuilder.ValidCategories(doc);
        FlexSkinCategory? pick = null;
        if (Enum.TryParse(s.Category, out BuiltInCategory bic))
            pick = valid.FirstOrDefault(c => c.Category == bic);
        pick ??= valid.FirstOrDefault();
        if (pick != null) o.CategoryId = new ElementId(pick.Category);

        if (!string.IsNullOrWhiteSpace(s.Material))
        {
            try
            {
                var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                    .FirstOrDefault(m => string.Equals(m.Name, s.Material, StringComparison.OrdinalIgnoreCase));
                if (mat != null) o.MaterialId = mat.Id;
            }
            catch { /* by category */ }
        }
        return o;
    }
}

/// <summary>The subcategories (and their projection graphics styles) for one category.</summary>
internal sealed class FlexSkinStyles
{
    public Category?  Parent     { get; set; }
    public Category?  Pleats     { get; set; }
    public Category?  Plate      { get; set; }
    public ElementId  PleatStyle { get; set; } = ElementId.InvalidElementId;
    public ElementId  PlateStyle { get; set; } = ElementId.InvalidElementId;
    public string     Note       { get; set; } = "";

    public string ParentName => Parent?.Name ?? "the category";

    public string Describe()
    {
        if (Pleats != null && Plate != null)
            return $"Pleats on {ParentName} › {Pleats.Name}, plan plate on {ParentName} › {Plate.Name}.";
        string why = Note.Length > 0 ? $" ({Note})" : "";
        return $"Subcategories are not available on {ParentName}{why}: the pleats and the plate share the "
             + "category's style and cannot be shown or hidden separately.";
    }
}

/// <summary>What happened to one flex duct.</summary>
internal sealed class FlexSkinResult
{
    public FlexSkinResult(long elementId) => ElementId = elementId;

    public long   ElementId    { get; }
    public bool   Created      { get; set; }
    public bool   Updated      { get; set; }
    public double Length       { get; set; }
    public int    Stations     { get; set; }
    public int    Pleats       { get; set; }
    public int    Triangles    { get; set; }
    public string? Outcome     { get; set; }
    public int    PlatePieces  { get; set; }
    public int    PlateSkipped { get; set; }
    public int    PlateDropped { get; set; }
    public List<string> Notes  { get; } = new();

    public bool Built => Created || Updated;
}

internal static class FlexSkinBuilder
{
    public const string AppId            = "CTR";
    public const string DataPrefix       = "FlexSkin|";
    public const string CommentsTag      = "CTR.FlexSkin";
    public const string ElementName      = "Flex Duct Skin";
    public const string PleatSubcategory = "CT-R Flex Pleats";
    public const string PlateSubcategory = "CT-R Flex Plan";

    /// <summary>Candidates, best first: an MEP category draws full-tone and occludes in Mechanical views.</summary>
    public static readonly BuiltInCategory[] CandidateCategories =
    {
        BuiltInCategory.OST_FlexDuctCurves,
        BuiltInCategory.OST_DuctCurves,
        BuiltInCategory.OST_DuctAccessory,
        BuiltInCategory.OST_MechanicalEquipment,
        BuiltInCategory.OST_GenericModel,
    };

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "FlexDuctSkin.log");

    // -------------------------------------------------------------------------
    // Lookups
    // -------------------------------------------------------------------------

    /// <summary>The candidate categories Revit accepts for a DirectShape in this document.</summary>
    public static List<FlexSkinCategory> ValidCategories(Document doc)
    {
        var list = new List<FlexSkinCategory>();
        foreach (var bic in CandidateCategories)
        {
            bool ok = false;
            try { ok = DirectShape.IsValidCategoryId(new ElementId(bic), doc); } catch { }
            if (!ok) continue;
            Category? cat = null;
            try { cat = Category.GetCategory(doc, bic); } catch { }
            bool subs = false;
            try { subs = cat?.CanAddSubcategory ?? false; } catch { }
            list.Add(new FlexSkinCategory(bic, cat?.Name ?? bic.ToString(), subs));
        }
        return list;
    }

    /// <summary>Every skin in the document, by its flex duct's UniqueId.</summary>
    public static Dictionary<string, DirectShape> ExistingSkins(Document doc)
    {
        var map = new Dictionary<string, DirectShape>();
        try
        {
            foreach (var ds in new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>())
            {
                var key = FlexUniqueIdOf(ds);
                if (key != null && !map.ContainsKey(key)) map[key] = ds;
            }
        }
        catch { /* best effort */ }
        return map;
    }

    /// <summary>The UniqueId of the flex duct a skin belongs to, or null for any other DirectShape.
    /// Skins made before the CTR rename carry the legacy ApplicationId; a rebuild rewrites it.</summary>
    public static string? FlexUniqueIdOf(DirectShape ds)
    {
        try
        {
            if (ds.ApplicationId != AppId && ds.ApplicationId != CTR.Core.Compat.LegacyNames.ApplicationId) return null;
            var data = ds.ApplicationDataId;
            if (data == null || !data.StartsWith(DataPrefix, StringComparison.Ordinal)) return null;
            var key = data.Substring(DataPrefix.Length);
            return key.Length > 0 ? key : null;
        }
        catch { return null; }
    }

    // -------------------------------------------------------------------------
    // Subcategories
    // -------------------------------------------------------------------------

    /// <summary>The two subcategories of <paramref name="categoryId"/>, made when missing. Inside a transaction.</summary>
    public static FlexSkinStyles Styles(Document doc, ElementId categoryId, StringBuilder log)
    {
        var st = new FlexSkinStyles();
        try
        {
            var cats = doc.Settings.Categories;
            Category? parent = null;
            try { parent = Category.GetCategory(doc, categoryId); } catch { }
            if (parent == null)
            {
                st.Note = "category not found";
                log.AppendLine($"  subcategories: category {categoryId.Value} not found");
                return st;
            }
            st.Parent = parent;
            if (!parent.CanAddSubcategory)
            {
                st.Note = $"{parent.Name} does not take new subcategories";
                log.AppendLine($"  subcategories: {st.Note}");
                return st;
            }
            st.Pleats = Ensure(cats, parent, PleatSubcategory, log);
            st.Plate  = Ensure(cats, parent, PlateSubcategory, log);
            st.PleatStyle = StyleOf(st.Pleats);
            st.PlateStyle = StyleOf(st.Plate);
            if (st.Pleats == null || st.Plate == null) st.Note = "Revit refused to create them";
        }
        catch (Exception ex)
        {
            st.Note = ex.Message;
            log.AppendLine($"  subcategories: {ex.Message}");
        }
        return st;
    }

    private static Category? Ensure(Categories cats, Category parent, string name, StringBuilder log)
    {
        try
        {
            if (parent.SubCategories.Contains(name)) return parent.SubCategories.get_Item(name);
            var sub = cats.NewSubcategory(parent, name);
            CopyLook(parent, sub);
            log.AppendLine($"  subcategory \"{parent.Name} › {name}\" created (look copied from {parent.Name})");
            return sub;
        }
        catch (Exception ex)
        {
            log.AppendLine($"  subcategory \"{parent.Name} › {name}\" not available: {ex.Message}");
            return null;
        }
    }

    private static ElementId StyleOf(Category? sub)
    {
        try { return sub?.GetGraphicsStyle(GraphicsStyleType.Projection)?.Id ?? ElementId.InvalidElementId; }
        catch { return ElementId.InvalidElementId; }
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

    // -------------------------------------------------------------------------
    // Reading the duct
    // -------------------------------------------------------------------------

    /// <summary>
    /// The duct's centreline sampled 8 times per inch, and its radius. False
    /// (with a reason) for a rectangular flex, a stub, or one with no curve.
    /// </summary>
    public static bool TryReadCenterline(FlexDuct flex, out List<V3> dense, out double radius, out string? why)
    {
        dense = new List<V3>();
        radius = 0;
        why = null;

        Curve? curve = null;
        try { curve = (flex.Location as LocationCurve)?.Curve; } catch { }
        if (curve == null)
        {
            try
            {
                var pts = flex.Points;
                if (pts != null && pts.Count >= 2)
                    curve = pts.Count == 2 ? Line.CreateBound(pts[0], pts[1]) : HermiteSpline.Create(pts, false);
            }
            catch { }
        }
        if (curve == null) { why = "no centreline"; return false; }

        double len = 0;
        try { len = curve.Length; } catch { }
        if (len < 1.0 / 12) { why = "shorter than 1\""; return false; }

        double d = 0;
        try
        {
            var p = flex.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
            if (p != null && p.HasValue) d = p.AsDouble();
        }
        catch { }
        if (d <= 0) { try { d = flex.Diameter; } catch { } }
        if (d <= 0) { why = "not a round flex duct (no diameter)"; return false; }
        radius = d / 2;

        int n = Math.Clamp((int)Math.Ceiling(len * 12 * 8), 32, 20000);
        V3? last = null;
        for (int i = 0; i <= n; i++)
        {
            XYZ p;
            try { p = curve.Evaluate(i / (double)n, true); } catch { continue; }
            var v = new V3(p.X, p.Y, p.Z);
            if (last is V3 q && (v - q).Length < 1e-6) continue;
            dense.Add(v);
            last = v;
        }
        if (dense.Count < 2) { why = "could not sample the centreline"; return false; }
        return true;
    }

    // -------------------------------------------------------------------------
    // Build
    // -------------------------------------------------------------------------

    /// <summary>
    /// Build (or rebuild in place) the skin of <paramref name="flex"/>. Returns
    /// the DirectShape, or null when nothing could be built (reason in
    /// <paramref name="r"/>.Notes and the log). Inside a transaction.
    /// </summary>
    public static DirectShape? Build(Document doc, FlexDuct flex, DirectShape? existing, FlexSkinOptions o,
                                     FlexSkinStyles styles, StringBuilder log, FlexSkinResult r)
    {
        var sw = Stopwatch.StartNew();
        if (!TryReadCenterline(flex, out var dense, out double radius, out string? why))
        {
            r.Notes.Add(why ?? "unreadable");
            log.AppendLine($"  #{flex.Id.Value}: skipped — {why}");
            return null;
        }

        var spec = o.ToSpec(radius);
        var stations = FlexSkinGeometry.Stations(dense, spec, out int pleats, out double length);
        r.Length = length;
        r.Stations = stations.Count;
        r.Pleats = pleats;
        if (stations.Count < 2)
        {
            r.Notes.Add("too short to skin");
            log.AppendLine($"  #{flex.Id.Value}: skipped — too short");
            return null;
        }

        var geometry = new List<GeometryObject>();

        var mesh = FlexSkinGeometry.BuildMesh(stations, spec);
        r.Triangles = mesh.TriangleCount;
        var (pleatObjects, outcome) = BuildPleats(mesh, o.MaterialId, styles.PleatStyle, log);
        r.Outcome = outcome;
        geometry.AddRange(pleatObjects);
        if (pleatObjects.Count == 0) r.Notes.Add("Revit could not build the pleated mesh");

        if (o.Plate) BuildPlate(stations, spec, o, styles, geometry, log, r);

        if (geometry.Count == 0)
        {
            log.AppendLine($"  #{flex.Id.Value}: nothing to place");
            return null;
        }

        // ---- the element -----------------------------------------------------------------
        if (existing != null)
        {
            try
            {
                if (existing.Category == null || existing.Category.Id != o.CategoryId)
                {
                    try { existing.Pinned = false; } catch { }
                    doc.Delete(existing.Id);
                    existing = null;
                    r.Notes.Add("re-made in the new category");
                }
            }
            catch { existing = null; }
        }

        DirectShape ds;
        if (existing == null)
        {
            ds = DirectShape.CreateElement(doc, o.CategoryId);
            r.Created = true;
        }
        else
        {
            ds = existing;
            r.Updated = true;
        }

        ds.ApplicationId     = AppId;
        ds.ApplicationDataId = DataPrefix + flex.UniqueId;
        try { if (ds.Pinned) ds.Pinned = false; } catch { }
        try
        {
            ds.SetShape(geometry);
        }
        catch (Exception ex)
        {
            // The plate pieces are the likelier offender — try the pleats alone.
            log.AppendLine($"  #{flex.Id.Value}: SetShape refused ({ex.Message}); retrying without the plate");
            if (pleatObjects.Count == 0) throw;
            ds.SetShape(pleatObjects);
            r.PlateSkipped += r.PlatePieces;
            r.PlatePieces = 0;
            r.Notes.Add("plate left out — Revit refused the combined shape");
        }
        try { ds.SetName(ElementName); } catch { }
        try { ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(CommentsTag); } catch { }
        try { ds.Pinned = true; } catch { }

        sw.Stop();
        log.AppendLine($"  #{flex.Id.Value}: {(r.Created ? "created" : "updated")} skin #{ds.Id.Value} — "
                     + $"{length * 12:0.0}\" long, Ø {radius * 24:0.##}\", {stations.Count} stations, {pleats} pleats, "
                     + $"{r.Triangles:N0} triangles ({outcome}), plate {r.PlatePieces} piece(s)"
                     + (r.PlateSkipped > 0 ? $" ({r.PlateSkipped} skipped)" : "")
                     + (r.PlateDropped > 0 ? $" ({r.PlateDropped} folded points dropped)" : "")
                     + $", {sw.ElapsedMilliseconds} ms");
        return ds;
    }

    /// <summary>The pleat mesh through TessellatedShapeBuilder — Mesh first, Solid (with Mesh fallback) second.</summary>
    private static (List<GeometryObject> objects, string outcome) BuildPleats(FlexSkinMesh mesh, ElementId materialId,
                                                                             ElementId styleId, StringBuilder log)
    {
        var verts = new List<XYZ>(mesh.Vertices.Count);
        foreach (var v in mesh.Vertices) verts.Add(new XYZ(v.X, v.Y, v.Z));

        var attempts = new[]
        {
            (TessellatedShapeBuilderTarget.Mesh,  TessellatedShapeBuilderFallback.Salvage),
            (TessellatedShapeBuilderTarget.Solid, TessellatedShapeBuilderFallback.Mesh),
        };
        foreach (var (target, fallback) in attempts)
        {
            try
            {
                var tsb = new TessellatedShapeBuilder();
                tsb.OpenConnectedFaceSet(true);
                var tris = mesh.Triangles;
                for (int i = 0; i + 2 < tris.Count; i += 3)
                {
                    tsb.AddFace(new TessellatedFace(
                        new List<XYZ> { verts[tris[i]], verts[tris[i + 1]], verts[tris[i + 2]] }, materialId));
                }
                tsb.CloseConnectedFaceSet();
                tsb.Target   = target;
                tsb.Fallback = fallback;
                if (styleId != ElementId.InvalidElementId) tsb.GraphicsStyleId = styleId;
                tsb.Build();
                var result = tsb.GetBuildResult();
                var objects = result.GetGeometricalObjects();
                if (objects != null && objects.Count > 0)
                    return (objects.ToList(), result.Outcome.ToString());
                log.AppendLine($"  pleats: builder ({target}/{fallback}) returned nothing");
            }
            catch (Exception ex)
            {
                log.AppendLine($"  pleats: builder ({target}/{fallback}) failed: {ex.Message}");
            }
        }
        return (new List<GeometryObject>(), "none");
    }

    /// <summary>One thin extrusion per planar piece of the plate, into <paramref name="into"/>.</summary>
    private static void BuildPlate(List<FlexSkinStation> stations, FlexSkinSpec spec, FlexSkinOptions o,
                                   FlexSkinStyles styles, List<GeometryObject> into, StringBuilder log, FlexSkinResult r)
    {
        List<FlexSkinPlatePiece> pieces;
        try
        {
            pieces = FlexSkinGeometry.BuildPlate(stations, spec, out int dropped);
            r.PlateDropped = dropped;
        }
        catch (Exception ex)
        {
            log.AppendLine($"  plate: {ex.Message}");
            r.Notes.Add("plate could not be laid out");
            return;
        }

        var options = new SolidOptions(o.MaterialId, styles.PlateStyle);
        foreach (var piece in pieces)
        {
            try
            {
                var nrm   = new XYZ(piece.Normal.X, piece.Normal.Y, piece.Normal.Z);
                var shift = nrm * (spec.PlateThickness / 2);
                var pts   = new List<XYZ>(piece.Loop.Count);
                foreach (var v in piece.Loop) pts.Add(new XYZ(v.X, v.Y, v.Z) - shift);

                var lines = new List<Curve>(pts.Count);
                for (int i = 0; i < pts.Count; i++)
                    lines.Add(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                var loop  = CurveLoop.Create(lines);
                var solid = GeometryCreationUtilities.CreateExtrusionGeometry(
                    new List<CurveLoop> { loop }, nrm, spec.PlateThickness, options);
                if (solid != null && solid.Volume > 0)
                {
                    into.Add(solid);
                    r.PlatePieces++;
                }
                else
                {
                    r.PlateSkipped++;
                }
            }
            catch (Exception ex)
            {
                r.PlateSkipped++;
                log.AppendLine($"  plate piece {piece.FirstStation}..{piece.LastStation} ({piece.Loop.Count} pts): {ex.Message}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Flex Pattern
    // -------------------------------------------------------------------------

    /// <summary>
    /// Set every distinct type of <paramref name="ducts"/> to Flex Pattern =
    /// Undefined, so in plan the duct draws only its centre line (over the
    /// plate) and its tags keep working. The value behind "Undefined" is found
    /// by trying the small integers until the parameter's display text reads
    /// Undefined (the enum isn't public). Inside a transaction.
    /// </summary>
    public static (int changed, int already) SetFlexPatternUndefined(Document doc, IEnumerable<FlexDuct> ducts,
                                                                     StringBuilder log, List<string> notes)
    {
        int changed = 0, already = 0;
        var seen = new HashSet<long>();
        foreach (var flex in ducts)
        {
            ElementId typeId;
            try { typeId = flex.GetTypeId(); } catch { continue; }
            if (typeId == null || typeId == ElementId.InvalidElementId || !seen.Add(typeId.Value)) continue;
            var type = doc.GetElement(typeId);
            if (type == null) continue;
            string name = type.Name;
            try
            {
                var p = type.get_Parameter(BuiltInParameter.RBS_FLEX_PATTERN_PARAM);
                if (p == null)
                {
                    notes.Add($"type \"{name}\": has no Flex Pattern parameter");
                    log.AppendLine($"  type \"{name}\": no Flex Pattern parameter");
                    continue;
                }
                string current = Text(p);
                if (current.Equals("Undefined", StringComparison.OrdinalIgnoreCase))
                {
                    already++;
                    log.AppendLine($"  type \"{name}\": Flex Pattern already Undefined");
                    continue;
                }
                if (p.IsReadOnly)
                {
                    notes.Add($"type \"{name}\": Flex Pattern is read-only (was \"{current}\")");
                    continue;
                }

                bool ok = false;
                switch (p.StorageType)
                {
                    case StorageType.Integer:
                    {
                        int old = p.AsInteger();
                        for (int v = 0; v <= 16 && !ok; v++)
                        {
                            try { if (!p.Set(v)) continue; } catch { continue; }
                            ok = Text(p).Equals("Undefined", StringComparison.OrdinalIgnoreCase);
                        }
                        if (!ok) { try { p.Set(old); } catch { } }
                        break;
                    }
                    case StorageType.ElementId:
                        try { ok = p.Set(ElementId.InvalidElementId) && Text(p).Equals("Undefined", StringComparison.OrdinalIgnoreCase); }
                        catch { }
                        break;
                    case StorageType.String:
                        try { ok = p.Set("Undefined"); } catch { }
                        break;
                }

                if (ok)
                {
                    changed++;
                    log.AppendLine($"  type \"{name}\": Flex Pattern \"{current}\" → Undefined ({p.StorageType})");
                }
                else
                {
                    notes.Add($"type \"{name}\": could not set Flex Pattern to Undefined (was \"{current}\", {p.StorageType})");
                    log.AppendLine($"  type \"{name}\": Flex Pattern \"{current}\" NOT changed ({p.StorageType})");
                }
            }
            catch (Exception ex)
            {
                notes.Add($"type \"{name}\": Flex Pattern — {ex.Message}");
                log.AppendLine($"  type \"{name}\": Flex Pattern failed: {ex.Message}");
            }
        }
        return (changed, already);
    }

    private static string Text(Parameter p)
    {
        try
        {
            var s = p.AsValueString();
            if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
        }
        catch { }
        try
        {
            return p.StorageType == StorageType.String ? (p.AsString() ?? "") : p.AsInteger().ToString();
        }
        catch { return ""; }
    }

    // -------------------------------------------------------------------------
    // Delete
    // -------------------------------------------------------------------------

    /// <summary>Delete skins (unpinned first). Returns how many went. Inside a transaction.</summary>
    public static int DeleteSkins(Document doc, IEnumerable<DirectShape> skins)
    {
        int n = 0;
        foreach (var ds in skins.ToList())
        {
            try
            {
                try { if (ds.Pinned) ds.Pinned = false; } catch { }
                var gone = doc.Delete(ds.Id);
                if (gone != null && gone.Count > 0) n++;
            }
            catch { /* owned elsewhere, already gone … */ }
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // Log
    // -------------------------------------------------------------------------

    public static void WriteLog(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.WriteAllText(LogPath, text);
        }
        catch { }
    }

    public static void AppendLog(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, text);
        }
        catch { }
    }
}
