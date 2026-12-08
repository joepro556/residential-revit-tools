// =============================================================================
// CTR.App — Native Logic Graph — container outlines (diagnostic overlay)
// =============================================================================
// User request 2026-10-15: the Logic Graph lost its association with the option
// containers ("no ctr" on values that have one) — "this should never happen in
// a model". This draws a TEMPORARY outline of every option container in the
// active view and reports what the association logic sees, so the break can be
// located before any repair tool is written.
//
//   READ   container records straight from the RAW storage blob, NOT the typed
//          LogicGraphData load: ContainerOffsetTable.Build (behind the census)
//          swallows a typed-parse failure and returns ZERO containers, which
//          looks exactly like a lost association — the report names that error.
//          OptBox handles: every keyed OptBox instance (ContainerReconciler's
//          rule, but all instances per key so duplicates show).
//   MATCH  each record against the graph's values with the census rule
//          (GraphModelCensus.Find): "OptionCode:ValueName" ordinal, else the
//          record key equals ValueCodes.Make(code, value). Near misses (case,
//          option present but value missing, option absent) are named.
//   DRAW   DirectContext3D server: no elements, no transaction, no undo, never
//          saved. A band per record (blue Core / green matched / red not in the
//          graph), drifted OptBoxes in orange with a link to their record,
//          OptBoxes without a record in purple. Labels = bitmap chips through
//          TemporaryGraphicsManager (also transient). Plan views draw just
//          under the cut plane (DirectContext3D is clipped by the view range
//          and crop), ceiling plans just above it, 3D views at the lowest level.
//          Sheets and other view types get the report without the drawing.
//
// Everything here runs INSIDE a queued op (Revit API context); the panel only
// keeps a bool. Hide runs on the second click and on host close.
// RenderScene may be called on another thread: the geometry is immutable after
// construction and the GPU buffers are guarded by a lock.
// =============================================================================

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.DirectContext3D;
using Autodesk.Revit.DB.ExternalService;
using Autodesk.Revit.UI;
using CTR.Core.Containers;
using CTR.Core.Storage;
using CoreUnits = CTR.Core.Common.Units;
using ValueCodes = CTR.Core.Common.ValueCodes;
using WpfMedia = System.Windows.Media;
using WpfImaging = System.Windows.Media.Imaging;

namespace CTR.App.LogicGraph.Native;

/// <summary>One graph value as the census matches it (built on the WPF side from the session).</summary>
internal readonly record struct GraphValueRef(string Code, string Value, bool NoContainer);

/// <summary>What the panel shows after a Show: the status line and the full report.</summary>
internal sealed class ContainerOutlineResult
{
    public bool Shown { get; init; }
    public bool HasProblems { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string Report { get; init; } = string.Empty;
}

internal static class ContainerOutlines
{
    private readonly record struct Rgb(byte R, byte G, byte B);

    // Line + label chip colours (white label text reads on all five).
    private static readonly Rgb CoreTone   = new(0x00, 0x97, 0xBC);
    private static readonly Rgb MatchTone  = new(0x2E, 0x9E, 0x4F);
    private static readonly Rgb MissTone   = new(0xDC, 0x26, 0x26);
    private static readonly Rgb DriftTone  = new(0xEA, 0x58, 0x0C);
    private static readonly Rgb OrphanTone = new(0x93, 0x33, 0xEA);

    private const int MaxLabels = 250;

    private static readonly object Gate = new();
    private static OutlineServer? _server;
    private static Document? _labelDoc;
    private static readonly List<int> Labels = new();
    private static string? _labelDir;

    // -------------------------------------------------------------------------
    // Show / Hide
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads the containers, outlines them in the active view of <paramref name="doc"/>
    /// and returns the report. A view that cannot carry the drawing (sheet,
    /// schedule, section…) still gets the report. Replaces earlier outlines.
    /// </summary>
    public static ContainerOutlineResult Show(UIApplication app, Document doc,
                                              IReadOnlyList<GraphValueRef> graph, string panelCensus)
    {
        var uiDoc = app.ActiveUIDocument;
        if (uiDoc == null || !uiDoc.Document.Equals(doc))
            throw new InvalidOperationException("The active project is not the one this editor is bound to.");
        View view = uiDoc.ActiveView ?? throw new InvalidOperationException("There is no active view.");

        var scan = ScanModel(doc, graph);
        Hide(app, refresh: false);

        double? z = DrawElevation(doc, view, out string? notDrawn);
        int drawn = 0;
        string? labelNote = null;
        if (z != null)
        {
            var geo = BuildGeometry(scan, z.Value);
            if (geo.Shapes == 0)
            {
                notDrawn = "nothing to draw — no container record has a rectangle and no OptBox carries a key";
            }
            else
            {
                var server = new OutlineServer(doc, view.Id, geo);
                Register(server);
                lock (Gate) _server = server;
                drawn = geo.Shapes;
                labelNote = AddLabels(doc, view, scan, z.Value);
                try { uiDoc.RefreshActiveView(); } catch { /* the next redraw shows it */ }
            }
        }

        return new ContainerOutlineResult
        {
            Shown = drawn > 0,
            HasProblems = scan.HasProblems,
            Summary = Summarize(scan, view, drawn, notDrawn, labelNote),
            Report = FormatReport(doc, view, scan, panelCensus, drawn, z, notDrawn, labelNote),
        };
    }

