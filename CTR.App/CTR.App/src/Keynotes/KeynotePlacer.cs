// =============================================================================
// CTR.App — Keynote Placement Session
// =============================================================================
// The catalog-style placement loop behind the Keynote palette. Runs INSIDE an
// ExternalEvent (needs an API context for PickObject / PickPoint / txns):
//
//   pick element (or an existing keynote tag)
//     → merge the pending key into the element's Key.Tag (sorted, per layout)
//     → no keynote tag on that element in this view yet? pick the tag head
//       and IndependentTag.Create it with a leader
//     → repeat with the CURRENT pending key (the palette may have changed it
//       meanwhile — clicking another keynote while the loop runs just swaps
//       what the next pick places)
//   ESC at the element pick ends the session; ESC at the tag-head pick skips
//   that element and keeps looping.
//
// Remove mode does the inverse: pick → drop the key from Key.Tag; the tag is
// deleted when its last key goes.
//
// One transaction per pick, so ESC anywhere leaves nothing half-done.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.UI;
using RevitExceptions = Autodesk.Revit.Exceptions;

namespace CTR.App.Keynotes;

public sealed class KeynotePlacementSession
{
    private readonly UIApplication _uiApp;
    private volatile string? _pendingKey;
    private volatile bool    _removeMode;
    private volatile bool    _optMode;
    private volatile bool    _running;

    public KeynotePlacementSession(UIApplication uiApp) => _uiApp = uiApp;

    /// <summary>Key the NEXT pick places (or removes). May be changed from the
    /// WPF thread while the loop runs; null ends the loop at the next pick.</summary>
    public string? PendingKey { get => _pendingKey; set => _pendingKey = value; }

    public bool RemoveMode { get => _removeMode; set => _removeMode = value; }

    /// <summary>When on, added keynotes carry the OPT marker ("OPT [01.14.12]").
    /// Adding a key an element already has just flips its marker.</summary>
    public bool OptMode { get => _optMode; set => _optMode = value; }

    /// <summary>True while the pick loop is executing on Revit's thread.</summary>
    public bool IsRunning => _running;

    /// <summary>The keynote database the session reads settings + text from.</summary>
    public KeynoteDatabase Database { get; set; } = new();

    /// <summary>Progress messages, raised on Revit's thread.</summary>
    public event Action<string>? Status;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int VK_CONTROL = 0x11;

