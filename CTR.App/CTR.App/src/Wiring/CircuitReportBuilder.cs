// =============================================================================
// CTR.App — Circuit Report (3D Wiring, phase 1)
// =============================================================================
// READ-ONLY dump of everything the planned 3D wire router needs, written as one
// JSON file so the circuiting of a real model can be checked (and the router
// developed) outside Revit. Nothing in the model changes.
//
// WHAT IS READ
//   • Circuits (ElectricalSystem): panel, number, load name, member devices,
//     Revit's own circuit path.
//   • Wires (Electrical.Wire): 2D, view-specific annotation. Only their
//     CONNECTIONS matter (which device each end is attached to, or nothing);
//     the drawn vertices are kept for reference only.
//   • Devices + panels: location, level, host, facing, connectors, the wall
//     they sit in (the host wall, else the nearest wall within 6" of the wall
//     face), the room they serve.
//   • The building the router will route through: walls (location curve,
//     width, vertical extent, joins → adjacency), rooms (finish boundary),
//     ceilings, floors, levels.
//
// TOPOLOGY (per circuit) — CircuitTopology.cs: wires touching end-to-end are
//   one "link"; a link between two devices is a device-to-device run, a link
//   with ONE device and a free end is the HOMERUN (the arrow) — the device the
//   run back to the panel starts from. A walk from the homerun device gives
//   every device its parent (the device it is fed from): the router's order.
//
// DEVICE HEIGHT: the office device families sit AT the level (insertion
// point + connector at 0") with the mounting height set in the family: the
// "Device.Elevation" parameter (instance, else type) is the exact height to
// the TOP of the box above the insertion point → "boxTop" (above the level,
// "boxTopSource" = "Device.Elevation"). The family's visible 3D SOLIDS give
// "box" (world extent) + "boxBottom", and the top too when the parameter is
// missing ("boxTopSource" = "geometry").
//
// WALL: a device on a thin finish / veneer wall (stucco, stone, gyp skin
// modelled as its own wall) is moved to the framed wall directly behind it —
// that is where the box and the cable actually are ("finishWall" keeps the
// skin it was drawn on).
//
// UNITS: Revit internal — FEET, internal (model) coordinates. A level's
// "elevation" is Level.ProjectElevation (internal Z, comparable with every
// point in the file); "displayElevation" is Level.Elevation as Revit shows it.
// =============================================================================

using System.Reflection;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Electrical;

namespace CTR.App.Wiring;

/// <summary>One finding about the circuiting, for the results dialog.</summary>
public sealed record CircuitReportIssue(string Severity, string Code, string? Circuit, string Message);

/// <summary>Counts + issues for the results dialog (the JSON holds everything).</summary>
public sealed class CircuitReportSummary
{
    public int Circuits      { get; set; }
    public int CircuitsReady { get; set; }
    public int Panels        { get; set; }
    public int Devices       { get; set; }
    public int Uncircuited   { get; set; }
    public int Wires         { get; set; }
    public int Walls         { get; set; }
    public int Rooms         { get; set; }
    public int Errors        { get; set; }
    public int Warnings      { get; set; }
    public int Notes         { get; set; }
    public List<CircuitReportIssue> Issues { get; } = new();
}

public static class CircuitReportBuilder
{
    public const string SchemaName    = "ctr.circuitReport";
    public const int    SchemaVersion = 2;

    // A device counts as "in" a wall when its point is within half the wall's
    // width plus this much of the centreline (feet) — i.e. 6" off either face.
    private const double WallSnap = 0.5;

    // Room lookup for a wall device: step this far along its facing direction
    // (feet) so the probe lands inside the room it serves, not on the boundary.
    private const double FacingProbe = 0.25;

    // A wall at most this thick (feet, 2.4") is a finish / veneer skin; a
    // device on one belongs to the framed wall (at least 3" thick) whose face
    // is within the skin's thickness + 1.2" of the device.
    private const double VeneerMaxWidth  = 0.2;
    private const double BackingMinWidth = 0.25;
    private const double BackingGap      = 0.1;

    /// <summary>Family parameter: height from the insertion point to the top of the box.</summary>
    public const string DeviceElevationParam = "Device.Elevation";

    // Device.Elevation and the solid top disagreeing by more than this (feet,
    // 2") is reported — a family whose parameter doesn't drive its geometry.
    private const double ElevationMismatch = 2.0 / 12.0;

    private const int Digits = 4;

    // =========================================================================
    // Entry point
    // =========================================================================

    public static JsonObject Build(Document doc, CircuitReportSummary summary) => Run(doc, summary).Json;

    /// <summary>
    /// Reads the model once and returns both the resolved scene (what the 3D
    /// wiring router works from — the same devices, walls and topology the
    /// report shows) and the report JSON.
    /// </summary>
    internal static (Ctx Scene, JsonObject Json) Run(Document doc, CircuitReportSummary summary)
    {
        var c = new Ctx(doc, summary);

        CollectLevels(c);
        CollectWalls(c);
        CollectRooms(c);
        CollectCircuits(c);
        CollectWires(c);

        // Circuits first: the analysis may pull in devices that only a wire
        // mentions, so the device list is written after it.
        var circuits = new JsonArray();
        foreach (var es in SortedCircuits(c))
        {
            try { circuits.Add(AnalyseCircuit(c, es)); }
            catch (Exception ex)
            {
                c.Issue("error", "readError", c.LabelOf(es.Id.Value),
                    $"Could not read this circuit: {ex.Message}", es.Id.Value);
            }
        }

        // Uncircuited devices go in the device list too (role "uncircuited"),
        // so the report says what they are and where.
        CollectUncircuited(c);

        var devices = new JsonArray();
        foreach (var fi in c.Devices.Values.OrderBy(d => d.Id.Value))
        {
            try { devices.Add(DeviceJson(c, fi)); }
            catch (Exception ex)
            {
                c.Issue("warning", "readError", null,
                    $"Could not read device {fi.Id.Value}: {ex.Message}", fi.Id.Value);
            }
        }

        // Needs every device's room, so after the device list.
        ReportUncircuited(c);
        ReportPanelLess(c);
        ReportDeviceElevation(c);

        var panels   = PanelsJson(c);
        var wires    = WiresJson(c);
        var views    = ViewsJson(c);
        var walls    = WallsJson(c);
        var rooms    = RoomsJson(c);
        var ceilings = CeilingsJson(c);
        var floors   = FloorsJson(c);

        int links = 0;
        try
        {
            links = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).GetElementCount();
        }
        catch { }
        if (links > 0)
            c.Issue("info", "linkedModels", null,
                $"{links} Revit link(s) are loaded. Walls, rooms, ceilings and floors inside links are not read — "
              + "the report only sees this model's own elements.");

        var s = c.Summary;
        s.Circuits = c.Circuits.Count;
        s.Panels   = c.PanelCircuits.Count;
        s.Devices     = c.DeviceCircuits.Count;
        s.Uncircuited = c.Uncircuited.Count;
        s.Wires    = c.Wires.Count;
        s.Walls    = c.Walls.Count;
        s.Rooms    = c.Rooms.Count;

