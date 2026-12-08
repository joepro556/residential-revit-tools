// =============================================================================
// CTR.App — Keynote Schedule Builder (the "Update Keynote Schedules" sweep)
// =============================================================================
// Rebuilds the per-sheet keynote schedules from what is actually tagged:
//
//   1. Normalise every keynote-tagged element's Key.Tag to the current layout
//      (comma vs stacked) — flipping the Settings switch is one sweep.
//   2. For each sheet, collect the keynote tags VISIBLE in each placed view
//      (view-scoped collector → crop and dependent views handled by Revit) and
//      union their hosts' keys.
//   3. Reconcile one CTR_KeynoteRow instance per (sheet, key) in a hidden
//      drafting view: create missing, refresh descriptions from the database,
//      delete stale.
//   4. Per sheet with keynotes: ensure a Note Block schedule "<Title> - <No>"
//      (fields KEY / DESCRIPTION, hidden Key.Sheet filtered to the sheet
//      number, sorted by key) and place it once on the sheet (existing
//      instances keep the user's position). Sheets that lost all keynotes
//      have their schedule removed.
//
// Everything after the family load runs in ONE transaction.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.Keynotes;

public sealed class KeynoteScheduleReport
{
    public int SheetsWithKeynotes;
    public int TagsFound;
    public int TagsNormalized;
    public int RowsCreated, RowsUpdated, RowsDeleted;
    public int SchedulesCreated, SchedulesPlaced, SchedulesRemoved;
    public readonly List<string> Warnings = new();

    public string Summary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Keynote tags found:            {TagsFound}");
        sb.AppendLine($"Sheets with keynotes:          {SheetsWithKeynotes}");
        sb.AppendLine($"Schedule rows  +{RowsCreated} / ~{RowsUpdated} / −{RowsDeleted}");
        sb.AppendLine($"Schedules created:             {SchedulesCreated}");
        sb.AppendLine($"Schedules placed on sheets:    {SchedulesPlaced}");
        sb.AppendLine($"Schedules removed:             {SchedulesRemoved}");
        if (TagsNormalized > 0) sb.AppendLine($"Tag values re-laid-out:        {TagsNormalized}");
        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Warnings:");
            foreach (var w in Warnings.Take(20)) sb.AppendLine("  • " + w);
            if (Warnings.Count > 20) sb.AppendLine($"  …and {Warnings.Count - 20} more");
        }
        return sb.ToString().TrimEnd();
    }
}

public static class KeynoteScheduleBuilder
{
    public const string DataViewName = "CTR Keynote Data (do not delete)";

