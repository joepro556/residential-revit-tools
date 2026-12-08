// =============================================================================
// CTR.App — Parameter Copy Dialog (code-behind)
// =============================================================================
// Modal companion to ParameterCopyCommand, laid out like Smart Filter. Because
// ShowDialog blocks inside the command's Execute, every handler here still
// runs in a valid Revit API context: reading a nested family (EditFamily) and
// the Apply transaction both happen right here on the API thread.
//
// The one thing that cannot happen while the dialog is up is PickObject —
// Revit's view cannot take clicks behind a modal window. So "▸ Pick" sets
// PickRequested and HIDES the window, which ends ShowDialog; the command then
// runs the pick in its own context, calls SelectFamily, and shows the same
// window again. Nothing touches EnableWindow (that was the bug the old modal
// Swap Family dialog had).
//
// Flow: choose a nested family (combo or Pick) → its parameters fill the left
// list → shuttle the ones to copy into the right list → Apply copies them in
// one transaction and reports; the lists refresh so a second round can start.
// =============================================================================

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.FamilyParams;

namespace CTR.App.UI;

public partial class ParameterCopyDialog : Window
{
    private readonly Document _doc;
    private readonly List<NestedFamilyEntry> _families;
    private readonly Dictionary<ElementId, List<NestedParamInfo>> _cache = new();

    private readonly List<ParamRow> _available = new();
    private readonly List<ParamRow> _chosen    = new();

    /// <summary>Set when the user clicked Pick: the window has hidden itself and
    /// the command must run PickObject, then show the window again.</summary>
    public bool PickRequested { get; set; }

    public ParameterCopyDialog(Document doc, List<NestedFamilyEntry> families)
    {
        InitializeComponent();
        _doc      = doc;
        _families = families;

        FamilyCombo.ItemsSource = _families;
        if (_families.Count == 1) FamilyCombo.SelectedIndex = 0;
        UpdateOptionState();
    }

    // -------------------------------------------------------------------------
    // Family choice
    // -------------------------------------------------------------------------

    /// <summary>Select the family the command picked in the view (no-op when it
    /// is not a nested loadable family).</summary>
    public void SelectFamily(ElementId familyId)
    {
        var entry = _families.FirstOrDefault(f => f.Id == familyId);
        if (entry == null)
        {
            MessageBox.Show(this,
                "That element is not an instance of a nested loadable family.",
                "Parameter Copy", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        FamilyCombo.SelectedItem = entry;
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        PickRequested = true;
        Hide();
    }

    private void FamilyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => LoadFamily(FamilyCombo.SelectedItem as NestedFamilyEntry, keepChosen: false);

    private void LoadFamily(NestedFamilyEntry? entry, bool keepChosen)
    {
        var chosenNames = keepChosen
            ? _chosen.Select(r => r.Info.Name).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        _available.Clear();
        _chosen.Clear();

        if (entry != null)
        {
            var infos = ReadParameters(entry);
            foreach (var info in infos)
            {
                var row = new ParamRow(info, ParentStatus(info));
                if (chosenNames.Contains(info.Name)) _chosen.Add(row);
                else _available.Add(row);
            }
        }
        RefreshLists();
    }

    private List<NestedParamInfo> ReadParameters(NestedFamilyEntry entry)
    {
        if (_cache.TryGetValue(entry.Id, out var cached)) return cached;

        var family = _doc.GetElement(entry.Id) as Family;
        if (family == null) return new List<NestedParamInfo>();

        List<NestedParamInfo> infos;
        var oldCursor = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            infos = NestedParameterReader.ReadParameters(_doc, family, out string? error);
            if (error != null)
            {
                MessageBox.Show(this, error, "Parameter Copy", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            Mouse.OverrideCursor = oldCursor;
        }

        _cache[entry.Id] = infos;
        return infos;
    }

    /// <summary>"" when absent from the parent, else why the row is greyed.</summary>
    private string ParentStatus(NestedParamInfo info)
    {
        try
        {
            var fm = _doc.FamilyManager;
            FamilyParameter? existing = null;
            if (info.IsShared)
            {
                try { existing = fm.get_Parameter(info.SharedGuid); } catch { }
            }
            existing ??= fm.get_Parameter(info.Name);
            if (existing == null) return string.Empty;

            bool sameType = string.Equals(existing.Definition.GetDataType()?.TypeId,
                                          info.DataType?.TypeId, StringComparison.Ordinal);
            return sameType
                ? "Already in this family — Apply reuses it and only links the nested parameter."
                : "Already in this family with a different data type — Apply leaves it alone.";
        }
        catch
        {
            return string.Empty;
        }
    }

    // -------------------------------------------------------------------------
    // Shuttle
    // -------------------------------------------------------------------------

    private void RefreshLists()
    {
        AvailableList.ItemsSource = null;
        AvailableList.ItemsSource = _available;
        ChosenList.ItemsSource    = null;
        ChosenList.ItemsSource    = _chosen;
        ApplyButton.IsEnabled     = _chosen.Count > 0;
    }

    private void Move(IEnumerable<ParamRow> rows, List<ParamRow> from, List<ParamRow> to)
    {
        foreach (var r in rows.ToList())
        {
            if (!from.Remove(r)) continue;
            to.Add(r);
        }
        // Keep the nested family's own ordering in both lists.
        to.Sort((a, b) => a.Order.CompareTo(b.Order));
        RefreshLists();
    }

    private void AddAll_Click(object sender, RoutedEventArgs e)
        => Move(_available, _available, _chosen);

    private void AddSelected_Click(object sender, RoutedEventArgs e)
        => Move(AvailableList.SelectedItems.Cast<ParamRow>(), _available, _chosen);

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
        => Move(ChosenList.SelectedItems.Cast<ParamRow>(), _chosen, _available);

    private void RemoveAll_Click(object sender, RoutedEventArgs e)
        => Move(_chosen, _chosen, _available);

    private void AvailableList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (AvailableList.SelectedItem is ParamRow row) Move(new[] { row }, _available, _chosen);
    }

    private void ChosenList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ChosenList.SelectedItem is ParamRow row) Move(new[] { row }, _chosen, _available);
    }

