// =============================================================================
// CTR.App — shared helpers for the trim tools (Auto Trim, Manual Trim)
// =============================================================================
// Since 2026-10-09 the trim itself is a hosted sweep (Slab Edge / Fascia /
// Gutter) on model lines — see Trim/TrimSweeps.cs. What stays here is what
// both tools and the placer share: the Comments stamp (and Replace by it),
// the dialog placement split into sweep terms, the cross-section probe, and
// the diagnostic log.
//
// History (git): 2026-09-27 → 10-09 the pieces were family instances — first
// the user-authored line-based Trim_BaseCrown with its sweep profile swapped
// per variant (EditFamily chain, PROFILE_FAM_TYPE; Cut.Start / Cut.End voids
// at the corners), then for one day a Structural Framing family generated
// from Revit's beam template (extrusion tied to ±Length/2). Neither produced
// mitered corners in the field; hosted sweeps miter their own segments.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace CTR.App.Trim;

public static class TrimFamily
{
    public const string Tag = "CTR.TrimFamily";

    /// <summary>Comments stamp: the tag plus the mode, so Replace can tell base from crown.</summary>
    public static string CommentsFor(TrimMode mode) => $"{Tag}.{mode}";

    /// <summary>True when <paramref name="comments"/> carries <paramref name="stamp"/> (alone or
    /// followed by " lines:…"), in its CTR spelling or the one written before the rename.</summary>
    private static bool HasStamp(string comments, string stamp)
    {
        foreach (string s in new[] { stamp, CTR.Core.Compat.LegacyNames.Stamp(stamp) })
            if (comments == s || comments.StartsWith(s + " ", StringComparison.Ordinal)) return true;
        return false;
    }

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "TrimFamily.log");

    // =========================================================================
    // Replace
    // =========================================================================

    /// <summary>
    /// Delete this tool's trim of <paramref name="mode"/> that lies in one of
    /// <paramref name="rooms"/>: hosted sweeps stamped "<tag>.<mode> lines:…"
    /// together with their host lines, and family-instance pieces from the
    /// earlier versions of the tool. Inside a transaction. Returns how many
    /// trim elements went.
    /// </summary>
    public static int DeleteExisting(Document doc, IEnumerable<Room> rooms, TrimMode mode)
    {
        string stamp = CommentsFor(mode);
        var roomList = rooms.ToList();
        var doomed = new List<ElementId>();
        int count = 0;

        bool InRooms(XYZ p)
        {
            foreach (var room in roomList)
            {
                double z = (doc.GetElement(room.LevelId) as Level)?.ProjectElevation + 1.0 ?? p.Z;
                try { if (room.IsPointInRoom(new XYZ(p.X, p.Y, z))) return true; } catch { }
            }
            return false;
        }

        // Hosted sweeps (2026-10-09 →): the probe point is 3" to the left of the
        // first host line's middle — the room side, since runs keep the room left.
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(HostedSweep)).Cast<HostedSweep>())
        {
            try
            {
                string c = s.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "";
                if (!HasStamp(c, stamp)) continue;
                var lineIds = LineIds(c);
                XYZ? probe = null;
                foreach (var id in lineIds)
                {
                    if (doc.GetElement(id) is not CurveElement ce || ce.GeometryCurve is not { } curve) continue;
                    var mid = curve.Evaluate(0.5, true);
                    var d   = curve.ComputeDerivatives(0.5, true).BasisX;
                    var t   = new XYZ(d.X, d.Y, 0);
                    probe = t.GetLength() > 1e-9 ? mid + XYZ.BasisZ.CrossProduct(t.Normalize()) * 0.25 : mid;
                    break;
                }
                if (probe == null)
                {
                    var bb = s.get_BoundingBox(null);
                    if (bb != null) probe = (bb.Min + bb.Max) / 2;
                }
                if (probe == null || !InRooms(probe)) continue;
                doomed.Add(s.Id);
                doomed.AddRange(lineIds.Where(id => doc.GetElement(id) != null));
                count++;
            }
            catch { /* next */ }
        }

        // Family-instance pieces from the earlier versions of the tool.
        foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
        {
            try
            {
                string fc = fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "";
                if (fc != stamp && fc != CTR.Core.Compat.LegacyNames.Stamp(stamp)) continue;
                var mid = (fi.Location as LocationCurve)?.Curve?.Evaluate(0.5, true)
                       ?? (fi.Location as LocationPoint)?.Point;
                if (mid == null || !InRooms(mid)) continue;
                doomed.Add(fi.Id);
                count++;
            }
            catch { /* next */ }
        }

        if (doomed.Count > 0) doc.Delete(doomed.Distinct().ToList());
        return count;
    }

    /// <summary>The host-line ids recorded in a sweep's Comments ("… lines:12,34").</summary>
    private static List<ElementId> LineIds(string comments)
    {
        var list = new List<ElementId>();
        int at = comments.IndexOf(" lines:", StringComparison.Ordinal);
        if (at < 0) return list;
        foreach (var part in comments.Substring(at + 7).Split(','))
            if (long.TryParse(part.Trim(), out long v)) list.Add(new ElementId(v));
        return list;
    }

    // =========================================================================
    // Placement parameters from the dialog's map
    // =========================================================================

    /// <summary>
    /// The dialog's raw → final profile map split into what a sweep offers:
    /// final = Rotate(angle) · Flip? · raw + (h, v). Flip mirrors the profile's
    /// X. The placer shifts the host lines by (h, v) and calibrates the
    /// sweep's angle / flips against the final profile.
    /// </summary>
    public readonly record struct SweepPlacement(double AngleRad, bool Flipped, double Horz, double Vert)
    {
        public string Key => $"A{AngleRad * 180 / Math.PI:0.##} F{(Flipped ? 1 : 0)} H{Horz * 12:0.###} V{Vert * 12:0.###}";
    }

    public static SweepPlacement Decompose(Affine2 m)
    {
        bool flipped = m.Det < 0;
        // M = R·F with F = diag(-1, 1) when flipped → R = M·F.
        double ra = flipped ? -m.A : m.A;
        double rc = flipped ? -m.C : m.C;
        return new SweepPlacement(Math.Atan2(rc, ra), flipped, m.Tx, m.Ty);
    }

    // =========================================================================
    // Where the section landed
    // =========================================================================

    /// <summary>
    /// The element's cross-section extents relative to <paramref name="path"/>
    /// (X = toward the room / left of the path, Y = up from the path): the
    /// solids' edges are cut by the plane square to the path at its midpoint
    /// and the crossing points kept when within <paramref name="lateral"/> of
    /// the path (so another segment of the same sweep across a closet cannot
    /// skew it). Field 2026-10-09: the earlier version kept edge VERTICES in
    /// the middle half of the piece — a straight board has vertices only at
    /// its ends, so it never found any and every probe silently used the
    /// bounding-box fallback. When nothing crosses, falls back to the
    /// bounding-box centre (<paramref name="how"/> says which and why).
    /// Null when there's no geometry at all.
    /// </summary>
    public static Bounds2? MeasureSection(Element e, Curve path, out string how, double lateral = double.MaxValue)
    {
        how = "solids";
        var mid  = path.Evaluate(0.5, true);
        var tan  = path.ComputeDerivatives(0.5, true).BasisX;
        var t    = new XYZ(tan.X, tan.Y, 0).Normalize();
        var left = XYZ.BasisZ.CrossProduct(t);

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        void Take(XYZ p)
        {
            var d = p - mid;
            double x = d.DotProduct(left), y = p.Z - mid.Z;
            if (Math.Abs(x) > lateral || Math.Abs(y) > lateral) return;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }

        int solids = 0;
        GeometryElement? geo = null;
        try { geo = e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }); } catch { }
        if (geo != null)
            foreach (var s in Solids(geo))
            {
                solids++;
                foreach (Edge edge in s.Edges)
                {
                    IList<XYZ> pts;
                    try { pts = edge.Tessellate(); } catch { continue; }
                    double prev = 0;
                    for (int i = 0; i < pts.Count; i++)
                    {
                        double sd = (pts[i] - mid).DotProduct(t);   // signed distance from the mid plane
                        if (Math.Abs(sd) < 1e-6) Take(pts[i]);
                        else if (i > 0 && prev * sd < 0 && Math.Abs(prev) >= 1e-6)
                            Take(pts[i - 1] + (pts[i] - pts[i - 1]) * (prev / (prev - sd)));
                        prev = sd;
                    }
                }
            }
        if (minX != double.MaxValue) return new Bounds2(minX, minY, maxX, maxY);

        how = solids == 0 ? "bounding box — no solids" : "bounding box — no solid crosses the probe";
        try
        {
            var bb = e.get_BoundingBox(null);
            if (bb == null) return null;
            var c = (bb.Min + bb.Max) / 2;
            double x = (c - mid).DotProduct(left), y = c.Z - mid.Z;
            return new Bounds2(x, y, x, y);
        }
        catch { return null; }
    }

    private static IEnumerable<Solid> Solids(GeometryElement geo)
    {
        foreach (var o in geo)
        {
            if (o is Solid s && s.Volume > 1e-9) yield return s;
            else if (o is GeometryInstance gi)
                foreach (var inner in Solids(gi.GetInstanceGeometry())) yield return inner;
        }
    }

    public static string Inches(Bounds2 b) =>
        $"X {b.MinX * 12:0.##}..{b.MaxX * 12:0.##}\"  Y {b.MinY * 12:0.##}..{b.MaxY * 12:0.##}\"";

    public static void AppendToLogFile(StringBuilder log)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ====\r\n{log}\r\n");
        }
        catch { /* best effort */ }
    }
}
