// =============================================================================
// CTR.App — Crown Molding storage (per-element generation inputs)
// =============================================================================
// Everything needed to rebuild a crown run lives ON the DirectShape in an
// ExtensibleStorage entity holding one JSON blob:
//
//   {
//     "v": 1,
//     "profile":  "Family : Type",
//     "loops":    [[[x,y],…],…],          profile loops, family-local 2D (ft)
//     "path":     [{"t":"L"|"A","p":[[x,y,z],…]},…]   segments at creation
//     "side":     1 | -1,                 profile on the left / right of the path
//     "levelId":  123, "levelElev": 0.0,  level the elevation is measured from
//     "elev":     7.5,                    Crown.Elevation as written (ft)
//     "refX": …, "refY": …,               bbox min XY at creation (move detection)
//     "material": 456                     Crown.Material as last applied
//   }
//
// CrownMoldingUpdater compares the live parameters against "elev" /
// "material" to decide whether to move or rebuild, and uses the bbox drift
// against refX/refY to follow translations (group moves, option containers).
// JSON via JsonNodeText — never JsonSerializer (see CLAUDE.md).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using CTR.Core.Storage;

namespace CTR.App.Casework;

public sealed class CrownRecord
{
    public string          ProfileName    { get; set; } = "";
    public List<CurveLoop> ProfileLoops   { get; set; } = new();   // family-local XY
    public List<Curve>     Path           { get; set; } = new();   // model coords at creation
    public int             Side           { get; set; } = 1;
    public ElementId       LevelId        { get; set; } = ElementId.InvalidElementId;
    public double          LevelElevation { get; set; }
    public double          Elevation      { get; set; }             // above level
    public double          RefX           { get; set; }
    public double          RefY           { get; set; }
    public ElementId       MaterialId     { get; set; } = ElementId.InvalidElementId;
}

public static class CrownMoldingStorage
{
    /// <summary>NEVER change — identifies the schema in every model it's been written to.
    /// New since the CTR rename (2026-12-08); older crowns carry
    /// Compat.LegacyNames.CrownMoldingSchemaGuid, read by <see cref="Load"/> and
    /// dropped by <see cref="Save"/>.</summary>
    private static readonly Guid SchemaGuid = new("0fc664ae-b423-4be9-8bfb-83d8e3e5a9bb");
    private const string SchemaName = "CTRCrownMolding";
    private const string Field      = "Json";