    /// <summary>True while the user is holding CTRL — sampled immediately after
    /// a pick returns, so "CTRL-click" is still down.</summary>
    private static bool IsCtrlDown() => (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;


    private void Report(string message) => Status?.Invoke(message);

    /// <summary>Run the loop. MUST be called from inside an ExternalEvent.</summary>
    public void Run()
    {
        var uiDoc = _uiApp.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (uiDoc == null || doc == null || doc.IsFamilyDocument)
        {
            Report("Open a project document to place keynotes.");
            return;
        }

        View? view = null;
        try { view = uiDoc.ActiveGraphicalView; } catch { /* null below */ }
        if (view == null || view.IsTemplate)
        {
            Report("Open a plan, section, elevation or detail view to place keynotes.");
            return;
        }

        var settings = Database.Settings;
        var symbol   = KeynoteTags.ResolveSymbol(doc, settings, out var symbolError);
        if (symbol == null)
        {
            Report("Keynote tag family not available.");
            TaskDialog.Show("Keynotes", symbolError ?? "No keynote tag family.");
            return;
        }

        var pset = KeynoteParameters.Resolve(doc);

        // Setup transaction: bind Key.Tag to every model category (no-op when
        // already complete) and activate the tag type.
        using (var t = new Transaction(doc, "CT | Revit: Keynote Setup"))
        {
            t.Start();
            string? bindError = KeynoteParameters.EnsureTagBinding(doc, pset);
            if (bindError != null)
            {
                t.RollBack();
                Report("Key.Tag parameter not available.");
                TaskDialog.Show("Keynotes", bindError);
                return;
            }
            if (!symbol.IsActive) symbol.Activate();
            t.Commit();
        }
        // Binding may have created the project's SharedParameterElement.
        pset = KeynoteParameters.Resolve(doc);

        var familyId = symbol.Family.Id;
        var filter   = new KeynoteSelectionFilter(doc, pset, familyId);

        _running = true;
        try
        {
            // The palette is the foreground window; Revit must be active for
            // the pick prompt to take input without an extra click.
            try { SetForegroundWindow(_uiApp.MainWindowHandle); } catch { /* cosmetic */ }

            while (true)
            {
                string? key = _pendingKey;
                if (string.IsNullOrWhiteSpace(key)) break;
                bool remove = _removeMode;

                string prompt = remove
                    ? $"Remove keynote {key}: select a keynote tag or its element (ESC to finish)"
                    : $"Keynote {key}: select an element or an existing keynote tag (ESC to finish)";
                Report(remove ? $"Removing {key} — pick an element (ESC to finish)"
                              : $"Placing {key} — pick an element (ESC to finish)");

                Reference picked;
                try
                {
                    picked = uiDoc.Selection.PickObject(ObjectType.Element, filter, prompt);
                }
                catch (RevitExceptions.OperationCanceledException)
                {
                    break;
                }

                var pickedElement = doc.GetElement(picked);
                if (pickedElement == null) continue;

                IndependentTag? tag;
                Element? host;
                if (pickedElement is IndependentTag it && KeynoteTags.IsKeynoteTag(doc, it, familyId))
                {
                    tag  = it;
                    host = KeynoteTags.HostOf(doc, it);
                    if (host == null) { Report("That keynote tag no longer points at an element."); continue; }
                }
                else
                {
                    host = pickedElement;
                    tag  = KeynoteTags.FindTagFor(doc, view, host.Id, familyId);
                }

                var param = KeynoteParameters.TagParameter(host, pset);
                if (param == null || param.IsReadOnly)
                {
                    Report($"{Describe(host)} has no editable {KeynoteParameters.TagParam} parameter.");
                    continue;
                }

                var keys = KeynoteKeys.SplitMarked(param.AsString());
                int at = keys.FindIndex(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase));

                if (remove)
                {
                    if (at < 0)
                    {
                        Report($"{key} is not on {Describe(host)}.");
                        continue;
                    }
                    keys.RemoveAt(at);
                    int tagsGone = 0;
                    Commit(doc, "CT | Revit: Remove Keynote", () =>
                    {
                        param.Set(KeynoteKeys.Join(keys, settings));
                        if (keys.Count == 0)
                        {
                            // Last key gone: the element may carry a tag in any
                            // number of views — delete them all, not just this
                            // view's, or the others linger showing nothing.
                            foreach (var t in KeynoteTags.TagsFor(doc, host.Id, familyId))
                            {
                                doc.Delete(t.Id);
                                tagsGone++;
                            }
                        }
                    });
                    Report(keys.Count == 0
                        ? $"Removed {key} from {Describe(host)} ({tagsGone} tag{(tagsGone == 1 ? "" : "s")} deleted)."
                        : $"Removed {key} from {Describe(host)}.");
                    continue;
                }

                bool opt        = _optMode;
                string label    = key + (opt ? KeynoteKeys.OptMarker : string.Empty);
                bool hasKey     = at >= 0;
                bool optChanged = hasKey && keys[at].Opt != opt;

                if (hasKey && tag != null)
                {
                    // The element carries the key AND this view already shows a
                    // keynote tag — the only possible change is the OPT marker.
                    if (!optChanged)
                    {
                        Report($"{label} is already on {Describe(host)}.");
                        continue;
                    }
                    keys[at] = keys[at] with { Opt = opt };
                    Commit(doc, "CT | Revit: Update Keynote", () => param.Set(KeynoteKeys.Join(keys, settings)));
                    Report(opt
                        ? $"Marked {key} as optional ({key}{KeynoteKeys.OptMarker}) on {Describe(host)}."
                        : $"Removed the optional marker from {key} on {Describe(host)}.");
                    continue;
                }

                // Keys live on the ELEMENT (view-independent); tags are one per
                // VIEW. An element that already carries this key but has no tag
                // in the active view still gets a tag placed here — fall through.
                if (hasKey)
                {
                    if (optChanged) keys[at] = keys[at] with { Opt = opt };
                }
                else
                {
                    keys.Add(new KeynoteKeys.MarkedKey(key!, opt));
                }

                // 3-click placement: click 1 was the element (its pick point =
                // the leader end), click 2 the leader elbow, click 3 which side
                // of the elbow the tag lands on. CTRL held on click 2 skips
                // click 3 and places the tag right there (the classic flow).
                XYZ? head = null, leaderEnd = null, elbow = null, sidePoint = null;
                if (tag == null)
                {
                    try { leaderEnd = picked.GlobalPoint; } catch { leaderEnd = null; }

                    // Rubber-band preview (LeaderPreview overlay): leader from
                    // the click-1 point chasing the cursor, then the fixed
                    // leader + shoulder + label ghost while the side is picked.
                    using (LeaderPreview.Start(uiDoc, view, leaderEnd, null, label, settings.ShoulderIn))
                    {
                        elbow = PickViewPoint(uiDoc, doc, view,
                            $"Keynote {label}: click the end of the leader (hold CTRL to place the tag there directly; ESC skips this element)");
                    }
                    if (elbow == null) { Report($"Skipped {Describe(host)}."); continue; }
                    head = elbow;

                    if (!IsCtrlDown() && leaderEnd != null)
                    {
                        using (LeaderPreview.Start(uiDoc, view, leaderEnd, elbow, label, settings.ShoulderIn))
                        {
                            sidePoint = PickViewPoint(uiDoc, doc, view,
                                $"Keynote {label}: click which side of the leader end the tag goes (ESC skips this element)");
                        }
                        if (sidePoint == null) { Report($"Skipped {Describe(host)}."); continue; }
                    }
                }

                string? err = Commit(doc, "CT | Revit: Place Keynote", () =>
                {
                    param.Set(KeynoteKeys.Join(keys, settings));
                    if (tag == null)
                    {
                        var created = IndependentTag.Create(doc, symbol.Id, view.Id, new Reference(host),
                                                            true, TagOrientation.Horizontal, head!);
                        if (sidePoint != null)
                            ApplyThreeClickLeader(doc, view, created, leaderEnd!, elbow!, sidePoint,
                                                  settings.ShoulderIn);
                    }
                });
                if (err != null)
                {
                    Report($"Could not place {label}: {err}");
                    continue;
                }

                Report(tag != null
                    ? $"Added {label} to the keynote tag on {Describe(host)} → {KeynoteKeys.Join(keys, KeynoteLayout.Right)}"
                    : hasKey
                        ? $"Placed a tag for {label} on {Describe(host)} in this view."
                        : $"Placed {label} on {Describe(host)}.");
            }
        }
        finally
        {
            _running = false;
        }

        Report("Keynote placement finished.");
    }