    /// <summary>Removes the outlines and labels (safe to call when nothing is shown).</summary>
    public static string Hide(UIApplication? app, bool refresh = true)
    {
        OutlineServer? server;
        List<int> labels;
        Document? labelDoc;
        string? dir;
        lock (Gate)
        {
            server = _server; _server = null;
            labels = new List<int>(Labels); Labels.Clear();
            labelDoc = _labelDoc; _labelDoc = null;
            dir = _labelDir; _labelDir = null;
        }
        bool any = server != null || labels.Count > 0;

        try { var service = Service(); if (service != null) Unregister(service); } catch { /* already gone */ }
        server?.Release();

        if (labelDoc != null && labels.Count > 0)
        {
            try
            {
                if (labelDoc.IsValidObject)
                {
                    var mgr = TemporaryGraphicsManager.GetTemporaryGraphicsManager(labelDoc);
                    foreach (int index in labels)
                    {
                        try { mgr.RemoveControl(index); } catch { /* removed with the model */ }
                    }
                }
            }
            catch { /* the model closed: Revit dropped the labels with it */ }
        }
        if (dir != null) { try { System.IO.Directory.Delete(dir, recursive: true); } catch { /* temp folder, harmless */ } }
        if (refresh) { try { app?.ActiveUIDocument?.RefreshActiveView(); } catch { /* cosmetic */ } }

        return any ? "Container outlines removed." : "No container outlines were showing.";
    }

    // -------------------------------------------------------------------------
    // Scan (read-only)
    // -------------------------------------------------------------------------

    private sealed class Rect
    {
        public double MinX, MinY, MaxX, MaxY;
        public double CenterX => (MinX + MaxX) / 2;
        public double CenterY => (MinY + MaxY) / 2;
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
        public bool IsArea => Width > 1e-6 && Height > 1e-6;

        public static Rect FromCenter(double cx, double cy, double w, double h)
            => new() { MinX = cx - w / 2, MinY = cy - h / 2, MaxX = cx + w / 2, MaxY = cy + h / 2 };
    }

    private sealed class Record
    {
        public string Code = string.Empty;
        public string OptionCode = string.Empty;
        public string ValueName = string.Empty;
        public bool IsCore;
        public Rect? Rect;               // null = the numbers could not be read
        public bool Matched;
        public string? Hint;             // why an unmatched record does not match
        public bool HasBox;
        public Rect? DriftedBox;         // the OptBox when it is off this record
        public string? DriftText;
        public string Label => IsCore ? "Core" : $"{OptionCode} : {ValueName}";
    }

    private sealed class Box
    {
        public string Code = string.Empty;
        public long Id;
        public Rect Rect = new();
    }

    private sealed class Scan
    {
        public bool BlobPresent;
        public int BlobLength;
        public string? BlobError;
        public string? SectionNote;
        public int RawCount;
        public string? TypedError;
        public int? TypedCount;
        public readonly List<Record> Records = new();
        public readonly List<string> Unreadable = new();
        public readonly List<Box> OrphanBoxes = new();
        public readonly List<Box> DuplicateBoxes = new();
        public int KeyedBoxes;
        public int UnkeyedBoxes;
        public string? BoxError;
        public int GraphValues;
        public int GraphNodes;
        public int GraphNoContainerValues;
        public readonly List<GraphValueRef> GraphMissing = new();

        public IEnumerable<Record> Options => Records.Where(r => !r.IsCore);
        public int Matched => Options.Count(r => r.Matched);
        public int Unmatched => Options.Count(r => !r.Matched);
        public int MissingBoxes => Records.Count(r => !r.HasBox);
        public int Drifted => Records.Count(r => r.DriftedBox != null);

        public bool HasProblems =>
            !BlobPresent || BlobError != null || SectionNote != null || TypedError != null
            || Unmatched > 0 || GraphMissing.Count > 0 || Unreadable.Count > 0
            || MissingBoxes > 0 || Drifted > 0 || OrphanBoxes.Count > 0 || DuplicateBoxes.Count > 0
            || BoxError != null;
    }