    // -------------------------------------------------------------------------
    // Options
    // -------------------------------------------------------------------------

    private void Option_Changed(object sender, RoutedEventArgs e) => UpdateOptionState();

    private void UpdateOptionState()
    {
        if (PriorityMap == null || PriorityFormula == null) return;
        // Priority only matters when a formula could stand in the way of a link.
        bool relevant = FormulasCheck.IsChecked == true && MapCheck.IsChecked == true;
        PriorityMap.IsEnabled     = relevant;
        PriorityFormula.IsEnabled = relevant;
    }

    // -------------------------------------------------------------------------
    // Apply
    // -------------------------------------------------------------------------

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (FamilyCombo.SelectedItem is not NestedFamilyEntry entry || _chosen.Count == 0) return;
        if (_doc.GetElement(entry.Id) is not Family family)
        {
            MessageBox.Show(this, "The nested family is no longer in this document.",
                "Parameter Copy", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var request = new ParameterCopyRequest
        {
            Nested             = family,
            All                = _available.Concat(_chosen).Select(r => r.Info).ToList(),
            Chosen             = _chosen.Select(r => r.Info).ToList(),
            IncludeFormulas    = FormulasCheck.IsChecked == true,
            MapParameters      = MapCheck.IsChecked == true,
            MapWinsOverFormula = PriorityMap.IsChecked == true,
        };

        ParameterCopyResult result;
        var oldCursor = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try { result = NestedParameterCopier.Run(_doc, request); }
        finally { Mouse.OverrideCursor = oldCursor; }

        if (result.Error != null)
        {
            CopiedCount.Text  = "0";
            CopiedDetail.Text = result.Error;
            new TaskDialog("Parameter Copy")
            {
                MainInstruction = "Nothing was copied.",
                MainContent     = result.Error,
                ExpandedContent = result.Skipped.Count + result.Notes.Count > 0
                    ? string.Join("\n", result.Skipped.Concat(result.Notes)) : null,
                FooterText      = result.LogPath != null ? "Details: " + result.LogPath : null,
            }.Show();
            return;
        }

        CopiedCount.Text  = result.Copied.ToString();
        CopiedDetail.Text = $"({result.Created} new, {result.Reused} reused, {result.Linked} linked)";

        var detail = new List<string>();
        if (result.Skipped.Count > 0)
        {
            detail.Add("Skipped:");
            detail.AddRange(result.Skipped.Select(s => "  • " + s));
        }
        if (result.Notes.Count > 0)
        {
            if (detail.Count > 0) detail.Add(string.Empty);
            detail.Add("Notes:");
            detail.AddRange(result.Notes.Select(s => "  • " + s));
        }
        new TaskDialog("Parameter Copy")
        {
            MainInstruction = $"Copied {result.Copied} parameter(s) from \"{entry.Name}\".",
            MainContent     = result.Summary(),
            ExpandedContent = detail.Count > 0 ? string.Join("\n", detail) : null,
            FooterText      = result.LogPath != null ? "Details: " + result.LogPath : null,
        }.Show();

        // The nested family may have changed (formulas moved up) and the parent
        // certainly has — re-read both so the lists show the new state.
        _cache.Remove(entry.Id);
        LoadFamily(entry, keepChosen: false);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
        => DialogResult = false;

    // -------------------------------------------------------------------------

    /// <summary>Row model shared by both lists.</summary>
    private sealed class ParamRow
    {
        private static int _next;

        public ParamRow(NestedParamInfo info, string parentStatus)
        {
            Info     = info;
            Order    = _next++;
            InParent = parentStatus.Length > 0;

            var tip = new List<string>
            {
                $"{info.Name} — {info.KindText} parameter" + (info.IsShared ? " (shared)" : string.Empty),
            };
            if (info.ValueText.Length > 0) tip.Add($"Value: {info.ValueText}");
            if (info.HasFormula)           tip.Add($"Formula: {info.Formula}");
            if (info.IsReporting)          tip.Add("Reporting parameter");
            if (InParent)                  tip.Add(parentStatus);
            Tip = string.Join("\n", tip);
        }

        public NestedParamInfo Info     { get; }
        public int             Order    { get; }
        public bool            InParent { get; }
        public string          Tip      { get; }
        public string          Name     => Info.Name;
        public string          FormulaText => Info.Formula ?? string.Empty;
    }
}