    /// <summary>
    /// Re-shape a freshly created tag into the 3-click form: FREE leader end
    /// exactly at the click-1 point on the element, elbow at click 2, and the
    /// tag level with the elbow on the click-3 side — leader attaching to the
    /// tag's near edge, last segment horizontal, with the office shoulder gap
    /// (<paramref name="shoulderIn"/>, paper inches — Settings → Keynotes)
    /// between elbow and edge.
    /// Best-effort: any failure leaves the tag as single-click placement.
    /// </summary>
    private static void ApplyThreeClickLeader(Document doc, View view, IndependentTag tag,
                                              XYZ leaderEnd, XYZ elbow, XYZ sidePoint, double shoulderIn)
    {
        try
        {
            var u = view.RightDirection;
            var v = view.UpDirection;
            double U(XYZ p) => p.DotProduct(u);
            double V(XYZ p) => p.DotProduct(v);

            double side = Math.Sign(U(sidePoint) - U(elbow));
            if (side == 0) side = 1;

            tag.LeaderEndCondition = LeaderEndCondition.Free;
            var tref = tag.GetTaggedReferences().FirstOrDefault();
            if (tref == null) return;
            tag.SetLeaderEnd(tref, leaderEnd);
            doc.Regenerate();

            // Measure the tag's footprint in view axes to find its near edge.
            var bb = tag.get_BoundingBox(view);
            if (bb == null)
            {
                tag.SetLeaderElbow(tref, elbow);
                return;
            }
            double minU = double.MaxValue, maxU = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;
            for (int i = 0; i < 8; i++)
            {
                var c = bb.Transform.OfPoint(new XYZ(
                    (i & 1) == 0 ? bb.Min.X : bb.Max.X,
                    (i & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                    (i & 4) == 0 ? bb.Min.Z : bb.Max.Z));
                minU = Math.Min(minU, U(c)); maxU = Math.Max(maxU, U(c));
                minV = Math.Min(minV, V(c)); maxV = Math.Max(maxV, V(c));
            }

            double scale    = Math.Max(1, view.Scale);
            double shoulder = Math.Max(0, shoulderIn) / 12.0 * scale;
            double nearU    = side > 0 ? minU : maxU;
            double du       = (U(elbow) + side * shoulder) - nearU;
            double dv       = V(elbow) - (minV + maxV) / 2.0;

            tag.TagHeadPosition = tag.TagHeadPosition + u * du + v * dv;
            doc.Regenerate();

            // Moving the head can re-derive leader geometry — re-assert both.
            tag.SetLeaderEnd(tref, leaderEnd);
            tag.SetLeaderElbow(tref, elbow);
        }
        catch
        {
            // Leave whatever Revit placed; the tag itself is valid.
        }
    }

    /// <summary>
    /// Pick a point in the view. Section / elevation / detail views have no
    /// implicit work plane, so PickPoint throws there until the view gets a
    /// sketch plane — create one facing the view and retry once.
    /// </summary>
    private static XYZ? PickViewPoint(UIDocument uiDoc, Document doc, View view, string prompt)
    {
        try
        {
            return uiDoc.Selection.PickPoint(prompt);
        }
        catch (RevitExceptions.OperationCanceledException)
        {
            return null;
        }
        catch (RevitExceptions.InvalidOperationException)
        {
            try
            {
                using (var t = new Transaction(doc, "CT | Revit: Keynote Work Plane"))
                {
                    t.Start();
                    var plane = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
                    view.SketchPlane = SketchPlane.Create(doc, plane);
                    t.Commit();
                }
                return uiDoc.Selection.PickPoint(prompt);
            }
            catch (RevitExceptions.OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Keynotes", "Couldn't pick a tag location in this view:\n" + ex.Message);
                return null;
            }
        }
    }

    private static string? Commit(Document doc, string name, Action work)
    {
        using var t = new Transaction(doc, name);
        try
        {
            t.Start();
            var opts = t.GetFailureHandlingOptions();
            opts.SetFailuresPreprocessor(new WarningSwallower());
            t.SetFailureHandlingOptions(opts);
            work();
            return t.Commit() == TransactionStatus.Committed ? null : "Revit rejected the change.";
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            return ex.Message;
        }
    }

    private static string Describe(Element e)
    {
        string cat = e.Category?.Name ?? e.GetType().Name;
        string name;
        try { name = e is FamilyInstance fi ? fi.Symbol?.Name ?? e.Name : e.Name; }
        catch { name = string.Empty; }
        return string.IsNullOrEmpty(name) ? $"{cat} {e.Id}" : $"{cat} \"{name}\" ({e.Id})";
    }

    /// <summary>Picks accept keynote tags of our family, or any element that
    /// carries a writable Key.Tag parameter.</summary>
    private sealed class KeynoteSelectionFilter : ISelectionFilter
    {
        private readonly Document _doc;
        private readonly KeynoteParamSet _pset;
        private readonly ElementId _familyId;

        public KeynoteSelectionFilter(Document doc, KeynoteParamSet pset, ElementId familyId)
        {
            _doc = doc; _pset = pset; _familyId = familyId;
        }

        public bool AllowElement(Element elem)
        {
            if (elem is IndependentTag t) return KeynoteTags.IsKeynoteTag(_doc, t, _familyId);
            if (elem is ElementType || elem is RevitLinkInstance) return false;
            var p = KeynoteParameters.TagParameter(elem, _pset);
            return p != null && !p.IsReadOnly;
        }

        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            foreach (var f in a.GetFailureMessages())
                if (f.GetSeverity() == FailureSeverity.Warning) a.DeleteWarning(f);
            return FailureProcessingResult.Continue;
        }
    }
}