    private static Scan ScanModel(Document doc, IReadOnlyList<GraphValueRef> graph)
    {
        var scan = new Scan
        {
            GraphValues = graph.Count,
            GraphNodes = graph.Select(g => g.Code).Distinct(StringComparer.Ordinal).Count(),
            GraphNoContainerValues = graph.Count(g => g.NoContainer),
        };

        // 1. Raw blob → container records (independent of the typed schema).
        string? raw = null;
        try { raw = ExtensibleStorageManager.LoadRaw(doc); }
        catch (Exception ex) { scan.BlobError = "reading the storage failed: " + ex.Message; }
        scan.BlobPresent = raw != null;
        scan.BlobLength = raw?.Length ?? 0;

        JsonObject? root = null;
        if (raw != null)
        {
            try { root = JsonNode.Parse(raw) as JsonObject; if (root == null) scan.BlobError = "the blob is not a JSON object"; }
            catch (Exception ex) { scan.BlobError = "the blob is not valid JSON: " + ex.Message; }
        }
        if (root != null)
        {
            var section = Prop(root, "Containers");
            if (section == null) scan.SectionNote = "the blob has no Containers section (Generate Containers has not run, or something removed it)";
            else if (section is not JsonObject containers) scan.SectionNote = $"the Containers section is a {section.GetValueKind()}, not an object";
            else
            {
                foreach (var (code, node) in containers)
                {
                    scan.RawCount++;
                    if (node is not JsonObject o) { scan.Unreadable.Add($"{code}: not an object"); continue; }
                    var rec = new Record { Code = code };
                    rec.OptionCode = Str(Prop(o, "OptionCode"));
                    rec.ValueName = Str(Prop(o, "ValueName"));
                    if (string.IsNullOrEmpty(rec.OptionCode))
                    {
                        // ContainerOffsetTable.Build's fallback for a record without identity.
                        var (opt, value) = ValueCodes.Parse(code);
                        rec.OptionCode = opt ?? string.Empty;
                        rec.ValueName = value ?? string.Empty;
                    }
                    rec.IsCore = rec.OptionCode == ContainerNames.CoreCode || code == ContainerNames.CoreCode;

                    double? x = Num(Prop(o, "X")), y = Num(Prop(o, "Y"));
                    double? w = Num(Prop(o, "Width")), h = Num(Prop(o, "Height"));
                    if (x == null || y == null || w == null || h == null)
                        scan.Unreadable.Add($"{code}: X / Y / Width / Height missing or not numbers");
                    else
                    {
                        var rect = Rect.FromCenter(CoreUnits.MmToFeet(x.Value), CoreUnits.MmToFeet(y.Value),
                                                   CoreUnits.MmToFeet(w.Value), CoreUnits.MmToFeet(h.Value));
                        if (rect.IsArea) rec.Rect = rect;
                        else scan.Unreadable.Add($"{code}: zero-size rectangle ({w:0} × {h:0} mm)");
                    }
                    scan.Records.Add(rec);
                }
            }
        }

        // 2. The typed load — what the census, the Solver and Base House read.
        if (raw != null)
        {
            try { scan.TypedCount = new LogicGraphStorage().Load(doc)?.Containers?.Count ?? 0; }
            catch (Exception ex)
            {
                scan.TypedError = ex.InnerException != null ? $"{ex.Message} — {ex.InnerException.Message}" : ex.Message;
            }
        }

        // 3. Association, with the census rule.
        var graphKeys = new HashSet<string>(StringComparer.Ordinal);
        var graphCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in graph)
        {
            graphKeys.Add(Key(g.Code, g.Value));
            string? made = Make(g.Code, g.Value);
            if (made != null) graphCodes.Add(made);
        }
        foreach (var rec in scan.Options)
        {
            rec.Matched = graphKeys.Contains(Key(rec.OptionCode, rec.ValueName)) || graphCodes.Contains(rec.Code);
            if (!rec.Matched) rec.Hint = MissHint(rec, graph);
        }

        var recordKeys = new HashSet<string>(scan.Options.Select(r => Key(r.OptionCode, r.ValueName)), StringComparer.Ordinal);
        var recordCodes = new HashSet<string>(scan.Options.Select(r => r.Code), StringComparer.Ordinal);
        foreach (var g in graph)
        {
            if (g.NoContainer) continue;
            string? made = Make(g.Code, g.Value);
            if (!recordKeys.Contains(Key(g.Code, g.Value)) && (made == null || !recordCodes.Contains(made)))
                scan.GraphMissing.Add(g);
        }

        // 4. OptBox handles.
        try
        {
            var byCode = new Dictionary<string, List<Box>>(StringComparer.Ordinal);
            foreach (FamilyInstance fi in new FilteredElementCollector(doc)
                         .OfClass(typeof(FamilyInstance))
                         .WhereElementIsNotElementType())
            {
                if (!OptBoxFamilyLoader.IsOptBoxInstance(fi)) continue;
                string? key = ContainerBoundaryDrawer.ReadKey(fi);
                if (key == null) { scan.UnkeyedBoxes++; continue; }
                if (fi.Location is not LocationPoint lp) continue;
                scan.KeyedBoxes++;

                var rec = scan.Records.FirstOrDefault(r => r.Code == key);
                double w = ContainerBoundaryDrawer.ReadLength(fi, ContainerBoundaryDrawer.ParamSizeX) ?? rec?.Rect?.Width ?? 10;
                double h = ContainerBoundaryDrawer.ReadLength(fi, ContainerBoundaryDrawer.ParamSizeY) ?? rec?.Rect?.Height ?? 10;
                if (w <= ContainerReconciler.ToleranceFeet) w = rec?.Rect?.Width ?? 10;
                if (h <= ContainerReconciler.ToleranceFeet) h = rec?.Rect?.Height ?? 10;
                var box = new Box { Code = key, Id = fi.Id.Value, Rect = Rect.FromCenter(lp.Point.X, lp.Point.Y, w, h) };

                if (!byCode.TryGetValue(key, out var list)) byCode[key] = list = new List<Box>();
                list.Add(box);
            }

            foreach (var (code, boxes) in byCode)
            {
                // First instance wins, like ContainerReconciler.FindBoxes.
                scan.DuplicateBoxes.AddRange(boxes.Skip(1));
                var rec = scan.Records.FirstOrDefault(r => r.Code == code);
                if (rec == null) { scan.OrphanBoxes.Add(boxes[0]); continue; }
                rec.HasBox = true;
                if (rec.Rect == null) continue;

                var b = boxes[0].Rect;
                double dx = b.CenterX - rec.Rect.CenterX, dy = b.CenterY - rec.Rect.CenterY;
                bool moved = Math.Abs(dx) > ContainerReconciler.ToleranceFeet || Math.Abs(dy) > ContainerReconciler.ToleranceFeet;
                bool resized = Math.Abs(b.Width - rec.Rect.Width) > ContainerReconciler.ToleranceFeet
                            || Math.Abs(b.Height - rec.Rect.Height) > ContainerReconciler.ToleranceFeet;
                if (!moved && !resized) continue;
                rec.DriftedBox = b;
                var parts = new List<string>();
                if (moved) parts.Add($"moved {dx:+0.00;-0.00} ft, {dy:+0.00;-0.00} ft");
                if (resized) parts.Add($"sized {b.Width:0.00} × {b.Height:0.00} ft (record {rec.Rect.Width:0.00} × {rec.Rect.Height:0.00})");
                rec.DriftText = $"OptBox {boxes[0].Id} " + string.Join("; ", parts);
            }
        }
        catch (Exception ex)
        {
            scan.BoxError = ex.Message;
        }

