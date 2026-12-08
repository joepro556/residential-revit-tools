// =============================================================================
// CTR.App — Crown Molding Updater (live Crown.Material / Crown.Elevation)
// =============================================================================
// Dynamic Model Update hook that makes a crown DirectShape react to its two
// parameters like a normal element would:
//
//   Crown.Elevation changed → the element is MOVED by the difference (keeps
//                             material and any translation it has received).
//   Crown.Material  changed → the solids are RE-SWEPT from the stored path
//                             and profile with SolidOptions(material) — the
//                             only way to give a DirectShape's faces a material.
//                             The stored path is shifted by how far the
//                             element's bounding box has drifted since
//                             creation, so a crown moved with its cabinets
//                             (group / option container) rebuilds in place.
//
// Design notes (mirror WorksetAssignUpdater):
//   • Optional registration — no nag for users without the add-in.
//   • Triggered on ANY change to DirectShapes (all documents); Execute
//     filters by ApplicationDataId and the stored record, so the fast path
//     for every other DirectShape is one string compare.
//   • Its own changes do not retrigger it (Revit suppresses that).
//   • Never throws — Revit disables an updater that does.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Casework;

public sealed class CrownMoldingUpdater : IUpdater
{
    /// <summary>NEVER change — Revit records it in documents the updater has modified.</summary>
    private static readonly Guid UpdaterGuid = new("4f1a9c7e-6b2d-4e83-9d5a-0c8b3f7e2a64");

    private static CrownMoldingUpdater? _instance;
    private readonly UpdaterId _id;

    private CrownMoldingUpdater(AddInId addInId) => _id = new UpdaterId(addInId, UpdaterGuid);

    public static void Register(Autodesk.Revit.UI.UIControlledApplication application)
    {
        if (_instance != null) return;
        _instance = new CrownMoldingUpdater(application.ActiveAddInId);
        UpdaterRegistry.RegisterUpdater(_instance, isOptional: true);
        UpdaterRegistry.AddTrigger(_instance._id,
            new ElementClassFilter(typeof(DirectShape)),
            Element.GetChangeTypeAny());
    }

    public static void Unregister()
    {
        if (_instance == null) return;
        try { UpdaterRegistry.UnregisterUpdater(_instance._id); } catch { }
        _instance = null;
    }

    // -------------------------------------------------------------------------
    // IUpdater
    // -------------------------------------------------------------------------

    public void Execute(UpdaterData data)
    {
        try
        {
            var doc = data.GetDocument();
            ICollection<ElementId> modified = data.GetModifiedElementIds();
            if (modified.Count == 0) return;

            foreach (var id in modified)
            {
                try
                {
                    if (doc.GetElement(id) is not DirectShape ds) continue;
                    if (ds.ApplicationDataId != CrownMoldingBuilder.ApplicationData) continue;
                    Sync(doc, ds);
                }
                catch
                {
                    // One bad element must never take the updater down.
                }
            }
        }
        catch
        {
            // Never throw out of an updater.
        }
    }

    /// <summary>Bring the element's geometry in line with its parameters.</summary>
    private static void Sync(Document doc, DirectShape ds)
    {
        var rec = CrownMoldingStorage.Load(ds);
        if (rec == null) return;

        bool dirty = false;

        // ---- Elevation: move by the difference ---------------------------------
        var elevParam = CrownMoldingParameters.Elevation(ds);
        if (elevParam != null && elevParam.HasValue)
        {
            double elev = elevParam.AsDouble();
            double dz   = elev - rec.Elevation;
            if (Math.Abs(dz) > 1e-6)
            {
                ElementTransformUtils.MoveElement(doc, ds.Id, new XYZ(0, 0, dz));
                rec.Elevation = elev;
                dirty = true;
            }
        }

        // ---- Material: re-sweep with the new SolidOptions ----------------------
        var matParam = CrownMoldingParameters.Material(ds);
        if (matParam != null)
        {
            var mat = matParam.HasValue ? matParam.AsElementId() : ElementId.InvalidElementId;
            if (mat != rec.MaterialId)
            {
                if (Rebuild(doc, ds, rec, mat))
                {
                    rec.MaterialId = mat;
                    dirty = true;
                }
            }
        }

        if (dirty) CrownMoldingStorage.Save(ds, rec);
    }

    /// <summary>
    /// Re-sweep the stored path with <paramref name="materialId"/>, in the
    /// element's CURRENT position. The drift since the record was written is
    /// measured by sweeping at the stored coordinates first and comparing that
    /// result's bounding box with the element's — self-contained, so no
    /// creation-time bounding box (unreliable before regeneration) is needed.
    /// Translation only; a rotated crown rebuilds unrotated.
    /// </summary>
    private static bool Rebuild(Document doc, DirectShape ds, CrownRecord rec, ElementId materialId)
    {
        var atStored = CrownMoldingBuilder.SweepSolids(rec.Path, rec.Side, rec.ProfileLoops, materialId, out _);
        if (atStored.Count == 0) return false;

        var drift = XYZ.Zero;
        var now   = ds.get_BoundingBox(null);
        var was   = BoundsOf(atStored);
        if (now != null && was != null)
            drift = now.Min - was.Value.min;

        List<GeometryObject> solids = atStored;
        var path = rec.Path;
        if (drift.GetLength() > 1e-6)
        {
            path = rec.Path.Select(c => Shift(c, drift)).ToList();
            solids = CrownMoldingBuilder.SweepSolids(path, rec.Side, rec.ProfileLoops, materialId, out _);
            if (solids.Count == 0) return false;
        }

        ds.SetShape(solids);
        // Keep the stored path in step with where the element is now.
        rec.Path = path;
        return true;
    }

    private static Curve Shift(Curve c, XYZ d)
    {
        var p0 = c.GetEndPoint(0) + d;
        var p1 = c.GetEndPoint(1) + d;
        return c is Arc ? Arc.Create(p0, p1, c.Evaluate(0.5, true) + d) : Line.CreateBound(p0, p1);
    }

    /// <summary>World-space min/max over the solids' bounding boxes.</summary>
    private static (XYZ min, XYZ max)? BoundsOf(List<GeometryObject> solids)
    {
        XYZ? min = null, max = null;
        foreach (var g in solids)
        {
            if (g is not Solid s) continue;
            var bb = s.GetBoundingBox();
            if (bb == null) continue;
            // A Solid's box is in its own frame — bring the 8 corners to world space.
            for (int i = 0; i < 8; i++)
            {
                var corner = new XYZ((i & 1) == 0 ? bb.Min.X : bb.Max.X,
                                     (i & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                                     (i & 4) == 0 ? bb.Min.Z : bb.Max.Z);
                var w = bb.Transform.OfPoint(corner);
                min = min == null ? w : new XYZ(Math.Min(min.X, w.X), Math.Min(min.Y, w.Y), Math.Min(min.Z, w.Z));
                max = max == null ? w : new XYZ(Math.Max(max.X, w.X), Math.Max(max.Y, w.Y), Math.Max(max.Z, w.Z));
            }
        }
        return min == null || max == null ? null : (min, max);
    }

    public UpdaterId GetUpdaterId() => _id;
    public string GetUpdaterName() => "CT | Revit Crown Molding";
    public string GetAdditionalInformation() =>
        "Rebuilds crown molding when its Crown.Material or Crown.Elevation parameter changes.";
    public ChangePriority GetChangePriority() => ChangePriority.FreeStandingComponents;
}
