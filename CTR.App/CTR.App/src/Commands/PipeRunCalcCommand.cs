// =============================================================================
// CTR.App — Pipe Run Calc (Calc Runs)
// =============================================================================
// Stamps every flagged pipe / pipe-fitting with a run number and the total
// developed length of the continuous run it belongs to.
//
// Workflow (unchanged from the original pyRevit tool):
//
//   1. The user flags the pipes + fittings that make up each run by setting a
//      Yes/No shared parameter ("incl.PipeRun") to Yes.
//   2. This tool builds a connectivity graph over ONLY the flagged elements —
//      nodes are connector origins (quantized to a tolerance), edges join the
//      connectors of a single element — walks it to find each continuous run
//      (open chains + closed loops), sums the developed length of every element
//      in the run, and writes two shared parameters back onto each element:
//        • "Run.Id"     (Integer) — 1-based run number, reset every execution.
//        • "Run.Length" (Number, feet) — total developed length of that run.
//
// Developed length = pipe center-to-center length (CURVE_ELEM_LENGTH) for pipes,
// and the "Bend Length" parameter (instance, falling back to type) for fittings.
//
// The three shared parameters are NOT created by this tool — they must already
// be bound to the Pipes and Pipe Fittings categories (from the user's shared
// parameter file). If any are missing the tool reports which and does nothing,
// exactly like the original script.
//
// Port of Ba.Models.tab/Plumbing.panel/PipeRunCalc.pushbutton/piperuncalc_script.py.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class PipeRunCalcCommand : IExternalCommand
{
    // ---- Config ------------------------------------------------------------
    private const string IncludeFlagParam = "incl.PipeRun";  // Yes/No on pipes & fittings
    private const string RunIdParamName    = "Run.Id";        // Integer shared parameter
    private const string RunLenParamName   = "Run.Length";    // Number (feet), shared parameter

    private const string DialogTitle = "Calc Runs";

    private static readonly BuiltInCategory[] TargetCategories =
    {
        BuiltInCategory.OST_PipeCurves,
        BuiltInCategory.OST_PipeFitting,
    };

    // Connector-origin quantization tolerance (feet). Matches the Python TOL —
    // two connectors within this distance collapse to the same graph node.
    private const double Tol = 1e-4;

    // A graph node = a quantized connector origin. Value tuples give us free
    // structural equality + hashing so they work directly as dictionary keys.
    private readonly record struct Node(long X, long Y, long Z);
    // A graph edge = an unordered pair of nodes, stored in canonical order so
    // (a,b) and (b,a) compare equal as a set/dictionary key.
    private readonly record struct Edge(Node A, Node B);

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }

        // ---- Precondition: the three shared parameters must exist -----------
        if (!AssertRequiredParamsExist(doc))
            return Result.Cancelled;

        // ---- Collect the flagged elements -----------------------------------
        var elems = CollectIncluded(doc);
        if (elems.Count == 0)
        {
            TaskDialog.Show(DialogTitle, $"No elements flagged with '{IncludeFlagParam}' = Yes.");
            return Result.Succeeded;
        }

        // ---- Build connectivity + find runs ---------------------------------
        var (nodeToElems, elemToNodes) = BuildConnectivity(elems);
        var runs = FindRuns(nodeToElems, elemToNodes);

        var idMap = new Dictionary<ElementId, Element>();
        foreach (var e in elems) idMap[e.Id] = e;

        // ---- Stamp Run.Id + Run.Length in one transaction -------------------
        int runCount;
        using (var t = new Transaction(doc, "CT | Revit: Calc Pipe Runs"))
        {
            t.Start();
            try
            {
                // Clear previous values on every included element first.
                foreach (var e in elems)
                {
                    SetRunId(e, RunIdParamName, 0);
                    SetDouble(e, RunLenParamName, 0.0);
                }

                int runIdx = 1;  // start at 1 every execution
                foreach (var ordered in runs)
                {
                    // Total developed length for this run.
                    double runLen = 0.0;
                    var touched = new List<Element>();
                    foreach (var eid in ordered)
                    {
                        if (!idMap.TryGetValue(eid, out var el)) continue;
                        runLen += ElementDevLength(doc, el);
                        touched.Add(el);
                    }

                    // Stamp every included element in the run.
                    foreach (var el in touched)
                    {
                        SetRunId(el, RunIdParamName, runIdx);
                        SetDouble(el, RunLenParamName, runLen);
                    }

                    runIdx++;
                }

                runCount = runIdx - 1;
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted()) t.RollBack();
                TaskDialog.Show(DialogTitle, $"Failed to calculate pipe runs:\n\n{ex.Message}");
                return Result.Failed;
            }
        }

        TaskDialog.Show(DialogTitle,
            $"Computed {runCount} run{(runCount == 1 ? "" : "s")} using '{IncludeFlagParam}' flag.");
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Collect
    // -------------------------------------------------------------------------

    private static List<Element> CollectIncluded(Document doc)
    {
        var elems = new List<Element>();
        foreach (var bic in TargetCategories)
        {
            foreach (var e in new FilteredElementCollector(doc)
                         .OfCategory(bic)
                         .WhereElementIsNotElementType())
            {
                if (e.ViewSpecific) continue;
                if (GetYesNo(e, IncludeFlagParam))
                    elems.Add(e);
            }
        }
        return elems;
    }

    // -------------------------------------------------------------------------
    // Connectivity graph
    // -------------------------------------------------------------------------

    private static Node PtKey(XYZ xyz) => new(
        (long)Math.Round(xyz.X / Tol),
        (long)Math.Round(xyz.Y / Tol),
        (long)Math.Round(xyz.Z / Tol));

    private static ConnectorSet? GetConnectors(Element elem)
    {
        try
        {
            if (elem is MEPCurve mc)
                return mc.ConnectorManager?.Connectors;
            if (elem is FamilyInstance fi && fi.MEPModel != null)
                return fi.MEPModel.ConnectorManager?.Connectors;
        }
        catch
        {
            // Some elements expose no connector manager — treated as unconnected.
        }
        return null;
    }

    private static (Dictionary<Node, HashSet<ElementId>> NodeToElems,
                    Dictionary<ElementId, List<Node>> ElemToNodes)
        BuildConnectivity(List<Element> elems)
    {
        var nodeToElems = new Dictionary<Node, HashSet<ElementId>>();
        var elemToNodes = new Dictionary<ElementId, List<Node>>();

        foreach (var e in elems)
        {
            var conns = GetConnectors(e);
            if (conns == null) continue;

            var nodes = new HashSet<Node>();
            foreach (Connector c in conns)
            {
                try
                {
                    var k = PtKey(c.Origin);
                    nodes.Add(k);
                    if (!nodeToElems.TryGetValue(k, out var set))
                        nodeToElems[k] = set = new HashSet<ElementId>();
                    set.Add(e.Id);
                }
                catch
                {
                    // Connector without a usable Origin — skip it.
                }
            }

            if (nodes.Count > 0)
                elemToNodes[e.Id] = nodes.ToList();
        }

        return (nodeToElems, elemToNodes);
    }

    // Node graph: connect every pair of nodes that belong to the same element.
    private static Dictionary<Node, HashSet<Node>> BuildNodeGraph(
        Dictionary<ElementId, List<Node>> elemToNodes)
    {
        var g = new Dictionary<Node, HashSet<Node>>();
        foreach (var nodes in elemToNodes.Values)
        {
            for (int i = 0; i < nodes.Count; i++)
                for (int j = i + 1; j < nodes.Count; j++)
                {
                    var a = nodes[i];
                    var b = nodes[j];
                    AddNeighbor(g, a, b);
                    AddNeighbor(g, b, a);
                }
        }
        return g;
    }

    private static void AddNeighbor(Dictionary<Node, HashSet<Node>> g, Node a, Node b)
    {
        if (!g.TryGetValue(a, out var set))
            g[a] = set = new HashSet<Node>();
        set.Add(b);
    }

    // Canonical unordered edge — lexicographic ordering on (X,Y,Z).
    private static Edge MakeEdge(Node a, Node b)
        => CompareNodes(a, b) <= 0 ? new Edge(a, b) : new Edge(b, a);

    private static int CompareNodes(Node a, Node b)
    {
        if (a.X != b.X) return a.X < b.X ? -1 : 1;
        if (a.Y != b.Y) return a.Y < b.Y ? -1 : 1;
        if (a.Z != b.Z) return a.Z < b.Z ? -1 : 1;
        return 0;
    }

    // -------------------------------------------------------------------------
    // Run finding — walk the node graph into open chains + closed loops.
    // Faithful port of the Python find_runs(). Each returned run is an ordered
    // list of element ids.
    // -------------------------------------------------------------------------

    private static List<List<ElementId>> FindRuns(
        Dictionary<Node, HashSet<ElementId>> nodeToElems,
        Dictionary<ElementId, List<Node>> elemToNodes)
    {
        var g = BuildNodeGraph(elemToNodes);
        var runs = new List<List<ElementId>>();
        var visited = new HashSet<Edge>();

        // Elements shared by both endpoints of an edge.
        List<ElementId> ElementsOnEdge(Node a, Node b)
        {
            var result = new List<ElementId>();
            if (nodeToElems.TryGetValue(a, out var sa) &&
                nodeToElems.TryGetValue(b, out var sb))
            {
                foreach (var id in sa)
                    if (sb.Contains(id)) result.Add(id);
            }
            return result;
        }

        List<ElementId> OrderEdges(List<Node> path)
        {
            var ordered = new List<ElementId>();
            var seen = new HashSet<ElementId>();
            for (int i = 0; i < path.Count - 1; i++)
            {
                foreach (var eid in ElementsOnEdge(path[i], path[i + 1]))
                    if (seen.Add(eid)) ordered.Add(eid);
            }
            return ordered;
        }

        // ---- Open chains — start from every node with degree != 2 -----------
        var endpoints = g.Keys.Where(n => g[n].Count != 2).ToList();
        foreach (var s in endpoints)
        {
            foreach (var nb in g[s].ToList())
            {
                var ek = MakeEdge(s, nb);
                if (visited.Contains(ek)) continue;

                var path = new List<Node> { s, nb };
                visited.Add(ek);
                Node cur = nb, prev = s;
                while (true)
                {
                    var nxts = g.TryGetValue(cur, out var curNbrs)
                        ? curNbrs.Where(x => !x.Equals(prev)).ToList()
                        : new List<Node>();
                    if (nxts.Count != 1) break;

                    var nxt = nxts[0];
                    var ek2 = MakeEdge(cur, nxt);
                    if (visited.Contains(ek2)) break;

                    path.Add(nxt);
                    visited.Add(ek2);
                    prev = cur;
                    cur = nxt;
                }

                var ordered = OrderEdges(path);
                if (ordered.Count > 0) runs.Add(ordered);
            }
        }

        // ---- Closed loops — whatever edges the open-chain pass didn't visit -
        var allEdges = new HashSet<Edge>();
        foreach (var kv in g)
            foreach (var b in kv.Value)
                allEdges.Add(MakeEdge(kv.Key, b));

        var leftovers = allEdges.Where(e => !visited.Contains(e)).ToList();
        var walked = new HashSet<Edge>();
        foreach (var edge in leftovers)
        {
            if (walked.Contains(edge)) continue;

            var loop = new List<Node> { edge.A, edge.B };
            walked.Add(edge);
            Node cur = edge.B, prev = edge.A;
            while (true)
            {
                var nxts = g.TryGetValue(cur, out var curNbrs)
                    ? curNbrs.Where(x => !x.Equals(prev)).ToList()
                    : new List<Node>();
                if (nxts.Count == 0) break;

                var nxt = nxts[0];
                if (nxt.Equals(loop[0]))
                {
                    loop.Add(nxt);
                    break;
                }
                loop.Add(nxt);
                walked.Add(MakeEdge(cur, nxt));
                prev = cur;
                cur = nxt;
            }

            var ordered = OrderEdges(loop);
            if (ordered.Count > 0) runs.Add(ordered);
        }

        return runs;
    }

    // -------------------------------------------------------------------------
    // Developed length
    // -------------------------------------------------------------------------

    private static double ElementDevLength(Document doc, Element elem)
        => elem is MEPCurve
            ? PipeLengthFt(elem)         // pipes: center-to-center length
            : FittingBendLengthFt(doc, elem);  // fittings: Bend Length

    private static double PipeLengthFt(Element elem)
    {
        var p = elem.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
        if (p != null && p.HasValue)
            return p.AsDouble();  // feet (internal units)
        return 0.0;
    }

    // Read "Bend Length" from the instance, falling back to the type. Returns
    // 0.0 (feet) if not found on either.
    private static double FittingBendLengthFt(Document doc, Element elem)
    {
        var p = elem.LookupParameter("Bend Length");
        if (p != null && p.HasValue && p.StorageType == StorageType.Double)
            return p.AsDouble();  // already feet

        try
        {
            var typ = doc.GetElement(elem.GetTypeId());
            var pt = typ?.LookupParameter("Bend Length");
            if (pt != null && pt.HasValue && pt.StorageType == StorageType.Double)
                return pt.AsDouble();
        }
        catch
        {
            // No type / no parameter — falls through to 0.0.
        }
        return 0.0;
    }

    // -------------------------------------------------------------------------
    // Parameter get / set helpers
    // -------------------------------------------------------------------------

    private static bool GetYesNo(Element elem, string pname)
    {
        var p = elem.LookupParameter(pname);
        if (p == null || p.StorageType != StorageType.Integer)
            return false;
        try { return p.AsInteger() != 0; }
        catch { return false; }
    }

    private static void SetRunId(Element elem, string pname, int val)
    {
        var p = elem.LookupParameter(pname);
        if (p == null || p.IsReadOnly) return;
        try
        {
            if (p.StorageType == StorageType.Integer)
                p.Set(val);
            else if (p.StorageType == StorageType.String)
                p.Set(val.ToString());
        }
        catch
        {
            // Best-effort — a locked/incompatible parameter is left as-is.
        }
    }

    private static void SetDouble(Element elem, string pname, double val)
    {
        var p = elem.LookupParameter(pname);
        if (p != null && !p.IsReadOnly && p.StorageType == StorageType.Double)
        {
            try { p.Set(val); } catch { /* best effort */ }
        }
    }

    // -------------------------------------------------------------------------
    // Precondition check — required parameters must already be bound. No
    // creation happens here (mirrors the original tool).
    // -------------------------------------------------------------------------

    private static bool AssertRequiredParamsExist(Document doc)
    {
        var missing = new List<(BuiltInCategory Bic, string Name)>();
        string[] required = { IncludeFlagParam, RunIdParamName, RunLenParamName };

        void CheckOnSample(BuiltInCategory bic)
        {
            var sample = new FilteredElementCollector(doc)
                .OfCategory(bic)
                .WhereElementIsNotElementType()
                .FirstElement();
            if (sample == null) return;  // no elements in category — nothing to check
            foreach (var nm in required)
                if (sample.LookupParameter(nm) == null)
                    missing.Add((bic, nm));
        }

        foreach (var bic in TargetCategories)
            CheckOnSample(bic);

        if (missing.Count == 0)
            return true;

        var catName = new Dictionary<BuiltInCategory, string>
        {
            [BuiltInCategory.OST_PipeCurves]  = "Pipes",
            [BuiltInCategory.OST_PipeFitting] = "Pipe Fittings",
        };

        var lines = new List<string>
        {
            "Missing required parameters. Add them from your Shared Parameters file, then rerun:\n",
        };
        foreach (var (bic, nm) in missing)
            lines.Add($"- {(catName.TryGetValue(bic, out var cn) ? cn : bic.ToString())} : {nm}");

        TaskDialog.Show(DialogTitle, string.Join("\n", lines));
        return false;
    }
}
