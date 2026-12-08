// =============================================================================
// CTR.App — Circuit topology (3D Wiring)
// =============================================================================
// How one circuit's wires connect its devices, worked out from connections
// only — no Revit types, so it can be tested offline (the Circuit Report and
// the future router both call it).
//
//   • Wires that touch each other end-to-end are merged into one LINK.
//   • A link between two devices is a device-to-device run. When wires branch
//     between more than two devices, every extra device is linked to the first
//     (nothing is lost) and a note says so.
//   • A link with ONE device and a free end is the HOMERUN (the arrow); a wire
//     drawn all the way to the panel counts as a homerun too.
//   • The same pair of devices wired in several views is ONE link.
//   • From the homerun device(s) a breadth-first walk gives every reachable
//     device its parent (the device it is fed from) and its depth.
// =============================================================================

namespace CTR.App.Wiring;

/// <summary>One end of a wire: what it is attached to.</summary>
public sealed class TopoEnd
{
    /// <summary>Devices / panels this end is attached to (element ids).</summary>
    public List<long> Elements { get; } = new();

    /// <summary>Other wires this end is attached to.</summary>
    public List<long> Wires { get; } = new();

    public bool IsFree => Elements.Count == 0 && Wires.Count == 0;
}

/// <summary>A wire of the circuit (id, the view it is drawn in, its ends).</summary>
public sealed class TopoWire
{
    public TopoWire(long id, long viewId) { Id = id; ViewId = viewId; }
    public long Id     { get; }
    public long ViewId { get; }
    public List<TopoEnd> Ends { get; } = new();
}

/// <summary>A device-to-device run (A &lt; B), with every wire / view that draws it.</summary>
public sealed class TopoLink
{
    public TopoLink(long a, long b) { A = a; B = b; }
    public long A { get; }
    public long B { get; }
    public SortedSet<long> Wires { get; } = new();
    public SortedSet<long> Views { get; } = new();
}

/// <summary>The device a homerun leaves from.</summary>
public sealed class TopoHomerun
{
    public TopoHomerun(long device) { Device = device; }
    public long Device  { get; }
    /// <summary>At least one wire ends free at this device's run (the arrow).</summary>
    public bool Arrow   { get; set; }
    /// <summary>At least one wire runs from this device to the panel itself.</summary>
    public bool ToPanel { get; set; }
    public SortedSet<long> Wires { get; } = new();
    public SortedSet<long> Views { get; } = new();
}

/// <summary>One device in walk order: fed from <see cref="Parent"/> (null = a homerun device).</summary>
public sealed record TopoStep(long Device, long? Parent, int Depth);

/// <summary>A finding about the wiring (severity "warning" / "info").</summary>
public sealed record TopoNote(string Severity, string Code, string Message, long[] Ids);

public sealed class CircuitTopologyResult
{
    public List<TopoLink>    Links     { get; } = new();
    public List<TopoHomerun> Homeruns  { get; } = new();
    public List<TopoStep>    Order     { get; } = new();
    /// <summary>Circuit devices no wire touches.</summary>
    public List<long> Unwired   { get; } = new();
    /// <summary>Wired devices the walk from the homerun device(s) never reaches (empty when there is no homerun).</summary>
    public List<long> Unreached { get; } = new();
    /// <summary>Devices the wires touch that are not on the circuit.</summary>
    public List<long> Foreign   { get; } = new();
    /// <summary>More links than a tree needs: some device is fed from two directions.</summary>
    public bool HasLoop { get; set; }
    public List<TopoNote> Notes { get; } = new();
}