    public static Schema GetOrCreateSchema()
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema != null) return schema;

        var b = new SchemaBuilder(SchemaGuid);
        b.SetSchemaName(SchemaName);
        b.SetReadAccessLevel(AccessLevel.Public);
        b.SetWriteAccessLevel(AccessLevel.Public);
        b.SetVendorId(CTR.Core.Schema.SchemaConstants.VendorId);
        b.AddSimpleField(Field, typeof(string));
        return b.Finish();
    }

    /// <summary>Write (inside a transaction).</summary>
    public static void Save(Element el, CrownRecord r)
    {
        var entity = new Entity(GetOrCreateSchema());
        entity.Set(Field, ToJson(r));
        el.SetEntity(entity);
        CTR.Core.Compat.LegacyStorage.Delete(el, CTR.Core.Compat.LegacyNames.CrownMoldingSchemaGuid);
    }

    /// <summary>Read; null when the element carries no crown record (CTR, else legacy).</summary>
    public static CrownRecord? Load(Element el)
    {
        try
        {
            string? json = null;
            var schema = Schema.Lookup(SchemaGuid);
            if (schema != null)
            {
                var entity = el.GetEntity(schema);
                if (entity != null && entity.IsValid()) json = entity.Get<string>(Field);
            }
            if (string.IsNullOrEmpty(json))
                json = CTR.Core.Compat.LegacyStorage.ReadString(el, CTR.Core.Compat.LegacyNames.CrownMoldingSchemaGuid, Field);
            return string.IsNullOrEmpty(json) ? null : FromJson(json);
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // JSON
    // -------------------------------------------------------------------------

    private static string ToJson(CrownRecord r)
    {
        var o = new JsonObject
        {
            ["v"]         = 1,
            ["profile"]   = r.ProfileName,
            ["side"]      = r.Side,
            ["levelId"]   = r.LevelId.Value,
            ["levelElev"] = r.LevelElevation,
            ["elev"]      = r.Elevation,
            ["refX"]      = r.RefX,
            ["refY"]      = r.RefY,
            ["material"]  = r.MaterialId.Value,
        };

        var loops = new JsonArray();
        foreach (var loop in r.ProfileLoops)
        {
            var pts = new JsonArray();
            foreach (var c in loop)
            {
                // Lines as endpoints; arcs sampled so the loop survives as a polyline
                // (profiles are almost always lines; a curved profile becomes faceted).
                if (c is Line)
                {
                    var p = c.GetEndPoint(0);
                    pts.Add(new JsonArray(p.X, p.Y));
                }
                else
                {
                    var tess = c.Tessellate();
                    for (int i = 0; i < tess.Count - 1; i++)
                        pts.Add(new JsonArray(tess[i].X, tess[i].Y));
                }
            }
            loops.Add(pts);
        }
        o["loops"] = loops;

        var path = new JsonArray();
        foreach (var c in r.Path)
        {
            var seg = new JsonObject();
            var p0 = c.GetEndPoint(0); var p1 = c.GetEndPoint(1);
            if (c is Arc)
            {
                var m = c.Evaluate(0.5, true);
                seg["t"] = "A";
                seg["p"] = new JsonArray(Pt(p0), Pt(m), Pt(p1));
            }
            else
            {
                seg["t"] = "L";
                seg["p"] = new JsonArray(Pt(p0), Pt(p1));
            }
            path.Add(seg);
        }
        o["path"] = path;

        return o.ToCompactJson();
    }

    private static JsonArray Pt(XYZ p) => new(p.X, p.Y, p.Z);

    private static CrownRecord? FromJson(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject o) return null;
        var r = new CrownRecord
        {
            ProfileName    = o["profile"]?.GetValue<string>() ?? "",
            Side           = o["side"]?.GetValue<int>() ?? 1,
            LevelId        = new ElementId(o["levelId"]?.GetValue<long>() ?? -1),
            LevelElevation = o["levelElev"]?.GetValue<double>() ?? 0,
            Elevation      = o["elev"]?.GetValue<double>() ?? 0,
            RefX           = o["refX"]?.GetValue<double>() ?? 0,
            RefY           = o["refY"]?.GetValue<double>() ?? 0,
            MaterialId     = new ElementId(o["material"]?.GetValue<long>() ?? -1),
        };

        if (o["loops"] is JsonArray loops)
        {
            foreach (var l in loops.OfType<JsonArray>())
            {
                var pts = l.OfType<JsonArray>()
                    .Select(a => new XYZ(a[0]!.GetValue<double>(), a[1]!.GetValue<double>(), 0))
                    .ToList();
                var curves = new List<Curve>();
                for (int i = 0; i < pts.Count; i++)
                {
                    var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                    if (a.DistanceTo(b) > 1e-6) curves.Add(Line.CreateBound(a, b));
                }
                if (curves.Count >= 3) r.ProfileLoops.Add(CurveLoop.Create(curves));
            }
        }

        if (o["path"] is JsonArray path)
        {
            foreach (var s in path.OfType<JsonObject>())
            {
                var pts = (s["p"] as JsonArray)!.OfType<JsonArray>()
                    .Select(a => new XYZ(a[0]!.GetValue<double>(), a[1]!.GetValue<double>(), a[2]!.GetValue<double>()))
                    .ToList();
                if (s["t"]?.GetValue<string>() == "A" && pts.Count == 3)
                    r.Path.Add(Arc.Create(pts[0], pts[2], pts[1]));
                else if (pts.Count >= 2)
                    r.Path.Add(Line.CreateBound(pts[0], pts[pts.Count - 1]));
            }
        }
        return r.Path.Count > 0 && r.ProfileLoops.Count > 0 ? r : null;
    }
}