        return scan;
    }

    private static string MissHint(Record rec, IReadOnlyList<GraphValueRef> graph)
    {
        if (graph.Count == 0) return "the graph has no values loaded";
        string key = Key(rec.OptionCode, rec.ValueName);
        var caseOnly = graph.FirstOrDefault(g => string.Equals(Key(g.Code, g.Value), key, StringComparison.OrdinalIgnoreCase));
        if (caseOnly.Code != null) return $"the graph has \"{caseOnly.Code} : {caseOnly.Value}\" — the case differs";

        var sameOption = graph.Where(g => string.Equals(g.Code, rec.OptionCode, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameOption.Count == 0) return $"no graph node has the code \"{rec.OptionCode}\"";
        string values = string.Join(", ", sameOption.Take(8).Select(g => $"\"{g.Value}\"")) + (sameOption.Count > 8 ? ", …" : "");
        return $"node {sameOption[0].Code} is in the graph, but no value is \"{rec.ValueName}\" (its values: {values})";
    }

    // -------------------------------------------------------------------------
    // Drawing elevation
    // -------------------------------------------------------------------------

    private static double? DrawElevation(Document doc, View view, out string? notDrawn)
    {
        notDrawn = null;
        switch (view)
        {
            case ViewSheet:
                notDrawn = "the active view is a sheet (DirectContext3D does not draw on sheets) — open the plan view itself, e.g. _OptionSets";
                return null;
            case ViewPlan plan when !plan.IsTemplate:
                return PlanZ(doc, plan);
            case View3D v3 when !v3.IsTemplate:
                return LowestLevelZ(doc);
            default:
                notDrawn = $"'{view.Name}' is a {view.ViewType} view — outlines draw in plan views (e.g. _OptionSets or an OPT_ view) and 3D views";
                return null;
        }
    }

    /// <summary>Just under the cut plane (just above it for a ceiling plan,
    /// which looks up) — inside the view range, above the floors.</summary>
    private static double PlanZ(Document doc, ViewPlan plan)
    {
        double levelZ = 0;
        try { levelZ = plan.GenLevel?.ProjectElevation ?? 0; } catch { /* keep 0 */ }
        double cut = levelZ + 4.0;
        try
        {
            var range = plan.GetViewRange();
            var levelId = range.GetLevelId(PlanViewPlane.CutPlane);
            double baseZ = doc.GetElement(levelId) is Level level ? level.ProjectElevation : levelZ;
            cut = baseZ + range.GetOffset(PlanViewPlane.CutPlane);
        }
        catch { /* default cut height */ }
        return plan.ViewType == ViewType.CeilingPlan ? cut + 0.05 : cut - 0.05;
    }

    private static double LowestLevelZ(Document doc)
    {
        try
        {
            var z = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .Select(l => l.ProjectElevation).ToList();
            return z.Count > 0 ? z.Min() : 0;
        }
        catch { return 0; }
    }

    // -------------------------------------------------------------------------
    // Geometry
    // -------------------------------------------------------------------------

    private static OutlineGeometry BuildGeometry(Scan scan, double z)
    {
        var rects = scan.Records.Where(r => r.Rect != null).Select(r => r.Rect!)
            .Concat(scan.Records.Where(r => r.DriftedBox != null).Select(r => r.DriftedBox!))
            .Concat(scan.OrphanBoxes.Select(b => b.Rect))
            .Concat(scan.DuplicateBoxes.Select(b => b.Rect))
            .ToList();
        double extent = rects.Count == 0 ? 0
            : Math.Max(rects.Max(r => r.MaxX) - rects.Min(r => r.MinX), rects.Max(r => r.MaxY) - rects.Min(r => r.MinY));
        // ~0.3 % of the layout: a few pixels when the whole layout is in view.
        double band = Math.Clamp(extent * 0.003, 0.25, 1.0);

        var geo = new OutlineGeometry(z);
        foreach (var rec in scan.Records)
        {
            if (rec.Rect == null) continue;
            geo.Band(rec.Rect, band, rec.IsCore ? CoreTone : rec.Matched ? MatchTone : MissTone);
        }
        foreach (var rec in scan.Records)
        {
            if (rec.DriftedBox == null || rec.Rect == null) continue;
            geo.Outline(rec.DriftedBox, DriftTone);
            geo.Segment(rec.Rect.CenterX, rec.Rect.CenterY, rec.DriftedBox.CenterX, rec.DriftedBox.CenterY, DriftTone);
        }
        foreach (var box in scan.OrphanBoxes) geo.Band(box.Rect, band, OrphanTone);
        foreach (var box in scan.DuplicateBoxes) geo.Outline(box.Rect, OrphanTone);
        return geo;
    }

    /// <summary>Immutable once built: positions + colours + indices for one
    /// triangle list (the bands) and one line list (edges, links).</summary>
    private sealed class OutlineGeometry
    {
        public readonly double Z;
        public readonly List<XYZ> TriPoints = new();
        public readonly List<Rgb> TriColors = new();
        public readonly List<int> TriIndices = new();
        public readonly List<XYZ> LinePoints = new();
        public readonly List<Rgb> LineColors = new();
        public readonly List<int> LineIndices = new();
        public double MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue;
        public int Shapes;

        // 16-bit indices: stay well inside them.
        private const int MaxVertices = 30000;

        public OutlineGeometry(double z) { Z = z; }

        /// <summary>A band of <paramref name="width"/> inside the rectangle's edge + its edge lines.</summary>
        public void Band(Rect r, double width, Rgb c)
        {
            if (TriPoints.Count + 8 > MaxVertices) return;
            double b = Math.Min(width, Math.Min(r.Width, r.Height) / 4);
            int s = TriPoints.Count;
            AddTri(r.MinX, r.MinY, c); AddTri(r.MaxX, r.MinY, c); AddTri(r.MaxX, r.MaxY, c); AddTri(r.MinX, r.MaxY, c);
            AddTri(r.MinX + b, r.MinY + b, c); AddTri(r.MaxX - b, r.MinY + b, c);
            AddTri(r.MaxX - b, r.MaxY - b, c); AddTri(r.MinX + b, r.MaxY - b, c);
            // Outer o0..o3 = s..s+3, inner i0..i3 = s+4..s+7; one quad per edge.
            for (int e = 0; e < 4; e++)
            {
                int o0 = s + e, o1 = s + (e + 1) % 4, i1 = s + 4 + (e + 1) % 4, i0 = s + 4 + e;
                Quad(o0, o1, i1, i0);
            }
            Outline(r, c);
            Shapes++;
        }

        public void Outline(Rect r, Rgb c)
        {
            Segment(r.MinX, r.MinY, r.MaxX, r.MinY, c);
            Segment(r.MaxX, r.MinY, r.MaxX, r.MaxY, c);
            Segment(r.MaxX, r.MaxY, r.MinX, r.MaxY, c);
            Segment(r.MinX, r.MaxY, r.MinX, r.MinY, c);
            Grow(r);
            if (Shapes == 0) Shapes = 1;
        }

        public void Segment(double x0, double y0, double x1, double y1, Rgb c)
        {
            if (LinePoints.Count + 2 > MaxVertices) return;
            int s = LinePoints.Count;
            LinePoints.Add(new XYZ(x0, y0, Z)); LineColors.Add(c);
            LinePoints.Add(new XYZ(x1, y1, Z)); LineColors.Add(c);
            LineIndices.Add(s); LineIndices.Add(s + 1);
        }

        private void AddTri(double x, double y, Rgb c) { TriPoints.Add(new XYZ(x, y, Z)); TriColors.Add(c); }

        /// <summary>Two triangles, both windings, so neither a plan (looking
        /// down) nor a ceiling plan / 3D view from below culls them.</summary>
        private void Quad(int a, int b, int c, int d)
        {
            TriIndices.AddRange(new[] { a, b, c, a, c, d, a, c, b, a, d, c });
        }

        private void Grow(Rect r)
        {
            MinX = Math.Min(MinX, r.MinX); MinY = Math.Min(MinY, r.MinY);
            MaxX = Math.Max(MaxX, r.MaxX); MaxY = Math.Max(MaxY, r.MaxY);
        }
    }

    // -------------------------------------------------------------------------
    // DirectContext3D server
    // -------------------------------------------------------------------------

    private static MultiServerService? Service()
        => ExternalServiceRegistry.GetService(ExternalServices.BuiltInExternalServices.DirectContext3DService) as MultiServerService;

    private static void Register(OutlineServer server)
    {
        var service = Service() ?? throw new InvalidOperationException("Revit's DirectContext3D service is not available.");
        Unregister(service);
        service.AddServer(server);
        var active = new List<Guid>(service.GetActiveServerIds());
        if (!active.Contains(OutlineServer.ServerGuid)) active.Add(OutlineServer.ServerGuid);
        service.SetActiveServers(active);
    }

    private static void Unregister(MultiServerService service)
    {
        try
        {
            var active = new List<Guid>(service.GetActiveServerIds());
            if (active.Remove(OutlineServer.ServerGuid)) service.SetActiveServers(active);
        }
        catch { /* not active */ }
        try
        {
            if (service.IsRegisteredServerId(OutlineServer.ServerGuid)) service.RemoveServer(OutlineServer.ServerGuid);
        }
        catch { /* not registered */ }
    }

    private sealed class OutlineServer : IDirectContext3DServer
    {
        public static readonly Guid ServerGuid = new("8E3C5A71-2F4B-4C9D-A6E0-5B1D7C3F9A24");

        private readonly Document _doc;
        private readonly ElementId _viewId;
        private readonly OutlineGeometry _geo;
        private readonly object _sync = new();
        private volatile bool _released;
        private VertexFormat? _format;
        private EffectInstance? _effect;
        private VertexBuffer? _triVb, _lineVb;
        private IndexBuffer? _triIb, _lineIb;

        public OutlineServer(Document doc, ElementId viewId, OutlineGeometry geo)
        {
            _doc = doc;
            _viewId = viewId;
            _geo = geo;
        }

        public void Release()
        {
            _released = true;
            lock (_sync) { _triVb = _lineVb = null; _triIb = _lineIb = null; _effect = null; _format = null; }
        }

        public Guid GetServerId() => ServerGuid;
        public ExternalServiceId GetServiceId() => ExternalServices.BuiltInExternalServices.DirectContext3DService;
        public string GetName() => "CT | Revit container outlines";
        public string GetVendorId() => "CTR";
        public string GetDescription() => "Temporary option-container outlines drawn by the Logic Graph diagnostic.";
        public string GetApplicationId() => string.Empty;
        public string GetSourceId() => string.Empty;
        public bool UsesHandles() => false;
        public bool UseInTransparentPass(View dBView) => false;

        public bool CanExecute(View dBView)
        {
            try
            {
                return !_released && dBView != null && _doc.IsValidObject
                    && dBView.Id.Equals(_viewId) && dBView.Document.Equals(_doc);
            }
            catch { return false; }
        }

        public Outline GetBoundingBox(View dBView)
            => new(new XYZ(_geo.MinX - 1, _geo.MinY - 1, _geo.Z - 1), new XYZ(_geo.MaxX + 1, _geo.MaxY + 1, _geo.Z + 1));

        public void RenderScene(View dBView, DisplayStyle displayStyle)
        {
            try
            {
                lock (_sync)
                {
                    if (_released) return;
                    if (_format == null || !_format.IsValid()) _format = new VertexFormat(VertexFormatBits.PositionColored);
                    if (_effect == null || !_effect.IsValid()) _effect = new EffectInstance(VertexFormatBits.PositionColored);
                    Flush(ref _triVb, ref _triIb, _geo.TriPoints, _geo.TriColors, _geo.TriIndices, triangles: true);
                    Flush(ref _lineVb, ref _lineIb, _geo.LinePoints, _geo.LineColors, _geo.LineIndices, triangles: false);
                }
            }
            catch { /* never throw out of a render callback */ }
        }

        /// <summary>Buffers are made inside RenderScene (the API requires it)
        /// and rebuilt whenever the graphics state invalidates them.</summary>
        private void Flush(ref VertexBuffer? vb, ref IndexBuffer? ib,
                           List<XYZ> points, List<Rgb> colors, List<int> indices, bool triangles)
        {
            if (points.Count == 0 || indices.Count == 0) return;
            int perPrimitive = triangles ? 3 : 2;
            int primitives = indices.Count / perPrimitive;

            if (vb == null || !vb.IsValid() || ib == null || !ib.IsValid())
            {
                int floats = points.Count * VertexPositionColored.GetSizeInFloats();
                vb = new VertexBuffer(floats);
                vb.Map(floats);
                var vertices = vb.GetVertexStreamPositionColored();
                for (int i = 0; i < points.Count; i++)
                {
                    var c = colors[i];
                    vertices.AddVertex(new VertexPositionColored(points[i], new ColorWithTransparency(c.R, c.G, c.B, 0)));
                }
                vb.Unmap();

                int shorts = primitives * (triangles ? IndexTriangle.GetSizeInShortInts() : IndexLine.GetSizeInShortInts());
                ib = new IndexBuffer(shorts);
                ib.Map(shorts);
                if (triangles)
                {
                    var stream = ib.GetIndexStreamTriangle();
                    for (int k = 0; k + 2 < indices.Count; k += 3)
                        stream.AddTriangle(new IndexTriangle(indices[k], indices[k + 1], indices[k + 2]));
                }
                else
                {
                    var stream = ib.GetIndexStreamLine();
                    for (int k = 0; k + 1 < indices.Count; k += 2)
                        stream.AddLine(new IndexLine(indices[k], indices[k + 1]));
                }
                ib.Unmap();
            }

            DrawContext.FlushBuffer(vb, points.Count, ib, primitives * perPrimitive, _format!, _effect!,
                                    triangles ? PrimitiveType.TriangleList : PrimitiveType.LineList, 0, primitives);
        }
    }

    // -------------------------------------------------------------------------
    // Labels (TemporaryGraphicsManager: transient, not saved, no undo)
    // -------------------------------------------------------------------------

    /// <summary>One chip per record (top-edge centre) and per stray OptBox.
    /// Returns a note when some or all labels could not be placed.</summary>
    private static string? AddLabels(Document doc, View view, Scan scan, double z)
    {
        var items = new List<(string Text, Rgb Tone, XYZ At)>();
        foreach (var rec in scan.Records)
        {
            if (rec.Rect == null) continue;
            string text = rec.IsCore ? "CORE" : rec.Matched ? rec.Label : "NOT IN GRAPH · " + rec.Label;
            items.Add((text, rec.IsCore ? CoreTone : rec.Matched ? MatchTone : MissTone, new XYZ(rec.Rect.CenterX, rec.Rect.MaxY, z)));
        }
        foreach (var rec in scan.Records.Where(r => r.DriftedBox != null))
            items.Add(("OptBox off record · " + rec.Code, DriftTone, new XYZ(rec.DriftedBox!.CenterX, rec.DriftedBox.MaxY, z)));
        foreach (var box in scan.OrphanBoxes)
            items.Add(("OptBox, no record · " + box.Code, OrphanTone, new XYZ(box.Rect.CenterX, box.Rect.MaxY, z)));
        if (items.Count == 0) return null;

        string parent = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CTR", "ContainerOutlines");
        try
        {
            if (System.IO.Directory.Exists(parent))
                foreach (var stale in System.IO.Directory.GetDirectories(parent))
                    try { System.IO.Directory.Delete(stale, recursive: true); } catch { /* in use */ }
        }
        catch { /* temp clean-up only */ }
        string dir = System.IO.Path.Combine(parent, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));

        TemporaryGraphicsManager mgr;
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            mgr = TemporaryGraphicsManager.GetTemporaryGraphicsManager(doc);
        }
        catch (Exception ex) { return "labels unavailable: " + ex.Message; }

