// =============================================================================
// CTR.App — one planned piece of trim
// =============================================================================
// The planners' output (RoomTrimPlanner / WallPiecePlanner / MoldingPlanner):
// a straight run along a wall face at level + elevation, room on the LEFT of
// the path, with the miter normals its ends share with their neighbours.
// Consumed by TrimFamily (Cut.Start / Cut.End from the miter normals).
// Historical note: until 2026-09-27 this record was also serialized into
// ExtensibleStorage on DirectShape trim (WallTrimStorage, removed with the
// DirectShape trim tools — git history has it).
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Trim;

public sealed class WallTrimRecord
{
    public TrimMode        Mode           { get; set; } = TrimMode.Base;
    public string          ProfileName    { get; set; } = "";
    public List<CurveLoop> Loops          { get; set; } = new();   // final 2D placement (ft)
    public Curve           Path           { get; set; } = null!;   // model coords, current position
    public ElementId       LevelId        { get; set; } = ElementId.InvalidElementId;
    public double          LevelElevation { get; set; }
    public double          Elevation      { get; set; }
    public ElementId       MaterialId     { get; set; } = ElementId.InvalidElementId;
    public long            RoomId         { get; set; } = -1;
    public List<long>      WallIds        { get; set; } = new();
    /// <summary>The jamb-less opening this reveal piece runs through (−1 for a face piece).</summary>
    public long            OpeningId      { get; set; } = -1;
    public XYZ?            StartMiter     { get; set; }
    public XYZ?            EndMiter       { get; set; }
    public double          ExtendStart    { get; set; }
    public double          ExtendEnd      { get; set; }
    public bool            SquareStart    { get; set; }
    public bool            SquareEnd      { get; set; }
    public double          Depth          { get; set; }

    public WallTrimRecord Clone() => new()
    {
        Mode           = Mode,
        ProfileName    = ProfileName,
        Loops          = Loops.ToList(),
        Path           = Path,
        LevelId        = LevelId,
        LevelElevation = LevelElevation,
        Elevation      = Elevation,
        MaterialId     = MaterialId,
        RoomId         = RoomId,
        WallIds        = WallIds.ToList(),
        OpeningId      = OpeningId,
        StartMiter     = StartMiter,
        EndMiter       = EndMiter,
        ExtendStart    = ExtendStart,
        ExtendEnd      = ExtendEnd,
        SquareStart    = SquareStart,
        SquareEnd      = SquareEnd,
        Depth          = Depth,
    };
}