public static class CircuitTopology
{
    /// <param name="members">The circuit's devices (not the panel).</param>
    /// <param name="panelId">The circuit's panel, or -1.</param>
    /// <param name="wires">The circuit's wires.</param>
    public static CircuitTopologyResult Analyse(
        IReadOnlyCollection<long> members, long panelId, IReadOnlyList<TopoWire> wires)
    {
        var result    = new CircuitTopologyResult();
        var memberSet = members as ISet<long> ?? new HashSet<long>(members);

        // ---- Merge wires that touch end-to-end ----------------------------------
        var parent = new Dictionary<long, long>();
        foreach (var w in wires) parent[w.Id] = w.Id;

        long Find(long x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }

        foreach (var w in wires)
            foreach (var end in w.Ends)
                foreach (long other in end.Wires)
                {
                    if (!parent.ContainsKey(other)) continue;   // a wire of another circuit
                    long a = Find(w.Id), b = Find(other);
                    if (a != b) parent[a] = b;
                }

        var links    = new Dictionary<(long, long), TopoLink>();
        var homeruns = new Dictionary<long, TopoHomerun>();
        var foreign  = new SortedSet<long>();

        foreach (var group in wires.GroupBy(w => Find(w.Id)).OrderBy(g => g.Key))
        {
            var gWires  = group.OrderBy(w => w.Id).ToList();
            var devs    = new SortedSet<long>();
            int free    = 0;
            bool toPanel = false;

            foreach (var w in gWires)
                foreach (var end in w.Ends)
                {
                    if (end.IsFree) free++;
                    foreach (long e in end.Elements)
                    {
                        if (e == panelId) { toPanel = true; continue; }
                        devs.Add(e);
                        if (!memberSet.Contains(e)) foreign.Add(e);
                    }
                }

            var wIds  = gWires.Select(w => w.Id).ToArray();
            var views = gWires.Select(w => w.ViewId).Distinct().ToList();
            bool isHomerun = free > 0 || toPanel;

            if (devs.Count == 0)
            {
                if (!toPanel)
                    result.Notes.Add(new TopoNote("warning", "floatingWire",
                        "A wire is not connected to any device.", wIds));
                continue;
            }

            if (devs.Count == 1)
            {
                long d = devs.Min;
                if (!isHomerun)
                {
                    result.Notes.Add(new TopoNote("info", "danglingWire",
                        $"A wire starts and ends at device {d} (or at a wire of another circuit).", wIds));
                    continue;
                }
                if (!homeruns.TryGetValue(d, out var hr)) homeruns[d] = hr = new TopoHomerun(d);
                foreach (long id in wIds) hr.Wires.Add(id);
                foreach (long v in views) hr.Views.Add(v);
                if (toPanel)  hr.ToPanel = true;
                if (free > 0) hr.Arrow   = true;
                continue;
            }

            var list = devs.ToList();
            if (list.Count > 2)
                result.Notes.Add(new TopoNote("info", "wireJunction",
                    $"Wires branch between {list.Count} devices; each is treated as a run from device {list[0]}.",
                    wIds));
            if (isHomerun)
                result.Notes.Add(new TopoNote("warning", "ambiguousHomerun",
                    "A wire run connects several devices AND has a free end, so its homerun device is unclear.",
                    wIds));

            for (int i = 1; i < list.Count; i++)
            {
                var key = (list[0], list[i]);   // list is sorted, so A < B
                if (!links.TryGetValue(key, out var link)) links[key] = link = new TopoLink(key.Item1, key.Item2);
                foreach (long id in wIds) link.Wires.Add(id);
                foreach (long v in views) link.Views.Add(v);
            }
        }

        result.Links.AddRange(links.Values.OrderBy(l => l.A).ThenBy(l => l.B));
        result.Homeruns.AddRange(homeruns.Values.OrderBy(h => h.Device));
        result.Foreign.AddRange(foreign);

        // ---- Walk from the homerun device(s) ------------------------------------
        var adj = new Dictionary<long, List<long>>();
        foreach (var l in result.Links)
        {
            Neighbours(adj, l.A).Add(l.B);
            Neighbours(adj, l.B).Add(l.A);
        }

        var wired = new HashSet<long>(adj.Keys);
        foreach (var h in result.Homeruns) wired.Add(h.Device);

        var visited = new HashSet<long>();
        var queue   = new Queue<TopoStep>();
        foreach (var h in result.Homeruns)
            if (visited.Add(h.Device)) queue.Enqueue(new TopoStep(h.Device, null, 0));
        while (queue.Count > 0)
        {
            var step = queue.Dequeue();
            result.Order.Add(step);
            if (!adj.TryGetValue(step.Device, out var next)) continue;
            foreach (long n in next.OrderBy(x => x))
                if (visited.Add(n)) queue.Enqueue(new TopoStep(n, step.Device, step.Depth + 1));
        }

        result.Unwired.AddRange(memberSet.Where(m => !wired.Contains(m)).OrderBy(x => x));
        if (result.Homeruns.Count > 0)
            result.Unreached.AddRange(wired.Where(d => !visited.Contains(d)).OrderBy(x => x));

        // A forest over N nodes in K pieces has N - K edges; any more is a loop.
        result.HasLoop = result.Links.Count > wired.Count - CountComponents(wired, adj);
        return result;
    }

    private static List<long> Neighbours(Dictionary<long, List<long>> adj, long key)
    {
        if (!adj.TryGetValue(key, out var list)) adj[key] = list = new List<long>();
        return list;
    }

    private static int CountComponents(HashSet<long> nodes, Dictionary<long, List<long>> adj)
    {
        var seen = new HashSet<long>();
        int count = 0;
        foreach (long n in nodes)
        {
            if (!seen.Add(n)) continue;
            count++;
            var stack = new Stack<long>();
            stack.Push(n);
            while (stack.Count > 0)
            {
                long cur = stack.Pop();
                if (!adj.TryGetValue(cur, out var next)) continue;
                foreach (long m in next)
                    if (seen.Add(m)) stack.Push(m);
            }
        }
        return count;
    }
}