        lock (Gate) { _labelDoc = doc; _labelDir = dir; }
        int added = 0;
        string? firstError = null;
        for (int i = 0; i < items.Count && i < MaxLabels; i++)
        {
            try
            {
                string path = WriteLabel(dir, i, items[i].Text, items[i].Tone);
                int index = mgr.AddControl(new InCanvasControlData(path, items[i].At), view.Id);
                lock (Gate) Labels.Add(index);
                added++;
            }
            catch (Exception ex) { firstError ??= ex.Message; }
        }

        if (firstError != null) return $"{items.Count - added} of {items.Count} label(s) not placed: {firstError}";
        if (items.Count > MaxLabels) return $"only the first {MaxLabels} of {items.Count} labels are placed";
        return null;
    }

    /// <summary>A label chip as a 24-bit .bmp (the only format InCanvasControlData takes).</summary>
    private static string WriteLabel(string dir, int index, string text, Rgb tone)
    {
        if (text.Length > 64) text = text[..63] + "…";
        var typeface = new WpfMedia.Typeface(new WpfMedia.FontFamily("Segoe UI"), System.Windows.FontStyles.Normal,
                                             System.Windows.FontWeights.SemiBold, System.Windows.FontStretches.Normal);
        var formatted = new WpfMedia.FormattedText(text, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                                                   typeface, 12, WpfMedia.Brushes.White, 1.0);
        int w = (int)Math.Ceiling(formatted.WidthIncludingTrailingWhitespace) + 12;
        int h = (int)Math.Ceiling(formatted.Height) + 6;

        var visual = new WpfMedia.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new WpfMedia.SolidColorBrush(WpfMedia.Color.FromRgb(tone.R, tone.G, tone.B)), null,
                             new System.Windows.Rect(0, 0, w, h));
            dc.DrawText(formatted, new System.Windows.Point(6, 3));
        }
        var bitmap = new WpfImaging.RenderTargetBitmap(w, h, 96, 96, WpfMedia.PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new WpfImaging.BmpBitmapEncoder();
        encoder.Frames.Add(WpfImaging.BitmapFrame.Create(
            new WpfImaging.FormatConvertedBitmap(bitmap, WpfMedia.PixelFormats.Bgr24, null, 0)));
        string path = System.IO.Path.Combine(dir, $"ctr{index:000}.bmp");
        using (var fs = System.IO.File.Create(path)) encoder.Save(fs);
        return path;
    }

    // -------------------------------------------------------------------------
    // Report
    // -------------------------------------------------------------------------

    private static string Summarize(Scan scan, View view, int drawn, string? notDrawn, string? labelNote)
    {
        var sb = new StringBuilder();
        sb.Append(drawn > 0 ? $"Container outlines in '{view.Name}'" : $"Container report (not drawn: {notDrawn})");
        sb.Append(": ");
        if (!scan.BlobPresent) sb.Append("NO CT | Revit data in this model. ");
        else if (scan.BlobError != null) sb.Append("the storage blob is unreadable. ");
        if (scan.TypedError != null) sb.Append("TYPED LOAD FAILS — the census reads 0 containers (that alone breaks the association). ");
        int options = scan.Options.Count();
        sb.Append($"{scan.Matched} of {options} container(s) match the graph");
        if (scan.Unmatched > 0) sb.Append($", {scan.Unmatched} don't (red)");
        if (scan.GraphMissing.Count > 0) sb.Append($"; {scan.GraphMissing.Count} graph value(s) have no container");
        if (scan.Drifted > 0) sb.Append($"; {scan.Drifted} OptBox(es) off their record (orange)");
        if (scan.OrphanBoxes.Count > 0) sb.Append($"; {scan.OrphanBoxes.Count} OptBox(es) without a record (purple)");
        if (labelNote != null) sb.Append($". Labels: {labelNote}");
        sb.Append(". Click the menu item again to remove.");
        return sb.ToString();
    }

    private static string FormatReport(Document doc, View view, Scan scan, string panelCensus,
                                       int drawn, double? z, string? notDrawn, string? labelNote)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CONTAINER OUTLINES — {doc.Title} — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Active view: {view.Name} ({view.ViewType})");
        sb.AppendLine();

        sb.AppendLine("STORAGE (the CT | Revit blob)");
        if (!scan.BlobPresent) sb.AppendLine("  ✗ No CT | Revit data in this model.");
        else sb.AppendLine($"  Blob present: {scan.BlobLength:N0} characters");
        if (scan.BlobError != null) sb.AppendLine($"  ✗ {scan.BlobError}");
        if (scan.SectionNote != null) sb.AppendLine($"  ✗ {Cap(scan.SectionNote)}");
        else if (scan.BlobPresent && scan.BlobError == null) sb.AppendLine($"  Containers section: {scan.RawCount} record(s) in the raw JSON");
        if (scan.TypedError != null)
        {
            sb.AppendLine("  ✗ TYPED LOAD FAILED — this is what the census, the Solver and Base House read:");
            sb.AppendLine($"      {scan.TypedError}");
            sb.AppendLine("    The census (ContainerOffsetTable.Build) swallows this error and sees ZERO containers,");
            sb.AppendLine("    so every value shows \"no ctr\" although the records below are intact.");
        }
        else if (scan.TypedCount != null)
        {
            string agree = scan.TypedCount == scan.RawCount ? "agrees with the raw JSON" : $"DISAGREES with the raw JSON ({scan.RawCount})";
            sb.AppendLine($"  Typed load: OK — {scan.TypedCount} container(s), {agree}");
        }
        sb.AppendLine($"  Logic Graph census (badges): {panelCensus}");
        foreach (var u in scan.Unreadable) sb.AppendLine($"  ✗ Record {u}");
        sb.AppendLine();

        int options = scan.Options.Count();
        sb.AppendLine("ASSOCIATION (census rule: \"Code : Value\" exactly, else the record key = the value code)");
        sb.AppendLine($"  Graph on this tab: {scan.GraphValues} value(s) on {scan.GraphNodes} node(s)"
                      + (scan.GraphNoContainerValues > 0 ? $", {scan.GraphNoContainerValues} on No Container nodes" : ""));
        sb.AppendLine($"  Containers matched to a graph value: {scan.Matched} of {options}"
                      + (scan.Records.Any(r => r.IsCore) ? " (+ Core)" : " — NO CORE RECORD"));
        if (scan.Unmatched > 0)
        {
            sb.AppendLine($"  ✗ Containers the graph cannot match ({scan.Unmatched}, red):");
            foreach (var r in scan.Options.Where(r => !r.Matched).OrderBy(r => r.Code, StringComparer.Ordinal))
                sb.AppendLine($"      {r.Code}  →  {r.Label}  — {r.Hint}");
        }
        if (scan.GraphMissing.Count > 0)
        {
            sb.AppendLine($"  ✗ Graph values with no container ({scan.GraphMissing.Count}):");
            foreach (var g in scan.GraphMissing.OrderBy(g => g.Code, StringComparer.Ordinal).ThenBy(g => g.Value, StringComparer.Ordinal))
                sb.AppendLine($"      {g.Code} : {g.Value}   (value code {Make(g.Code, g.Value) ?? "?"})");
        }
        sb.AppendLine();

        sb.AppendLine("OPTBOX HANDLES (model)");
        if (scan.BoxError != null) sb.AppendLine($"  ✗ Reading the OptBoxes failed: {scan.BoxError}");
        sb.AppendLine($"  Keyed OptBox instances: {scan.KeyedBoxes}; unkeyed (nesting boxes, ignored by design): {scan.UnkeyedBoxes}");
        var noBox = scan.Records.Where(r => !r.HasBox).ToList();
        if (noBox.Count > 0)
            sb.AppendLine($"  Records without an OptBox ({noBox.Count}): {string.Join(", ", noBox.Select(r => r.Code))}");
        foreach (var r in scan.Records.Where(r => r.DriftedBox != null))
            sb.AppendLine($"  ✗ {r.Code}: {r.DriftText} (orange)");
        foreach (var b in scan.OrphanBoxes)
            sb.AppendLine($"  ✗ OptBox {b.Id} carries key \"{b.Code}\", which has no container record (purple)");
        foreach (var b in scan.DuplicateBoxes)
            sb.AppendLine($"  ✗ Duplicate OptBox {b.Id} for \"{b.Code}\" (purple outline; the first instance is the handle)");
        sb.AppendLine();

        sb.AppendLine("DRAWING");
        if (drawn > 0)
        {
            sb.AppendLine($"  {drawn} outline(s) in '{view.Name}' at Z = {z:0.00} ft — temporary graphics, nothing added to the model.");
            sb.AppendLine("  Blue = Core · green = matched · red = not in the graph · orange = OptBox off its record");
            sb.AppendLine("  (linked to the record's centre) · purple = OptBox without a record / duplicate.");
            sb.AppendLine("  A snapshot: click the menu item again to remove, twice to re-read. Outlines outside the");
            sb.AppendLine("  view's crop region or view range are clipped.");
            if (labelNote != null) sb.AppendLine($"  Labels: {labelNote}");
        }
        else sb.AppendLine($"  Not drawn: {notDrawn}");

        sb.AppendLine();
        sb.AppendLine("CONTAINER RECORDS");
        foreach (var r in scan.Records.OrderBy(r => r.IsCore ? 0 : 1).ThenBy(r => r.Code, StringComparer.Ordinal))
        {
            string state = r.IsCore ? "core" : r.Matched ? "ok" : "NOT IN GRAPH";
            string rect = r.Rect == null ? "no rectangle"
                : $"centre ({r.Rect.CenterX:0.00}, {r.Rect.CenterY:0.00}) ft, {r.Rect.Width:0.00} × {r.Rect.Height:0.00} ft";
            sb.AppendLine($"  [{state}] {r.Code}  ({r.Label})  {rect}{(r.HasBox ? "" : "  · no OptBox")}");
        }
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string Key(string optionCode, string valueName) => GraphModelCensus.Key(optionCode, valueName);

    private static string? Make(string optionCode, string valueName)
    {
        try { return ValueCodes.Make(optionCode, valueName); }
        catch { return null; }
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Case-insensitive property, like the typed load (PropertyNameCaseInsensitive).</summary>
    private static JsonNode? Prop(JsonObject o, string name)
    {
        foreach (var (key, value) in o)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static string Str(JsonNode? node)
    {
        try { return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty; }
        catch { return string.Empty; }
    }

    private static double? Num(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        try { if (v.TryGetValue<double>(out var d)) return d; } catch { /* not a number */ }
        try
        {
            if (v.TryGetValue<string>(out var s)
                && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        }
        catch { /* not a string */ }
        return null;
    }
}