    /// <summary>
    /// Run the sweep on <paramref name="doc"/>. Must be called from a valid API
    /// context with NO transaction open. Returns null with
    /// <paramref name="error"/> when it couldn't start.
    /// </summary>
    public static KeynoteScheduleReport? Run(Document doc, KeynoteDatabase db, out string? error)
    {
        error = null;
        var report = new KeynoteScheduleReport();

        var pset = KeynoteParameters.Resolve(doc);
        if (!pset.HasTag)
        {
            error = $"The shared parameter \"{KeynoteParameters.TagParam}\" was not found in this project or in the "
                  + $"shared parameter file ({pset.SharedFilePath ?? "none set"}).";
            return null;
        }

        // Row family (may need Key.Sheet added to the shared parameter file first).
        var rowFamily = KeynoteRowFamily.Find(doc) ?? KeynoteRowFamily.AdoptLegacy(doc);
        if (rowFamily == null)
        {
            if (pset.SheetDef == null && pset.SheetGuid == null)
            {
                var ask = new TaskDialog("Keynotes")
                {
                    MainInstruction = $"Add \"{KeynoteParameters.SheetParam}\" to the shared parameter file?",
                    MainContent =
                        "The per-sheet keynote schedules need one more shared parameter, "
                      + $"{KeynoteParameters.SheetParam} (Text), which filters each schedule to its sheet. "
                      + "It will be added to the same group as Key.Tag in:\n\n"
                      + (pset.SharedFilePath ?? "(no shared parameter file set)"),
                    CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
                    DefaultButton = TaskDialogResult.Yes,
                };
                if (ask.Show() != TaskDialogResult.Yes)
                {
                    error = $"Cancelled — {KeynoteParameters.SheetParam} is required for the schedules.";
                    return null;
                }
                string? defError = KeynoteParameters.EnsureSharedDefinition(
                    doc, KeynoteParameters.SheetParam, SpecTypeId.String.Text,
                    "CT-R keynote schedule row: sheet number filter", out var sheetDef);
                if (defError != null) { error = defError; return null; }
                pset.SheetDef  = sheetDef;
                pset.SheetGuid = sheetDef?.GUID;
            }

            rowFamily = KeynoteRowFamily.EnsureLoaded(doc, pset, db.Directory, out error);
            if (rowFamily == null) return null;
            pset = KeynoteParameters.Resolve(doc);   // the load registered the SPEs
        }

        if (pset.TagGuid == null || pset.DefineGuid == null || pset.SheetGuid == null)
        {
            error = "The keynote row family is loaded but its parameters could not be resolved "
                  + $"({KeynoteParameters.TagParam} / {KeynoteParameters.DefineParam} / {KeynoteParameters.SheetParam}).";
            return null;
        }

        var rowSymbolId = rowFamily.GetFamilySymbolIds().FirstOrDefault();
        if (rowSymbolId == null || rowSymbolId == ElementId.InvalidElementId)
        {
            error = $"{KeynoteRowFamily.FamilyName} has no type.";
            return null;
        }

        var tagSymbol = KeynoteTags.ResolveSymbol(doc, db.Settings, out var tagError);
        if (tagSymbol == null)
        {
            error = tagError;
            return null;
        }
        var tagFamilyId = tagSymbol.Family.Id;

        using var t = new Transaction(doc, "CT | Revit: Update Keynote Schedules");
        try
        {
            t.Start();
            var opts = t.GetFailureHandlingOptions();
            opts.SetFailuresPreprocessor(new WarningSwallower());
            t.SetFailureHandlingOptions(opts);

            KeynoteParameters.EnsureTagBinding(doc, pset);

            var rowSymbol = (FamilySymbol)doc.GetElement(rowSymbolId);
            if (!rowSymbol.IsActive) rowSymbol.Activate();

            // ---- 1. Normalise tag values -------------------------------------
            var allTags = new FilteredElementCollector(doc).OfClass(typeof(IndependentTag))
                .Cast<IndependentTag>()
                .Where(x => KeynoteTags.IsKeynoteTag(doc, x, tagFamilyId))
                .ToList();
            report.TagsFound = allTags.Count;

            var normalised = new HashSet<ElementId>();
            foreach (var tag in allTags)
            {
                var host = KeynoteTags.HostOf(doc, tag);
                if (host == null || !normalised.Add(host.Id)) continue;
                var p = KeynoteParameters.TagParameter(host, pset);
                if (p == null || p.IsReadOnly) continue;
                string current = p.AsString() ?? string.Empty;
                string wanted  = KeynoteKeys.Join(KeynoteKeys.SplitMarked(current), db.Settings);
                if (!string.Equals(current, wanted, StringComparison.Ordinal))
                {
                    p.Set(wanted);
                    report.TagsNormalized++;
                }
            }

            // ---- 2. Sheet → keys --------------------------------------------
            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsPlaceholder)
                .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // key → "any occurrence on this sheet is optional" (drives the *
            // suffix in the KEY column and the footnote row).
            var sheetKeys = new Dictionary<ElementId, SortedDictionary<string, bool>>();
            foreach (var sheet in sheets)
            {
                var keys = new SortedDictionary<string, bool>(KeynoteKeys.Comparer);
                foreach (var viewId in sheet.GetAllPlacedViews())
                {
                    foreach (var tag in KeynoteTags.TagsInView(doc, viewId, tagFamilyId))
                    {
                        var host = KeynoteTags.HostOf(doc, tag);
                        if (host == null) continue;
                        var p = KeynoteParameters.TagParameter(host, pset);
                        foreach (var m in KeynoteKeys.SplitMarked(p?.AsString()))
                            keys[m.Key] = m.Opt || (keys.TryGetValue(m.Key, out var o) && o);
                    }
                }
                sheetKeys[sheet.Id] = keys;
                if (keys.Count > 0) report.SheetsWithKeynotes++;
            }

            // ---- 3. Row instances -------------------------------------------
            var dataView = EnsureDataView(doc);
            var existingRows = new Dictionary<(string Sheet, string Key), FamilyInstance>();
            var duplicates   = new List<ElementId>();
            foreach (FamilyInstance fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)))
            {
                try
                {
                    if (fi.Symbol?.Family?.Id != rowFamily.Id) continue;
                    string sheetNo = KeynoteParameters.SheetParameter(fi, pset)?.AsString() ?? string.Empty;
                    string key     = KeynoteParameters.TagParameter(fi, pset)?.AsString() ?? string.Empty;
                    var id = (sheetNo.Trim(), key.Trim());
                    if (existingRows.ContainsKey(id)) duplicates.Add(fi.Id);
                    else existingRows[id] = fi;
                }
                catch { /* skip odd instance */ }
            }
            if (duplicates.Count > 0) { doc.Delete(duplicates); report.RowsDeleted += duplicates.Count; }

            var keep = new HashSet<(string, string)>();
            int rowIndex = 0;
            foreach (var sheet in sheets)
            {
                var keys = sheetKeys[sheet.Id];
                if (keys.Count == 0) continue;
                string sheetNo = sheet.SheetNumber.Trim();
                string rowSheet = RowSheetValue(sheetNo);

                void EnsureRow(string sheetValue, string keyValue, string text)
                {
                    var id = (sheetValue, keyValue);
                    keep.Add(id);
                    if (existingRows.TryGetValue(id, out var row))
                    {
                        bool changed = false;
                        // Repair rows whose values never landed (or predate a format change).
                        if (!string.Equals(ReadRowValue(row, pset.TagGuid, KeynoteParameters.TagParam), keyValue, StringComparison.Ordinal))
                            changed |= SetRowValue(row, pset.TagGuid, KeynoteParameters.TagParam, keyValue, report);
                        if (!string.Equals(ReadRowValue(row, pset.DefineGuid, KeynoteParameters.DefineParam), text, StringComparison.Ordinal))
                            changed |= SetRowValue(row, pset.DefineGuid, KeynoteParameters.DefineParam, text, report);
                        if (changed) report.RowsUpdated++;
                        return;
                    }

                    var pt   = new XYZ((rowIndex % 20) * 0.5, -(rowIndex / 20) * 0.25, 0);
                    rowIndex++;
                    var inst = doc.Create.NewFamilyInstance(pt, rowSymbol, dataView);
                    SetRowValue(inst, pset.TagGuid,    KeynoteParameters.TagParam,    keyValue,   report);
                    SetRowValue(inst, pset.DefineGuid, KeynoteParameters.DefineParam, text,       report);
                    SetRowValue(inst, pset.SheetGuid,  KeynoteParameters.SheetParam,  sheetValue, report);
                    report.RowsCreated++;
                }

                bool anyOpt = false;
                foreach (var kv in keys)
                {
                    // Optional keynotes carry the * in the KEY column too.
                    EnsureRow(rowSheet, kv.Key + (kv.Value ? KeynoteKeys.OptMarker : string.Empty), db.TextFor(kv.Key));
                    anyOpt |= kv.Value;
                }

                // Footnote row, sorted to the bottom: its Key.Sheet carries a
                // trailing "~" so the (Key.Sheet, Key.Tag) sort puts it after
                // every real row while the Contains filter still matches.
                if (anyOpt)
                    EnsureRow(rowSheet + FootnoteSheetSuffix, KeynoteKeys.OptMarker, "Denotes an optional item");
            }

            var stale = existingRows.Where(kv => !keep.Contains(kv.Key)).Select(kv => kv.Value.Id).ToList();
            if (stale.Count > 0) { doc.Delete(stale); report.RowsDeleted += stale.Count; }

            // ---- 4. Schedules -----------------------------------------------
            string title  = string.IsNullOrWhiteSpace(db.Settings.ScheduleTitle) ? "KEYNOTES" : db.Settings.ScheduleTitle.Trim();
            string prefix = title + " - ";

            // Field identity comes from the ROW INSTANCES themselves. The
            // project can hold TWO same-named shared parameters (the
            // Key,Tag → Key.Tag GUID split), and the schedule field must bind
            // to the one the row family actually carries — a GUID lookup can
            // land on the other, leaving the KEY column blank.
            var probeRow = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .FirstOrDefault(fi => fi.Symbol?.Family?.Id == rowFamily.Id);
            var tagIds    = ParamIds(probeRow, pset.TagGuid,    KeynoteParameters.TagParam);
            var defineIds = ParamIds(probeRow, pset.DefineGuid, KeynoteParameters.DefineParam);
            var sheetIds  = ParamIds(probeRow, pset.SheetGuid,  KeynoteParameters.SheetParam);
            AddSpeFallback(doc, tagIds,    pset.TagGuid);
            AddSpeFallback(doc, defineIds, pset.DefineGuid);
            AddSpeFallback(doc, sheetIds,  pset.SheetGuid);

            foreach (var sheet in sheets)
            {
                var keys = sheetKeys[sheet.Id];
                string sheetNo = sheet.SheetNumber.Trim();

                // Our instance(s) already on this sheet (by schedule-name prefix).
                var instances = new FilteredElementCollector(doc, sheet.Id)
                    .OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                    .Where(i => doc.GetElement(i.ScheduleId) is ViewSchedule vs
                                && vs.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (keys.Count == 0)
                {
                    foreach (var inst in instances)
                    {
                        var sid = inst.ScheduleId;
                        doc.Delete(inst.Id);
                        try { doc.Delete(sid); } catch { /* shared with another sheet? leave it */ }
                        report.SchedulesRemoved++;
                    }
                    continue;
                }

                ViewSchedule? schedule = instances.Count > 0
                    ? doc.GetElement(instances[0].ScheduleId) as ViewSchedule
                    : null;

                string wantedName = prefix + sheetNo;
                schedule ??= new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule))
                    .Cast<ViewSchedule>()
                    .FirstOrDefault(vs => string.Equals(vs.Name, wantedName, StringComparison.OrdinalIgnoreCase));

                bool created = false;
                if (schedule == null)
                {
                    schedule = ViewSchedule.CreateNoteBlock(doc, rowFamily.Id);
                    created  = true;
                    report.SchedulesCreated++;
                }

                if (!string.Equals(schedule.Name, wantedName, StringComparison.Ordinal))
                {
                    try { schedule.Name = wantedName; }
                    catch { report.Warnings.Add($"Could not rename schedule for sheet {sheetNo} to \"{wantedName}\"."); }
                }

                Configure(schedule, tagIds, defineIds, sheetIds, RowSheetValue(sheetNo), report);
                ApplyAppearance(doc, schedule, created);

                if (instances.Count == 0)
                {
                    var origin = ScheduleOrigin(doc, sheet, db.Settings);
                    try
                    {
                        ScheduleSheetInstance.Create(doc, sheet.Id, schedule.Id, origin);
                        report.SchedulesPlaced++;
                    }
                    catch (Exception ex)
                    {
                        report.Warnings.Add($"Sheet {sheetNo}: could not place the keynote schedule ({ex.Message}).");
                    }
                }
            }

            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            error = "Updating the keynote schedules failed:\n" + ex.Message;
            return null;
        }

        return report;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Every parameter on a row instance that is the named shared
    /// parameter — by GUID and by (punctuation-tolerant) name. Key.Tag exists
    /// both as a project parameter and as the row family's own parameter, and
    /// a schedule field may read either slot, so rows are written through ALL
    /// of them.</summary>
    private static List<Parameter> RowParams(Element e, Guid? guid, string name)
    {
        var list = new List<Parameter>();
        try
        {
            foreach (Parameter p in e.Parameters)
            {
                bool match = false;
                try
                {
                    if (guid != null && p.IsShared && p.GUID == guid.Value) match = true;
                    else if (NameMatches(p.Definition?.Name, name)) match = true;
                }
                catch { /* some params throw on GUID */ }
                if (match) list.Add(p);
            }
        }
        catch { /* no parameters */ }
        return list;
    }

    private static bool NameMatches(string? a, string b)
    {
        static string Canon(string? s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder();
            foreach (char ch in s!) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            return sb.ToString();
        }
        return Canon(a) == Canon(b);
    }

    private static string ReadRowValue(Element e, Guid? guid, string name)
    {
        foreach (var p in RowParams(e, guid, name))
        {
            string? v = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
            if (!string.IsNullOrEmpty(v)) return v!;
        }
        return string.Empty;
    }

    /// <summary>Write <paramref name="value"/> through every matching parameter,
    /// verify by reading back, and report a diagnostic when it didn't stick.
    /// Returns true when something was written.</summary>
    private static bool SetRowValue(Element e, Guid? guid, string name, string value, KeynoteScheduleReport report)
    {
        var parms = RowParams(e, guid, name);
        bool wrote = false;
        foreach (var p in parms)
        {
            try
            {
                if (p.IsReadOnly || p.StorageType != StorageType.String) continue;
                if (p.Set(value)) wrote = true;
            }
            catch { /* try the next slot */ }
        }

        if (!string.Equals(ReadRowValue(e, guid, name), value, StringComparison.Ordinal) && report.Warnings.Count < 8)
        {
            var diag = parms.Count == 0
                ? "no parameter of that name on the row instance"
                : string.Join("; ", parms.Select(p =>
                {
                    string g; try { g = p.IsShared ? p.GUID.ToString("N")[..8] : "-"; } catch { g = "?"; }
                    return $"\"{p.Definition?.Name}\" {p.StorageType} ro={p.IsReadOnly} shared={p.IsShared} guid={g} value=\"{(p.StorageType == StorageType.String ? p.AsString() : p.AsValueString())}\"";
                }));
            report.Warnings.Add($"Row {e.Id}: could not write {name}=\"{value}\" — {diag}");
        }
        return wrote;
    }

    private static ViewDrafting EnsureDataView(Document doc)
    {
        var existing = new FilteredElementCollector(doc).OfClass(typeof(ViewDrafting))
            .Cast<ViewDrafting>()
            .FirstOrDefault(v => !v.IsTemplate && string.Equals(v.Name, DataViewName, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;

        // The data view a model got before the CTR rename: rename it and keep its rows.
        var legacy = new FilteredElementCollector(doc).OfClass(typeof(ViewDrafting))
            .Cast<ViewDrafting>()
            .FirstOrDefault(v => !v.IsTemplate
                && string.Equals(v.Name, CTR.Core.Compat.LegacyNames.KeynoteDataView, StringComparison.OrdinalIgnoreCase));
        if (legacy != null)
        {
            try { legacy.Name = DataViewName; } catch { /* keeps the old name; still found next time */ }
            return legacy;
        }

        var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(x => x.ViewFamily == ViewFamily.Drafting)
            ?? throw new InvalidOperationException("No drafting view type exists in this project.");

        var view = ViewDrafting.Create(doc, vft.Id);
        view.Name = DataViewName;
        return view;
    }

    /// <summary>Suffix on the footnote row's Key.Sheet value so the two-level
    /// (Key.Sheet, Key.Tag) sort lands it below every real row.</summary>
    private const string FootnoteSheetSuffix = "~";

    /// <summary>The Key.Sheet value written on every row of a sheet: the sheet
    /// number wrapped in delimiters ("|A101|"), so the schedule's Contains
    /// filter can match both real rows and the footnote row ("|A101|~")
    /// without ever matching another sheet ("|A10|" vs "|A101|").</summary>
    private static string RowSheetValue(string sheetNo) => "|" + sheetNo + "|";

    /// <summary>Parameter ids of the named shared parameter AS CARRIED BY an
    /// actual row instance (empty set when there's no row to probe).</summary>
    private static HashSet<ElementId> ParamIds(Element? probe, Guid? guid, string name)
    {
        var set = new HashSet<ElementId>();
        if (probe != null)
            foreach (var p in RowParams(probe, guid, name))
                try { set.Add(p.Id); } catch { /* skip */ }
        return set;
    }

    private static void AddSpeFallback(Document doc, HashSet<ElementId> set, Guid? guid)
    {
        if (set.Count > 0 || guid == null) return;
        try
        {
            var spe = SharedParameterElement.Lookup(doc, guid.Value);
            if (spe != null) set.Add(spe.Id);
        }
        catch { /* leave empty */ }
    }

    /// <summary>Fields KEY / DESCRIPTION (+ hidden Key.Sheet), filter to the
    /// sheet number, sort by key. Idempotent — re-applied on every sweep, so a
    /// renumbered sheet's schedule follows it and a schedule bound to the
    /// WRONG same-named parameter is rebound to the row family's own.</summary>
    private static void Configure(ViewSchedule schedule, ISet<ElementId> tagIds, ISet<ElementId> defineIds,
                                  ISet<ElementId> sheetIds, string rowSheetValue, KeynoteScheduleReport report)
    {
        var d = schedule.Definition;

        ScheduleField? tagField = null, defineField = null, sheetField = null;
        var others = new List<ScheduleFieldId>();
        for (int i = 0; i < d.GetFieldCount(); i++)
        {
            var f = d.GetField(i);
            if (tagIds.Contains(f.ParameterId))         tagField    = f;
            else if (defineIds.Contains(f.ParameterId)) defineField = f;
            else if (sheetIds.Contains(f.ParameterId))  sheetField  = f;
            else others.Add(f.FieldId);   // includes a same-named field bound to the other GUID
        }

        var schedulable = d.GetSchedulableFields();
        ScheduleField? Add(ISet<ElementId> ids)
        {
            var matches = schedulable.Where(x => ids.Contains(x.ParameterId)).ToList();
            var sf = matches.FirstOrDefault(x => x.FieldType == ScheduleFieldType.Instance) ?? matches.FirstOrDefault();
            return sf == null ? null : d.AddField(sf);
        }
        tagField    ??= Add(tagIds);
        defineField ??= Add(defineIds);
        sheetField  ??= Add(sheetIds);
        if (tagField == null || defineField == null || sheetField == null)
        {
            report.Warnings.Add($"Schedule \"{schedule.Name}\": keynote fields are not schedulable.");
            return;
        }

        foreach (var id in others)
        {
            try { d.RemoveField(id); } catch { /* keep */ }
        }

        tagField.ColumnHeading    = "KEY";
        defineField.ColumnHeading = "DESCRIPTION";
        sheetField.IsHidden       = true;

        try { d.SetFieldOrder(new List<ScheduleFieldId> { tagField.FieldId, defineField.FieldId, sheetField.FieldId }); }
        catch { /* order is cosmetic */ }

        // Contains (not Equal): the footnote row's Key.Sheet is "|A101|~".
        d.ClearFilters();
        d.AddFilter(new ScheduleFilter(sheetField.FieldId, ScheduleFilterType.Contains, rowSheetValue));

        // Sort by Key.Sheet first — a tie for every real row ("|A101|"), but it
        // drops the footnote ("|A101|~") to the bottom — then by key.
        d.ClearSortGroupFields();
        d.AddSortGroupField(new ScheduleSortGroupField(sheetField.FieldId, ScheduleSortOrder.Ascending));
        d.AddSortGroupField(new ScheduleSortGroupField(tagField.FieldId, ScheduleSortOrder.Ascending));

        d.IsItemized  = true;
        d.ShowTitle   = true;
        d.ShowHeaders = false;   // office standard: title only, no KEY/DESCRIPTION header row
    }

    /// <summary>Name of an optional schedule VIEW TEMPLATE that, when present
    /// in the project, controls the keynote schedules' whole Appearance tab.</summary>
    public const string AppearanceTemplateName = "CT-R Keynotes";

    /// <summary>Office-standard text styles looked up by name (skipped when the
    /// project doesn't have them).</summary>
    private const string TitleTextStyle = "Schedule Titles";
    private const string BodyTextStyle  = "3/32\" Trebuchet - Black";

    /// <summary>
    /// Appearance: a schedule view template named "CT-R Keynotes" wins (the
    /// office tunes the look in Revit, code stays out of it). Otherwise, on a
    /// NEWLY created schedule only (so manual tweaks survive re-runs), apply
    /// the office defaults: no grid lines, striped rows shown on sheets,
    /// title without headers, named text styles when the project has them.
    /// </summary>
    private static void ApplyAppearance(Document doc, ViewSchedule schedule, bool created)
    {
        try
        {
            var template = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule))
                .Cast<ViewSchedule>()
                .FirstOrDefault(v => v.IsTemplate
                    && string.Equals(v.Name, AppearanceTemplateName, StringComparison.OrdinalIgnoreCase));
            if (template != null)
            {
                if (schedule.ViewTemplateId != template.Id) schedule.ViewTemplateId = template.Id;
                return;
            }
        }
        catch { /* fall through to direct formatting */ }

        if (!created) return;

        try { schedule.Definition.ShowGridLines = false; } catch { /* not supported here */ }
        try { schedule.UseStripedRowsOnSheets = true; } catch { /* not supported here */ }
        // The master "Stripe Rows" toggle isn't in the verified API surface;
        // set it reflectively when the property exists.
        try { schedule.GetType().GetProperty("StripedRows")?.SetValue(schedule, true); } catch { /* absent */ }

        TrySetTextType(doc, schedule, TitleTextStyle, id => schedule.TitleTextTypeId = id);
        TrySetTextType(doc, schedule, BodyTextStyle,  id => schedule.BodyTextTypeId  = id);
    }

    private static void TrySetTextType(Document doc, ViewSchedule schedule, string name, Action<ElementId> set)
    {
        try
        {
            var tnt = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (tnt != null) set(tnt.Id);
        }
        catch { /* best effort */ }
    }

    /// <summary>Top-left corner for a NEW schedule instance: offset in from the
    /// titleblock's top-right corner (sheet outline when there's no titleblock).</summary>
    private static XYZ ScheduleOrigin(Document doc, ViewSheet sheet, KeynoteSettings s)
    {
        double maxX, maxY;
        var tb = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
            .WhereElementIsNotElementType().FirstOrDefault();
        var bb = tb?.get_BoundingBox(sheet);
        if (bb != null) { maxX = bb.Max.X; maxY = bb.Max.Y; }
        else
        {
            var o = sheet.Outline;
            maxX = o.Max.U; maxY = o.Max.V;
        }
        return new XYZ(maxX - s.ScheduleOffsetXIn / 12.0, maxY - s.ScheduleOffsetYIn / 12.0, 0);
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