        var json = new JsonObject
        {
            ["schema"]        = SchemaName,
            ["schemaVersion"] = SchemaVersion,
            ["generatedAt"]   = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["tool"]          = "CT | Revit — Circuit Report",
            ["addinVersion"]  = InformationalVersion(),
            ["model"]         = ModelJson(c, links),
            ["units"]         = new JsonObject
            {
                ["length"]      = "feet",
                ["coordinates"] = "Revit internal (model) coordinates",
                ["levelZ"]      = "levels[].elevation = Level.ProjectElevation (internal Z)",
            },
            ["summary"] = new JsonObject
            {
                ["circuits"]      = s.Circuits,
                ["circuitsReady"] = s.CircuitsReady,
                ["panels"]        = s.Panels,
                ["devices"]       = s.Devices,
                ["uncircuitedDevices"] = s.Uncircuited,
                ["wires"]         = s.Wires,
                ["walls"]         = s.Walls,
                ["rooms"]         = s.Rooms,
                ["errors"]        = s.Errors,
                ["warnings"]      = s.Warnings,
                ["notes"]         = s.Notes,
            },
            ["issues"]   = c.Issues,
            ["levels"]   = LevelsJson(c),
            ["panels"]   = panels,
            ["circuits"] = circuits,
            ["devices"]  = devices,
            ["wires"]    = wires,
            ["views"]    = views,
            ["walls"]    = walls,
            ["rooms"]    = rooms,
            ["ceilings"] = ceilings,
            ["floors"]   = floors,
        };
        return (c, json);
    }

    /// <summary>True when the model has at least one circuit (the command's
    /// early-out, so an empty model doesn't prompt for a file first).</summary>
    public static bool HasCircuits(Document doc)
    {
        try
        {
            return new FilteredElementCollector(doc).OfClass(typeof(ElectricalSystem)).FirstElementId()
                   != ElementId.InvalidElementId;
        }
        catch { return false; }
    }

    // =========================================================================
    // Working state
    // =========================================================================

    internal sealed class Ctx
    {
        public Ctx(Document doc, CircuitReportSummary summary) { Doc = doc; Summary = summary; }

        public Document             Doc     { get; }
        public CircuitReportSummary Summary { get; }
        public JsonArray            Issues  { get; } = new();

        public List<LevelInfo>             Levels    { get; } = new();
        public Dictionary<long, LevelInfo> LevelById { get; } = new();
        public Dictionary<long, WallInfo>  Walls     { get; } = new();
        public List<RoomInfo>              Rooms     { get; } = new();

        public List<ElectricalSystem>          Circuits       { get; } = new();
        public Dictionary<long, string>        CircuitLabels  { get; } = new();
        public Dictionary<long, HashSet<long>> CircuitMembers { get; } = new();
        public Dictionary<long, long>          CircuitPanel   { get; } = new();  // circuit → panel id (-1 = none)

        public Dictionary<long, FamilyInstance> Devices        { get; } = new();
        public Dictionary<long, List<long>>     DeviceCircuits { get; } = new();
        public Dictionary<long, List<long>>     PanelCircuits  { get; } = new();
        public Dictionary<long, WireInfo>       Wires          { get; } = new();

        /// <summary>Electrical devices on no circuit (listed with role "uncircuited").</summary>
        public HashSet<long> Uncircuited { get; } = new();
        /// <summary>Devices with no Device.Elevation parameter, and those whose geometry disagrees with it.</summary>
        public List<long> NoDeviceElevation   { get; } = new();
        public List<long> ElevationMismatches { get; } = new();
        /// <summary>Circuits with no panel — reported after the devices, with their rooms.</summary>
        public List<long> PanelLess { get; } = new();
        /// <summary>"Bedroom 4 (L2)" per device, for issue messages.</summary>
        public Dictionary<long, string> DeviceWhere { get; } = new();

        /// <summary>Typed per-device / per-circuit results (the router reads these).</summary>
        public Dictionary<long, DeviceInfo>  DeviceInfos  { get; } = new();
        public Dictionary<long, CircuitInfo> CircuitInfos { get; } = new();

        public string LabelOf(long circuitId)
            => CircuitLabels.TryGetValue(circuitId, out var l) ? l : $"Circuit id {circuitId}";

        public void Issue(string severity, string code, string? circuit, string message, params long[] ids)
        {
            Issues.Add(new JsonObject
            {
                ["severity"] = severity,
                ["code"]     = code,
                ["circuit"]  = circuit,
                ["message"]  = message,
                ["elements"] = Ids(ids),
            });
            switch (severity)
            {
                case "error":   Summary.Errors++;   break;
                case "warning": Summary.Warnings++; break;
                default:        Summary.Notes++;    break;
            }
            Summary.Issues.Add(new CircuitReportIssue(severity, code, circuit, message));
        }

        public void AddDevice(FamilyInstance fi)
        {
            Devices[fi.Id.Value] = fi;
        }
    }

    internal sealed class LevelInfo
    {
        public LevelInfo(Level level) { Level = level; Z = level.ProjectElevation; }
        public Level  Level { get; }
        public double Z     { get; }
    }

    internal sealed class WallInfo
    {
        public WallInfo(Wall wall, Curve curve) { Wall = wall; Curve = curve; }
        public Wall   Wall  { get; }
        public Curve  Curve { get; }
        public double Width { get; set; }
        public double ZMin  { get; set; }
        public double ZMax  { get; set; }
        public XYZ    Orientation { get; set; } = XYZ.BasisY;
        public List<long>    JoinsAtStart { get; } = new();
        public List<long>    JoinsAtEnd   { get; } = new();
        public HashSet<long> Adjacent     { get; } = new();
        public List<long>    DeviceIds    { get; } = new();
        public HashSet<long> RoomIds      { get; } = new();
    }

    internal sealed class RoomInfo
    {
        public RoomInfo(Room room) { Room = room; }
        public Room Room    { get; }
        public long LevelId { get; set; } = -1;
        public List<List<(double X, double Y)>> Loops { get; } = new();
        public HashSet<long> BoundingWalls { get; } = new();
        public List<long>    DeviceIds     { get; } = new();
    }

    internal sealed class WireInfo
    {
        public WireInfo(Wire wire, long viewId)
        {
            Wire = wire;
            Topo = new TopoWire(wire.Id.Value, viewId);
        }
        public Wire       Wire     { get; }
        public TopoWire   Topo     { get; }
        public long       Id       => Topo.Id;
        public long       ViewId   => Topo.ViewId;
        public List<long> Circuits { get; } = new();
        public List<XYZ?> EndPoints { get; } = new();   // parallel to Topo.Ends
    }

    /// <summary>A device / panel as resolved for the report (world Z throughout).</summary>
    internal sealed class DeviceInfo
    {
        public DeviceInfo(FamilyInstance instance, string name) { Instance = instance; Name = name; }
        public FamilyInstance Instance { get; }
        public long       Id      => Instance.Id.Value;
        public string     Name    { get; }
        public XYZ?       Point   { get; set; }
        public LevelInfo? Level   { get; set; }
        public double?    TopZ    { get; set; }
        public double?    BottomZ { get; set; }
        public WallInfo?  Wall    { get; set; }
        /// <summary>Position along <see cref="Wall"/>'s location curve from its start (feet).</summary>
        public double     Along   { get; set; }
        public string?    Where   { get; set; }
    }

    /// <summary>A circuit as analysed for the report.</summary>
    internal sealed class CircuitInfo
    {
        public CircuitInfo(long id, string label, long panelId, string status, CircuitTopologyResult topo)
        {
            Id = id; Label = label; PanelId = panelId; Status = status; Topo = topo;
        }
        public long   Id      { get; }
        public string Label   { get; }
        public long   PanelId { get; }
        public string Status  { get; }
        public CircuitTopologyResult Topo { get; }
        public string? LoadName  { get; set; }
        public string? PanelName { get; set; }
        public int     Devices   { get; set; }
    }

    // =========================================================================
    // Collect: levels, walls, rooms
    // =========================================================================

    private static void CollectLevels(Ctx c)
    {
        foreach (var l in new FilteredElementCollector(c.Doc).OfClass(typeof(Level)).Cast<Level>())
        {
            try
            {
                var li = new LevelInfo(l);
                c.Levels.Add(li);
                c.LevelById[l.Id.Value] = li;
            }
            catch { }
        }
        c.Levels.Sort((a, b) => a.Z.CompareTo(b.Z));
    }

    private static void CollectWalls(Ctx c)
    {
        foreach (var w in new FilteredElementCollector(c.Doc).OfClass(typeof(Wall)).Cast<Wall>())
        {
            try
            {
                if (w.Location is not LocationCurve lc || lc.Curve == null) continue;
                var curve = lc.Curve;
                var wi = new WallInfo(w, curve)
                {
                    Width       = Try(() => (double?)w.Width) ?? 0.0,
                    Orientation = Try(() => w.Orientation) ?? XYZ.BasisY,
                };

                var bb = Try(() => w.get_BoundingBox(null));
                double z0 = curve.GetEndPoint(0).Z;
                wi.ZMin = bb?.Min.Z ?? z0;
                wi.ZMax = bb?.Max.Z ?? z0;

                AddJoins(lc, 0, w.Id, wi.JoinsAtStart);
                AddJoins(lc, 1, w.Id, wi.JoinsAtEnd);

                c.Walls[w.Id.Value] = wi;
            }
            catch { /* a wall we can't read is simply not in the report */ }
        }

        // Adjacency is symmetric: a T-junction lists the through-wall only at
        // the joining wall's end, so mirror every join onto the other wall.
        foreach (var wi in c.Walls.Values)
        {
            foreach (long j in wi.JoinsAtStart.Concat(wi.JoinsAtEnd))
            {
                wi.Adjacent.Add(j);
                if (c.Walls.TryGetValue(j, out var other))
                    other.Adjacent.Add(wi.Wall.Id.Value);
            }
        }
    }

    private static void AddJoins(LocationCurve lc, int end, ElementId self, List<long> into)
    {
        try
        {
            foreach (Element e in lc.get_ElementsAtJoin(end))
            {
                if (e is Wall && e.Id != self && !into.Contains(e.Id.Value))
                    into.Add(e.Id.Value);
            }
        }
        catch { }
    }

    private static void CollectRooms(Ctx c)
    {
        var opts = new SpatialElementBoundaryOptions
        {
            SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish,
        };

        int unplaced = 0;
        foreach (var room in new FilteredElementCollector(c.Doc)
                     .OfCategory(BuiltInCategory.OST_Rooms)
                     .WhereElementIsNotElementType()
                     .OfType<Room>())
        {
            try
            {
                if (room.Area <= 1e-6) { unplaced++; continue; }

                var ri = new RoomInfo(room) { LevelId = room.LevelId.Value };
                var segs = room.GetBoundarySegments(opts);
                if (segs != null)
                {
                    foreach (var loop in segs)
                    {
                        var pts = new List<(double X, double Y)>();
                        foreach (var seg in loop)
                        {
                            var crv = seg.GetCurve();
                            var tess = crv.Tessellate();
                            // Every curve's last point is the next curve's first.
                            for (int i = 0; i < tess.Count - 1; i++)
                                pts.Add((tess[i].X, tess[i].Y));

                            if (seg.ElementId != ElementId.InvalidElementId)
                            {
                                ri.BoundingWalls.Add(seg.ElementId.Value);
                                if (c.Walls.TryGetValue(seg.ElementId.Value, out var wi))
                                    wi.RoomIds.Add(room.Id.Value);
                            }
                        }
                        if (pts.Count >= 3) ri.Loops.Add(pts);
                    }
                }
                c.Rooms.Add(ri);
            }
            catch { }
        }

        if (unplaced > 0)
            c.Issue("info", "unplacedRooms", null,
                $"{unplaced} room(s) are unplaced or not enclosed and were skipped.");
    }

    // =========================================================================
    // Collect: circuits + wires
    // =========================================================================

    private static void CollectCircuits(Ctx c)
    {
        foreach (var es in new FilteredElementCollector(c.Doc)
                     .OfClass(typeof(ElectricalSystem))
                     .Cast<ElectricalSystem>())
        {
            long cid = es.Id.Value;
            c.Circuits.Add(es);

            var panel   = Try(() => es.BaseEquipment);
            long panelId = panel?.Id.Value ?? -1;
            c.CircuitPanel[cid] = panelId;

            var members = new HashSet<long>();
            var set = Try(() => es.Elements);
            if (set != null)
            {
                foreach (Element e in set)
                {
                    if (e is not FamilyInstance fi || fi.Id.Value == panelId) continue;
                    members.Add(fi.Id.Value);
                    c.AddDevice(fi);
                    ListFor(c.DeviceCircuits, fi.Id.Value).Add(cid);
                }
            }
            c.CircuitMembers[cid] = members;

            if (panel != null)
            {
                c.AddDevice(panel);
                ListFor(c.PanelCircuits, panelId).Add(cid);
            }

            string? panelName = Try(() => es.PanelName);
            if (string.IsNullOrWhiteSpace(panelName) || panelName!.StartsWith("<")) panelName = PanelNameOf(panel);
            string? number = Try(() => es.CircuitNumber);
            if (number != null && number.StartsWith("<")) number = null;   // "<unnamed>" = no panel slot
            c.CircuitLabels[cid] =
                  panel == null ? $"Unassigned circuit {cid}"
                : !string.IsNullOrWhiteSpace(panelName) && !string.IsNullOrWhiteSpace(number) ? $"{panelName}-{number}"
                : !string.IsNullOrWhiteSpace(number) ? $"Circuit {number}"
                : $"Circuit id {cid}";
        }
    }

    private static void CollectWires(Ctx c)
    {
        foreach (var w in new FilteredElementCollector(c.Doc).OfClass(typeof(Wire)).Cast<Wire>())
        {
            try
            {
                var wi = new WireInfo(w, w.OwnerViewId.Value);

                var systems = Try(() => w.GetMEPSystems());
                if (systems != null)
                {
                    foreach (var sid in systems)
                        if (c.CircuitMembers.ContainsKey(sid.Value))
                            wi.Circuits.Add(sid.Value);
                }

                var conns = Try(() => w.ConnectorManager?.Connectors);
                if (conns != null)
                {
                    foreach (Connector con in conns)
                    {
                        if (Try(() => (ConnectorType?)con.ConnectorType) == ConnectorType.Logical) continue;

                        var end = new TopoEnd();
                        if (Try(() => (bool?)con.IsConnected) == true)
                        {
                            foreach (Connector r in con.AllRefs)
                            {
                                var owner = Try(() => r.Owner);
                                if (owner == null || owner.Id == w.Id || owner is MEPSystem) continue;
                                if (Try(() => (ConnectorType?)r.ConnectorType) == ConnectorType.Logical) continue;

                                if (owner is Wire) end.Wires.Add(owner.Id.Value);
                                else               end.Elements.Add(owner.Id.Value);
                            }
                        }
                        wi.Topo.Ends.Add(end);
                        wi.EndPoints.Add(Try(() => con.Origin));
                    }
                }

                c.Wires[wi.Id] = wi;

                if (wi.Circuits.Count == 0)
                    c.Issue("warning", "wireNoCircuit", null,
                        $"Wire {wi.Id} belongs to no circuit and is ignored.", wi.Id);
            }
            catch (Exception ex)
            {
                c.Issue("warning", "readError", null, $"Could not read wire {w.Id.Value}: {ex.Message}", w.Id.Value);
            }
        }
    }

    // =========================================================================
    // Circuit topology
    // =========================================================================

    private static JsonObject AnalyseCircuit(Ctx c, ElectricalSystem es)
    {
        long cid     = es.Id.Value;
        string label = c.LabelOf(cid);
        long panelId = c.CircuitPanel[cid];
        var members  = c.CircuitMembers[cid];
        var wires    = c.Wires.Values.Where(w => w.Circuits.Contains(cid)).OrderBy(w => w.Id).ToList();

        var topo = CircuitTopology.Analyse(members, panelId, wires.Select(w => w.Topo).ToList());

        // Devices only a wire mentions (not on this circuit) still go in the
        // device list so every id in the file resolves.
        foreach (long id in topo.Foreign)
            if (!c.Devices.ContainsKey(id) && c.Doc.GetElement(new ElementId(id)) is FamilyInstance extra)
                c.AddDevice(extra);

        foreach (var n in topo.Notes)
            c.Issue(n.Severity, n.Code, label, n.Message, n.Ids);

        // ---- Status -------------------------------------------------------------
        string status;
        if (panelId < 0)
        {
            status = "noPanel";
            c.PanelLess.Add(cid);   // reported with its rooms once the devices are resolved
        }
        else if (members.Count == 0)
        {
            status = "empty";
            c.Issue("info", "emptyCircuit", label, "The circuit has no devices.", cid);
        }
        else if (wires.Count == 0)
        {
            status = "noWires";
            c.Issue("warning", "noWires", label,
                $"No wires are drawn for this circuit ({members.Count} device(s)).", cid);
        }
        else if (topo.Homeruns.Count == 0)
        {
            status = "noHomerun";
            c.Issue("error", "noHomerun", label,
                "Wires are drawn but none has a homerun arrow (a free end), so the run to the panel can't start.",
                wires.Select(w => w.Id).ToArray());
        }
        else
        {
            status = "ready";
            if (topo.Homeruns.Count > 1)
            {
                status = "incomplete";
                var devs = topo.Homeruns.Select(h => h.Device).ToArray();
                c.Issue("warning", "multipleHomeruns", label,
                    $"{devs.Length} different devices carry a homerun: {string.Join(", ", devs)}.", devs);
            }
            if (topo.Unwired.Count > 0)
            {
                status = "incomplete";
                c.Issue("warning", "unwiredDevices", label,
                    $"{topo.Unwired.Count} device(s) on the circuit have no wire: {string.Join(", ", topo.Unwired)}.",
                    topo.Unwired.ToArray());
            }
            if (topo.Unreached.Count > 0)
            {
                status = "incomplete";
                c.Issue("warning", "disconnectedDevices", label,
                    $"{topo.Unreached.Count} wired device(s) can't be reached from the homerun device: {string.Join(", ", topo.Unreached)}.",
                    topo.Unreached.ToArray());
            }
        }

        if (topo.Foreign.Count > 0)
            c.Issue("info", "foreignDevice", label,
                $"Wires connect to device(s) that are not on this circuit: {string.Join(", ", topo.Foreign)}.",
                topo.Foreign.ToArray());
        if (topo.HasLoop)
            c.Issue("info", "wireLoop", label,
                "The wires form a loop — normal for 3-way switches and switch legs. Every wire is a cable and is routed on its own.",
                cid);

        var wireViews = wires.Select(w => w.ViewId).Distinct().OrderBy(x => x).ToList();
        if (wireViews.Count > 1)
            c.Issue("info", "wiresInSeveralViews", label,
                $"Wires for this circuit are drawn in {wireViews.Count} views; duplicates are merged.",
                wireViews.ToArray());

        if (status == "ready") c.Summary.CircuitsReady++;

        c.CircuitInfos[cid] = new CircuitInfo(cid, label, panelId, status, topo)
        {
            LoadName  = Try(() => es.LoadName),
            PanelName = panelId >= 0 && c.Devices.TryGetValue(panelId, out var panelFi) ? PanelNameOf(panelFi) : null,
            Devices   = members.Count,
        };

        // ---- JSON ------------------------------------------------------------------
        var o = new JsonObject
        {
            ["id"]         = cid,
            ["label"]      = label,
            ["number"]     = Try(() => es.CircuitNumber),
            ["loadName"]   = Try(() => es.LoadName),
            ["panel"]      = panelId < 0 ? null : (JsonNode)panelId,
            ["panelName"]  = Try(() => es.PanelName),
            ["systemType"] = Try(() => es.SystemType.ToString()),
            ["status"]     = status,
        };

        double? volts = Try(() => (double?)UnitUtils.ConvertFromInternalUnits(es.Voltage, UnitTypeId.Volts));
        if (volts.HasValue) o["voltage"] = Num(volts.Value);
        int? poles = Try(() => (int?)es.PolesNumber);
        if (poles.HasValue) o["poles"] = poles.Value;
        double? amps = Try(() => (double?)UnitUtils.ConvertFromInternalUnits(es.Rating, UnitTypeId.Amperes));
        if (amps.HasValue) o["rating"] = Num(amps.Value);
        o["wireSize"] = Try(() => es.WireSizeString);
        double? len = Try(() => (double?)es.Length);
        if (len.HasValue) o["revitLength"] = Num(len.Value);
        o["circuitPathMode"] = Try(() => es.CircuitPathMode.ToString());

        var path = Try(() => es.GetCircuitPath());
        if (path != null && path.Count > 0)
            o["revitCircuitPath"] = new JsonArray(path.Select(p => (JsonNode?)Pt(p)).ToArray());

        o["devices"]   = Ids(members.OrderBy(x => x));
        o["wires"]     = Ids(wires.Select(w => w.Id));
        o["wireViews"] = Ids(wireViews);

        o["homeruns"] = new JsonArray(topo.Homeruns.Select(h => (JsonNode?)new JsonObject
        {
            ["device"] = h.Device,
            ["kind"]   = h.Arrow ? "arrow" : "wiredToPanel",
            ["wires"]  = Ids(h.Wires),
            ["views"]  = Ids(h.Views),
        }).ToArray());

        o["links"] = new JsonArray(topo.Links.Select(l => (JsonNode?)new JsonObject
        {
            ["a"]     = l.A,
            ["b"]     = l.B,
            ["wires"] = Ids(l.Wires),
            ["views"] = Ids(l.Views),
        }).ToArray());

        o["order"] = new JsonArray(topo.Order.Select(s => (JsonNode?)new JsonObject
        {
            ["device"]  = s.Device,
            ["parent"]  = s.Parent.HasValue ? (JsonNode)s.Parent.Value : null,
            ["depth"]   = s.Depth,
            ["homerun"] = !s.Parent.HasValue,
        }).ToArray());

        o["unwiredDevices"]   = Ids(topo.Unwired);
        o["unreachedDevices"] = Ids(topo.Unreached);
        return o;
    }

    /// <summary>Panel name, then natural circuit number ("2" before "10").</summary>
    private static IEnumerable<ElectricalSystem> SortedCircuits(Ctx c)
        => c.Circuits
            .OrderBy(es => Try(() => es.PanelName) ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(es => LeadingInt(Try(() => es.CircuitNumber)))
            .ThenBy(es => Try(() => es.CircuitNumber) ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(es => es.Id.Value);

    private static int LeadingInt(string? s)
    {
        if (string.IsNullOrEmpty(s)) return int.MaxValue;
        int i = 0, n = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        int start = i;
        while (i < s.Length && char.IsDigit(s[i]) && i - start < 9) n = n * 10 + (s[i++] - '0');
        return i == start ? int.MaxValue : n;
    }

    // =========================================================================
    // Devices
    // =========================================================================

    private static JsonObject DeviceJson(Ctx c, FamilyInstance fi)
    {
        long id = fi.Id.Value;
        bool isPanel  = c.PanelCircuits.ContainsKey(id);
        bool isDevice = c.DeviceCircuits.ContainsKey(id);

        var p = PointOf(fi);
        var info = new DeviceInfo(fi, $"{Try(() => fi.Symbol?.Name) ?? "Device"} {id}") { Point = p };
        var o = new JsonObject
        {
            ["id"]       = id,
            ["uniqueId"] = fi.UniqueId,
            ["role"]     = isPanel && isDevice ? "panel+device" : isPanel ? "panel"
                         : c.Uncircuited.Contains(id) ? "uncircuited" : "device",
            ["category"] = fi.Category?.Name,
            ["family"]   = Try(() => fi.Symbol?.FamilyName),
            ["type"]     = Try(() => fi.Symbol?.Name),
            ["mark"]     = StringParam(fi, BuiltInParameter.ALL_MODEL_MARK),
            ["point"]    = p == null ? null : Pt(p),
        };

        var bb = Try(() => fi.get_BoundingBox(null));
        if (bb != null) o["bbox"] = Box(bb.Min, bb.Max);

        var facing = Try(() => fi.FacingOrientation);
        if (facing != null) o["facing"] = Pt(facing);

        // ---- Level ------------------------------------------------------------------
        var (level, levelSource) = LevelOf(c, fi, p);
        info.Level = level;
        if (level != null)
        {
            o["level"]       = level.Level.Id.Value;
            o["levelSource"] = levelSource;
            if (p != null) o["heightAboveLevel"] = Num(p.Z - level.Z);
        }
        double? elevParam = DoubleParam(fi, BuiltInParameter.INSTANCE_ELEVATION_PARAM);
        if (elevParam.HasValue) o["elevationFromLevelParam"] = Num(elevParam.Value);

        // ---- The box: Device.Elevation for the top, the 3D solids for the rest ----------------
        var (devElev, devElevSource) = DeviceElevation(fi);
        var box = SolidExtent(fi);
        info.TopZ    = devElev.HasValue && p != null ? p.Z + devElev.Value : box?.Max.Z;
        info.BottomZ = box?.Min.Z;
        if (devElev.HasValue)
        {
            o["deviceElevation"]       = Num(devElev.Value);
            o["deviceElevationSource"] = devElevSource;
        }
        if (box != null) o["box"] = Box(box.Value.Min, box.Value.Max);

        if (level != null && p != null)
        {
            double? top = null;
            if (devElev.HasValue)
            {
                top = p.Z + devElev.Value - level.Z;
                o["boxTopSource"] = "Device.Elevation";
            }
            else if (box != null)
            {
                top = box.Value.Max.Z - level.Z;
                o["boxTopSource"] = "geometry";
            }
            if (top.HasValue) o["boxTop"] = Num(top.Value);
            if (box != null) o["boxBottom"] = Num(box.Value.Min.Z - level.Z);

            bool isLoad = c.DeviceCircuits.ContainsKey(id) && !c.PanelCircuits.ContainsKey(id);   // circuited loads only
            if (isLoad && !devElev.HasValue) c.NoDeviceElevation.Add(id);
            if (isLoad && devElev.HasValue && box != null
                && Math.Abs(box.Value.Max.Z - (p.Z + devElev.Value)) > ElevationMismatch)
                c.ElevationMismatches.Add(id);
        }

        // ---- Host ---------------------------------------------------------------------
        var host = Try(() => fi.Host);
        if (host != null)
        {
            o["host"] = new JsonObject
            {
                ["id"]       = host.Id.Value,
                ["class"]    = host.GetType().Name,
                ["category"] = host.Category?.Name,
            };
            if (host is RevitLinkInstance)
                c.Issue("info", "linkedHost", null,
                    $"Device {id} is hosted on an element inside a linked model; its wall can't be resolved.", id);
        }

        // ---- Connectors ----------------------------------------------------------------
        var conns = Try(() => fi.MEPModel?.ConnectorManager?.Connectors);
        if (conns != null)
        {
            var arr = new JsonArray();
            foreach (Connector con in conns)
            {
                var origin = Try(() => con.Origin);
                var domain = Try(() => (Domain?)con.Domain);
                var co = new JsonObject
                {
                    ["point"]     = origin == null ? null : Pt(origin),
                    ["domain"]    = domain?.ToString(),
                    ["connected"] = Try(() => (bool?)con.IsConnected),
                };
                if (domain == Domain.DomainElectrical)
                    co["systemType"] = Try(() => con.ElectricalSystemType.ToString());
                arr.Add(co);
            }
            o["connectors"] = arr;
        }

        // ---- Wall + room -------------------------------------------------------------------
        if (p != null)
        {
            var (wall, outward, wallInfo, along) = WallOf(c, fi, host, p);
            if (wall != null) o["wall"] = wall;
            info.Wall  = wallInfo;
            info.Along = along;

            var room = RoomOf(c, fi, p, outward, facing, level);
            if (room != null) o["room"] = room;

            string where = room?["name"]?.GetValue<string>() ?? "outside";
            c.DeviceWhere[id] = level != null ? $"{where} ({level.Level.Name})" : where;
            info.Where = c.DeviceWhere[id];
        }

        c.DeviceInfos[id] = info;

        o["circuits"]    = Ids(c.DeviceCircuits.TryGetValue(id, out var cs) ? cs : Enumerable.Empty<long>());
        o["feedsCircuits"] = Ids(c.PanelCircuits.TryGetValue(id, out var fc) ? fc : Enumerable.Empty<long>());
        return o;
    }

    /// <summary>
    /// World extent of the element's visible 3D solids (nested families
    /// included), or null when it has none. Symbolic lines, annotation and
    /// invisible solids don't count, so this is the device box itself.
    /// </summary>
    private static (XYZ Min, XYZ Max)? SolidExtent(Element e)
    {
        try
        {
            var geo = e.get_Geometry(new Options
            {
                DetailLevel              = ViewDetailLevel.Fine,
                ComputeReferences        = false,
                IncludeNonVisibleObjects = false,
            });
            if (geo == null) return null;

            double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue;
            double x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
            bool any = false;

            void Walk(GeometryElement ge, int depth)
            {
                if (depth > 8) return;
                foreach (var obj in ge)
                {
                    if (obj is GeometryInstance gi)
                    {
                        var inner = gi.GetInstanceGeometry();
                        if (inner != null) Walk(inner, depth + 1);
                    }
                    else if (obj is Solid s && s.Volume > 1e-9)
                    {
                        foreach (Edge edge in s.Edges)
                            foreach (var pt in edge.Tessellate())
                            {
                                any = true;
                                x0 = Math.Min(x0, pt.X); y0 = Math.Min(y0, pt.Y); z0 = Math.Min(z0, pt.Z);
                                x1 = Math.Max(x1, pt.X); y1 = Math.Max(y1, pt.Y); z1 = Math.Max(z1, pt.Z);
                            }
                    }
                }
            }

            Walk(geo, 0);
            return any ? (new XYZ(x0, y0, z0), new XYZ(x1, y1, z1)) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// The "Device.Elevation" length parameter — instance first, then type —
    /// or null when the family doesn't have it (or it isn't a length).
    /// </summary>
    private static (double? Value, string? Source) DeviceElevation(FamilyInstance fi)
    {
        var v = LengthParam(fi, DeviceElevationParam);
        if (v.HasValue) return (v, "instance");
        var sym = Try(() => fi.Symbol);
        if (sym != null)
        {
            v = LengthParam(sym, DeviceElevationParam);
            if (v.HasValue) return (v, "type");
        }
        return (null, null);
    }

    private static double? LengthParam(Element e, string name)
        => Try(() =>
        {
            var prm = e.LookupParameter(name);
            return prm != null && prm.HasValue && prm.StorageType == StorageType.Double
                ? prm.AsDouble() : (double?)null;
        });

    private static XYZ? PointOf(FamilyInstance fi)
    {
        if (Try(() => fi.Location) is LocationPoint lp)
        {
            var pt = Try(() => lp.Point);
            if (pt != null) return pt;
        }
        var bb = Try(() => fi.get_BoundingBox(null));
        return bb == null ? null : (bb.Min + bb.Max) * 0.5;
    }

    private static (LevelInfo? Level, string Source) LevelOf(Ctx c, FamilyInstance fi, XYZ? p)
    {
        long lid = Try(() => (long?)fi.LevelId.Value) ?? -1;
        if (c.LevelById.TryGetValue(lid, out var li)) return (li, "instance");

        if (Try(() => fi.Host) is Level hostLevel && c.LevelById.TryGetValue(hostLevel.Id.Value, out li))
            return (li, "host");

        foreach (var bip in new[]
                 {
                     BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
                     BuiltInParameter.FAMILY_LEVEL_PARAM,
                     BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM,
                     BuiltInParameter.SCHEDULE_LEVEL_PARAM,
                 })
        {
            var id = Try(() => fi.get_Parameter(bip)?.AsElementId());
            if (id != null && c.LevelById.TryGetValue(id.Value, out li)) return (li, "parameter");
        }

        if (p != null)
        {
            // Highest level at or below the device.
            LevelInfo? below = null;
            foreach (var l in c.Levels)
                if (l.Z <= p.Z + 0.01) below = l;
            if (below != null) return (below, "nearestBelow");
        }
        return (null, "none");
    }

    /// <summary>
    /// The wall the device sits in: its host wall, else — for devices not on a
    /// ceiling / floor / roof — the nearest wall whose face is within 6" and
    /// whose height spans the device. Also records the device on the wall.
    /// </summary>
    private static (JsonObject? Wall, XYZ? Outward, WallInfo? Info, double Along) WallOf(
        Ctx c, FamilyInstance fi, Element? host, XYZ p)
    {
        WallInfo? best = null;
        WallMeasure bestM = default;
        string source = "host";

        if (host is Wall hw && c.Walls.TryGetValue(hw.Id.Value, out var hostWall))
        {
            best  = hostWall;
            bestM = Measure(hostWall, p);
        }
        else if (host is not Ceiling && host is not Floor && host is not RoofBase)
        {
            source = "nearest";
            double bestD = double.MaxValue;
            foreach (var wi in c.Walls.Values)
            {
                if (p.Z < wi.ZMin - 0.1 || p.Z > wi.ZMax + 0.1) continue;
                var m = Measure(wi, p);
                if (!m.Valid || m.Distance > wi.Width / 2 + WallSnap || m.Distance >= bestD) continue;
                best = wi; bestM = m; bestD = m.Distance;
            }
        }

        if (best == null || !bestM.Valid) return (null, null, null, 0);

        // A finish / veneer skin: the box and the cable are in the framed wall behind it.
        WallInfo? finish = null;
        if (best.Width <= VeneerMaxWidth)
        {
            var backing = BackingWall(c, best, p);
            if (backing != null)
            {
                var m = Measure(backing, p);
                if (m.Valid)
                {
                    finish = best;
                    best   = backing;
                    bestM  = m;
                    source = "backing";
                }
            }
        }

        best.DeviceIds.Add(fi.Id.Value);
        var json = new JsonObject
        {
            ["id"]         = best.Wall.Id.Value,
            ["source"]     = source,
            ["offset"]     = Num(bestM.Distance),
            ["side"]       = bestM.Side,
            ["along"]      = Num(bestM.Along),
            ["wallLength"] = Num(best.Curve.Length),
        };
        if (finish != null) json["finishWall"] = finish.Wall.Id.Value;
        return (json, bestM.Outward, best, bestM.Along);
    }

    /// <summary>
    /// The framed wall behind a finish skin: at least 3" thick, parallel to the
    /// skin, spanning the device's height, with its face within the skin's
    /// thickness + 1.2" of the device. Closest face wins.
    /// </summary>
    private static WallInfo? BackingWall(Ctx c, WallInfo skin, XYZ p)
    {
        var skinDir = Direction(skin.Curve);
        if (skinDir == null) return null;

        WallInfo? best = null;
        double bestGap = double.MaxValue;
        foreach (var wi in c.Walls.Values)
        {
            if (wi == skin || wi.Width < BackingMinWidth) continue;
            if (p.Z < wi.ZMin - 0.1 || p.Z > wi.ZMax + 0.1) continue;
            var dir = Direction(wi.Curve);
            if (dir == null || Math.Abs(dir.CrossProduct(skinDir).Z) > 0.035) continue;   // not parallel (2°)

            var m = Measure(wi, p);
            if (!m.Valid) continue;
            double gap = m.Distance - wi.Width / 2;   // device to the wall's face
            if (gap > skin.Width + BackingGap || gap >= bestGap) continue;
            best = wi; bestGap = gap;
        }
        return best;
    }

    /// <summary>Plan unit direction of a straight wall, else null (arcs aren't paired).</summary>
    private static XYZ? Direction(Curve curve)
    {
        if (curve is not Line) return null;
        var v = Flat(curve.GetEndPoint(1) - curve.GetEndPoint(0));
        return v.GetLength() < 1e-9 ? null : v.Normalize();
    }

    /// <param name="Outward">Plan unit vector from the wall centreline toward
    /// the device's side (null when the device sits on the centreline) — the
    /// direction of the room the device serves.</param>
    private readonly record struct WallMeasure(bool Valid, double Distance, double Along, string Side, XYZ? Outward);

    /// <summary>
    /// Plan distance from <paramref name="p"/> to the wall's location line,
    /// distance along the wall from its start, and which side of the
    /// centreline the point is on (the wall's Orientation points to its
    /// exterior side).
    /// </summary>
    private static WallMeasure Measure(WallInfo wi, XYZ p)
    {
        try
        {
            var curve = wi.Curve;
            var flat  = new XYZ(p.X, p.Y, curve.GetEndPoint(0).Z);
            var ir    = curve.Project(flat);
            if (ir == null) return default;

            var closest = ir.XYZPoint;
            var d       = flat - closest;
            double dist = d.GetLength();
            double along = curve.ComputeNormalizedParameter(ir.Parameter) * curve.Length;

            // The exterior normal at the closest point: the wall's Orientation
            // for straight walls, the radial direction (signed to agree with
            // Orientation at the midpoint) for arcs.
            var normal = wi.Orientation;
            if (curve is Arc arc)
            {
                var radialMid = Flat(arc.Evaluate(0.5, true) - arc.Center);
                var radialHere = Flat(closest - arc.Center);
                if (radialMid.GetLength() > 1e-9 && radialHere.GetLength() > 1e-9)
                {
                    double sign = wi.Orientation.DotProduct(radialMid.Normalize()) >= 0 ? 1 : -1;
                    normal = radialHere.Normalize() * sign;
                }
            }

            double dot = d.DotProduct(normal);
            string side = dist < 1e-3 ? "center" : dot > 0 ? "exterior" : "interior";
            var outward = dist < 1e-3 ? null : Flat(d).Normalize();
            return new WallMeasure(true, dist, along, side, outward);
        }
        catch { return default; }
    }

    /// <summary>
    /// The room the device serves: a plan point-in-room test (rooms on the
    /// device's level only, when it is known) at a probe stepped off the wall
    /// toward the device's side, then along the device's facing, then at the
    /// device point itself; last Revit's own FamilyInstance.Room. The wall
    /// probe comes first because a wall device sits ON the room boundary and a
    /// face-hosted family's facing can point up rather than into the room.
    /// </summary>
    private static JsonObject? RoomOf(Ctx c, FamilyInstance fi, XYZ p, XYZ? outward, XYZ? facing, LevelInfo? level)
    {
        var probes = new List<XYZ>();
        if (outward != null) probes.Add(p + outward * FacingProbe);
        if (facing != null && Math.Abs(facing.Z) < 0.5)
        {
            var f = Flat(facing);
            if (f.GetLength() > 1e-9) probes.Add(p + f.Normalize() * FacingProbe);
        }
        probes.Add(p);

        long levelId = level?.Level.Id.Value ?? -1;
        var ordered = c.Rooms.OrderBy(r => r.LevelId == levelId ? 0 : 1).ToList();

        foreach (var probe in probes)
        {
            foreach (var ri in ordered)
            {
                if (levelId >= 0 && ri.LevelId != levelId) continue;   // plan hit on another floor
                if (!Contains(ri, probe.X, probe.Y)) continue;
                ri.DeviceIds.Add(fi.Id.Value);
                return RoomRef(ri.Room, "plan");
            }
        }

        var r = Try(() => fi.Room);
        if (r != null)
        {
            c.Rooms.FirstOrDefault(x => x.Room.Id == r.Id)?.DeviceIds.Add(fi.Id.Value);
            return RoomRef(r, "instance");
        }
        return null;
    }

    private static JsonObject RoomRef(Room r, string source) => new()
    {
        ["id"]     = r.Id.Value,
        ["number"] = Try(() => r.Number),
        ["name"]   = RoomName(r),
        ["source"] = source,
    };

    /// <summary>Even-odd point-in-polygon over every boundary loop (holes included).</summary>
    private static bool Contains(RoomInfo ri, double x, double y)
    {
        bool inside = false;
        foreach (var loop in ri.Loops)
        {
            for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            {
                var (xi, yi) = loop[i];
                var (xj, yj) = loop[j];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                    inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// Electrical devices with an electrical connector that are on no circuit —
    /// the router can't route them. They join the device list (role
    /// "uncircuited"). Equipment (panels) is skipped: a main panel is a
    /// source, never a load.
    /// </summary>
    private static void CollectUncircuited(Ctx c)
    {
        var cats = new List<BuiltInCategory>
        {
            BuiltInCategory.OST_ElectricalFixtures,
            BuiltInCategory.OST_LightingFixtures,
            BuiltInCategory.OST_LightingDevices,
            BuiltInCategory.OST_CommunicationDevices,
            BuiltInCategory.OST_DataDevices,
            BuiltInCategory.OST_FireAlarmDevices,
            BuiltInCategory.OST_SecurityDevices,
            BuiltInCategory.OST_NurseCallDevices,
            BuiltInCategory.OST_TelephoneDevices,
        };

        try
        {
            foreach (var fi in new FilteredElementCollector(c.Doc)
                         .WherePasses(new ElementMulticategoryFilter(cats))
                         .WhereElementIsNotElementType()
                         .OfType<FamilyInstance>())
            {
                long id = fi.Id.Value;
                if (c.DeviceCircuits.ContainsKey(id) || c.PanelCircuits.ContainsKey(id)) continue;
                if (!HasElectricalConnector(fi)) continue;
                c.Uncircuited.Add(id);
                c.AddDevice(fi);
            }
        }
        catch { }
    }

    /// <summary>One warning for all uncircuited devices, with what they are and where.</summary>
    private static void ReportUncircuited(Ctx c)
    {
        if (c.Uncircuited.Count == 0) return;

        var kinds = c.Uncircuited
            .Select(id => c.Devices.TryGetValue(id, out var fi) ? DeviceKind(fi) : "?")
            .GroupBy(k => k)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count()} × {g.Key}")
            .ToList();
        var places = c.Uncircuited
            .Select(id => c.DeviceWhere.TryGetValue(id, out var w) ? w : "?")
            .GroupBy(w => w)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key} {g.Count()}")
            .ToList();

        c.Issue("warning", "uncircuitedDevices", null,
            $"{c.Uncircuited.Count} electrical device(s) are on no circuit and can't be routed: "
          + $"{Shorten(kinds, 6)}. Where: {Shorten(places, 8)}.",
            c.Uncircuited.OrderBy(x => x).ToArray());
    }

    /// <summary>One error per circuit with no panel, naming the rooms it serves.</summary>
    private static void ReportPanelLess(Ctx c)
    {
        foreach (long cid in c.PanelLess)
        {
            var members = c.CircuitMembers[cid];
            var places = members
                .Select(id => c.DeviceWhere.TryGetValue(id, out var w) ? w : "?")
                .GroupBy(w => w)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .ToList();
            string load = c.Circuits.FirstOrDefault(e => e.Id.Value == cid) is { } es
                ? Try(() => es.LoadName) ?? "" : "";

            c.Issue("error", "noPanel", c.LabelOf(cid),
                $"Not connected to a panel{(load.Length > 0 ? $" ('{load}')" : "")}: "
              + $"{members.Count} device(s) in {Shorten(places, 4)}. Select a panel for this circuit in Revit.",
                cid);
        }
    }

    /// <summary>
    /// Devices whose family has no Device.Elevation (their box top falls back
    /// to the geometry) and those whose geometry top is more than 2" off the
    /// parameter — one note each, grouped by family : type.
    /// </summary>
    private static void ReportDeviceElevation(Ctx c)
    {
        string Kinds(List<long> ids) => Shorten(ids
            .Select(id => c.Devices.TryGetValue(id, out var fi) ? DeviceKind(fi) : "?")
            .GroupBy(k => k)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count()} × {g.Key}")
            .ToList(), 6);

        if (c.NoDeviceElevation.Count > 0)
            c.Issue("warning", "noDeviceElevation", null,
                $"{c.NoDeviceElevation.Count} device(s) have no '{DeviceElevationParam}' parameter; their box top "
              + $"comes from the 3D geometry instead: {Kinds(c.NoDeviceElevation)}.",
                c.NoDeviceElevation.OrderBy(x => x).ToArray());

        if (c.ElevationMismatches.Count > 0)
            c.Issue("info", "deviceElevationMismatch", null,
                $"{c.ElevationMismatches.Count} device(s) have a '{DeviceElevationParam}' more than 2\" away from the top "
              + $"of their 3D geometry (the parameter is used): {Kinds(c.ElevationMismatches)}.",
                c.ElevationMismatches.OrderBy(x => x).ToArray());
    }

    private static string DeviceKind(FamilyInstance fi)
    {
        string cat  = fi.Category?.Name ?? "?";
        string fam  = Try(() => fi.Symbol?.FamilyName) ?? "?";
        string type = Try(() => fi.Symbol?.Name) ?? "?";
        return $"{cat}: {fam} : {type}";
    }

    private static string Shorten(List<string> items, int max)
        => items.Count <= max
            ? string.Join(", ", items)
            : string.Join(", ", items.Take(max)) + $", +{items.Count - max} more";

    private static bool HasElectricalConnector(FamilyInstance fi)
    {
        var conns = Try(() => fi.MEPModel?.ConnectorManager?.Connectors);
        if (conns == null) return false;
        foreach (Connector con in conns)
            if (Try(() => (Domain?)con.Domain) == Domain.DomainElectrical) return true;
        return false;
    }

    // =========================================================================
    // Panels, wires, views
    // =========================================================================

    private static JsonArray PanelsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var (pid, circuits) in c.PanelCircuits.OrderBy(kv => kv.Key))
        {
            c.Devices.TryGetValue(pid, out var fi);
            arr.Add(new JsonObject
            {
                ["id"]       = pid,
                ["name"]     = PanelNameOf(fi),
                ["circuits"] = Ids(circuits.OrderBy(x => x)),
            });
        }
        return arr;
    }

    private static JsonArray WiresJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var wi in c.Wires.Values.OrderBy(w => w.Id))
        {
            var w = wi.Wire;
            var verts = new JsonArray();
            int n = Try(() => (int?)w.NumberOfVertices) ?? 0;
            for (int i = 0; i < n; i++)
            {
                var v = Try(() => w.GetVertex(i));
                if (v != null) verts.Add(Pt(v));
            }

            arr.Add(new JsonObject
            {
                ["id"]         = wi.Id,
                ["circuits"]   = Ids(wi.Circuits),
                ["view"]       = wi.ViewId,
                ["wiringType"] = Try(() => w.WiringType.ToString()),
                ["type"]       = Try(() => c.Doc.GetElement(w.GetTypeId())?.Name),
                ["hot"]        = Try(() => (int?)w.HotConductorNum),
                ["neutral"]    = Try(() => (int?)w.NeutralConductorNum),
                ["ground"]     = Try(() => (int?)w.GroundConductorNum),
                ["ends"]       = new JsonArray(wi.Topo.Ends.Select((e, i) => (JsonNode?)new JsonObject
                {
                    ["point"]    = i < wi.EndPoints.Count && wi.EndPoints[i] != null ? Pt(wi.EndPoints[i]!) : null,
                    ["kind"]     = e.Elements.Count > 0 ? "device" : e.Wires.Count > 0 ? "wire" : "free",
                    ["elements"] = Ids(e.Elements),
                    ["wires"]    = Ids(e.Wires),
                }).ToArray()),
                ["vertices"]   = verts,
            });
        }
        return arr;
    }

    private static JsonArray ViewsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var g in c.Wires.Values.GroupBy(w => w.ViewId).OrderBy(g => g.Key))
        {
            var view = c.Doc.GetElement(new ElementId(g.Key)) as View;
            var genLevel = Try(() => (view as ViewPlan)?.GenLevel);
            arr.Add(new JsonObject
            {
                ["id"]       = g.Key,
                ["name"]     = view?.Name,
                ["viewType"] = Try(() => view?.ViewType.ToString()),
                ["level"]    = genLevel == null ? null : (JsonNode)genLevel.Id.Value,
                ["wires"]    = g.Count(),
            });
        }
        return arr;
    }

    // =========================================================================
    // Building: levels, walls, rooms, ceilings, floors
    // =========================================================================

    private static JsonArray LevelsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var li in c.Levels)
        {
            arr.Add(new JsonObject
            {
                ["id"]               = li.Level.Id.Value,
                ["name"]             = li.Level.Name,
                ["elevation"]        = Num(li.Z),
                ["displayElevation"] = Num(Try(() => (double?)li.Level.Elevation) ?? li.Z),
            });
        }
        return arr;
    }

    private static JsonArray WallsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var wi in c.Walls.Values.OrderBy(w => w.Wall.Id.Value))
        {
            var w = wi.Wall;
            var wt = Try(() => w.WallType);
            var curve = wi.Curve;

            var cj = new JsonObject
            {
                ["kind"]  = curve is Arc ? "arc" : curve is Line ? "line" : curve.GetType().Name,
                ["start"] = Pt(curve.GetEndPoint(0)),
                ["end"]   = Pt(curve.GetEndPoint(1)),
            };
            if (curve is Arc arc)
            {
                cj["mid"]    = Pt(arc.Evaluate(0.5, true));
                cj["center"] = Pt(arc.Center);
                cj["radius"] = Num(arc.Radius);
            }

            arr.Add(new JsonObject
            {
                ["id"]           = w.Id.Value,
                ["type"]         = wt?.Name,
                ["kind"]         = Try(() => wt?.Kind.ToString()),
                ["function"]     = Try(() => wt?.Function.ToString()),
                ["width"]        = Num(wi.Width),
                ["curve"]        = cj,
                ["length"]       = Num(curve.Length),
                ["orientation"]  = Pt(wi.Orientation),
                ["zMin"]         = Num(wi.ZMin),
                ["zMax"]         = Num(wi.ZMax),
                ["baseLevel"]    = ElementIdParam(w, BuiltInParameter.WALL_BASE_CONSTRAINT),
                ["topLevel"]     = ElementIdParam(w, BuiltInParameter.WALL_HEIGHT_TYPE),
                ["joinsAtStart"] = Ids(wi.JoinsAtStart),
                ["joinsAtEnd"]   = Ids(wi.JoinsAtEnd),
                ["adjacent"]     = Ids(wi.Adjacent.OrderBy(x => x)),
                ["rooms"]        = Ids(wi.RoomIds.OrderBy(x => x)),
                ["devices"]      = Ids(wi.DeviceIds.OrderBy(x => x)),
            });
        }
        return arr;
    }

    private static JsonArray RoomsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var ri in c.Rooms.OrderBy(r => r.Room.Id.Value))
        {
            var r = ri.Room;
            var bb = Try(() => r.get_BoundingBox(null));
            var loc = Try(() => (r.Location as LocationPoint)?.Point);

            var loops = new JsonArray();
            foreach (var loop in ri.Loops)
                loops.Add(new JsonArray(loop.Select(pt => (JsonNode?)new JsonArray(Num(pt.X), Num(pt.Y))).ToArray()));

            arr.Add(new JsonObject
            {
                ["id"]              = r.Id.Value,
                ["number"]          = Try(() => r.Number),
                ["name"]            = RoomName(r),
                ["level"]           = ri.LevelId,
                ["area"]            = Num(Try(() => (double?)r.Area) ?? 0),
                ["point"]           = loc == null ? null : Pt(loc),
                ["unboundedHeight"] = Num(Try(() => (double?)r.UnboundedHeight) ?? 0),
                ["bbox"]            = bb == null ? null : Box(bb.Min, bb.Max),
                ["boundary"]        = loops,
                ["boundingWalls"]   = Ids(ri.BoundingWalls.OrderBy(x => x)),
                ["devices"]         = Ids(ri.DeviceIds.Distinct().OrderBy(x => x)),
            });
        }
        return arr;
    }

    private static JsonArray CeilingsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var e in new FilteredElementCollector(c.Doc).OfClass(typeof(Ceiling)).Cast<Ceiling>())
        {
            try
            {
                var bb = e.get_BoundingBox(null);
                arr.Add(new JsonObject
                {
                    ["id"]           = e.Id.Value,
                    ["type"]         = Try(() => c.Doc.GetElement(e.GetTypeId())?.Name),
                    ["level"]        = e.LevelId.Value,
                    ["heightOffset"] = NumOrNull(DoubleParam(e, BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM)),
                    ["bbox"]         = bb == null ? null : Box(bb.Min, bb.Max),
                });
            }
            catch { }
        }
        return arr;
    }

    private static JsonArray FloorsJson(Ctx c)
    {
        var arr = new JsonArray();
        foreach (var e in new FilteredElementCollector(c.Doc).OfClass(typeof(Floor)).Cast<Floor>())
        {
            try
            {
                var bb = e.get_BoundingBox(null);
                arr.Add(new JsonObject
                {
                    ["id"]           = e.Id.Value,
                    ["type"]         = Try(() => c.Doc.GetElement(e.GetTypeId())?.Name),
                    ["level"]        = e.LevelId.Value,
                    ["heightOffset"] = NumOrNull(DoubleParam(e, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)),
                    ["thickness"]    = NumOrNull(DoubleParam(e, BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)),
                    ["bbox"]         = bb == null ? null : Box(bb.Min, bb.Max),
                });
            }
            catch { }
        }
        return arr;
    }

    private static JsonObject ModelJson(Ctx c, int links)
    {
        var doc = c.Doc;
        string? phase = null;
        try
        {
            var phases = doc.Phases;
            if (phases.Size > 0) phase = phases.get_Item(phases.Size - 1).Name;
        }
        catch { }

        return new JsonObject
        {
            ["title"]        = doc.Title,
            ["path"]         = Try(() => doc.PathName),
            ["revitVersion"] = Try(() => $"{doc.Application.VersionNumber} ({doc.Application.VersionBuild})"),
            ["workshared"]   = Try(() => (bool?)doc.IsWorkshared),
            ["revitLinks"]   = links,
            ["roomPhase"]    = phase,
        };
    }

    // =========================================================================
    // Small helpers
    // =========================================================================

    private static T? Try<T>(Func<T?> f)
    {
        try { return f(); }
        catch { return default; }
    }

    private static List<long> ListFor(Dictionary<long, List<long>> d, long key)
    {
        if (!d.TryGetValue(key, out var list)) d[key] = list = new List<long>();
        return list;
    }

    private static XYZ Flat(XYZ v) => new(v.X, v.Y, 0.0);

    private static JsonNode? Num(double v)
        => double.IsFinite(v) ? JsonValue.Create(Math.Round(v, Digits)) : null;

    private static JsonNode? NumOrNull(double? v) => v.HasValue ? Num(v.Value) : null;

    private static JsonArray Pt(XYZ p) => new(Num(p.X), Num(p.Y), Num(p.Z));

    private static JsonObject Box(XYZ min, XYZ max) => new() { ["min"] = Pt(min), ["max"] = Pt(max) };

    private static JsonArray Ids(IEnumerable<long> ids)
        => new(ids.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    private static string? StringParam(Element e, BuiltInParameter bip)
    {
        var s = Try(() => e.get_Parameter(bip)?.AsString());
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static double? DoubleParam(Element e, BuiltInParameter bip)
        => Try(() =>
        {
            var p = e.get_Parameter(bip);
            return p != null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : (double?)null;
        });

    private static JsonNode? ElementIdParam(Element e, BuiltInParameter bip)
    {
        var id = Try(() => e.get_Parameter(bip)?.AsElementId());
        return id == null || id == ElementId.InvalidElementId ? null : JsonValue.Create(id.Value);
    }

    internal static string? RoomName(Room r)
        => StringParam(r, BuiltInParameter.ROOM_NAME) ?? Try(() => r.Name);

    private static string? PanelNameOf(FamilyInstance? panel)
    {
        if (panel == null) return null;
        return StringParam(panel, BuiltInParameter.RBS_ELEC_PANEL_NAME) ?? Try(() => panel.Name);
    }

    private static string InformationalVersion()
    {
        try
        {
            var asm = typeof(CircuitReportBuilder).Assembly;
            return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                   ?? asm.GetName().Version?.ToString() ?? "";
        }
        catch { return ""; }
    }
}
