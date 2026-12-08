// =============================================================================
// CTR.App — Align Viewports Dialog
// =============================================================================
// Picks the viewports to line up with the reference viewport, the alignment
// mode and the extras (crop copy, title match). Pure WPF over the candidate
// list ViewportAligner.Candidates built in the command — no Revit API calls.
//
// In "same model position" mode, rows the model frame can't serve (legends,
// drafting views, other view directions, split crops, rotated viewports) are
// disabled with the reason underneath; switching to "same viewport centre"
// enables them. Matching rows (same type, scale, orientation, other sheet)
// start ticked.
// =============================================================================

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.DrawingPackage;

namespace CTR.App.UI;

public partial class AlignViewportsDialog : Window
{
    private readonly List<AlignViewportRow> _all;
    private readonly ObservableCollection<AlignViewportRow> _visible = new();

    public IReadOnlyList<ElementId> SelectedIds { get; private set; } = Array.Empty<ElementId>();

    public ViewportAlignOptions Options => new()
    {
        Mode       = BoxModeRadio.IsChecked == true ? ViewportAlignMode.BoxCenter : ViewportAlignMode.ModelPosition,
        CopyCrop   = CropCheck.IsChecked == true,
        MatchTitle = TitleCheck.IsChecked == true,
    };

    public AlignViewportsDialog(string referenceText, IEnumerable<ViewportAlignCandidate> candidates)
    {
        InitializeComponent();
        ReferenceText.Text = referenceText;

        _all = candidates.Select(c => new AlignViewportRow(c)).ToList();
        foreach (var row in _all)
        {
            row.IsSelected = row.Candidate.Matches;
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AlignViewportRow.IsSelected)) UpdateCount();
            };
        }

        Items.ItemsSource = _visible;
        ApplyMode();
        RefreshVisible();
    }

    private bool ModelMode => ModelModeRadio?.IsChecked == true;

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_all == null) return; // fires during InitializeComponent
        ApplyMode();
    }

    private void ApplyMode()
    {
        foreach (var row in _all) row.SetMode(ModelMode);
        UpdateCount();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_all != null) RefreshVisible();
    }

    private void RefreshVisible()
    {
        string f = (FilterBox?.Text ?? "").Trim();
        _visible.Clear();
        foreach (var row in _all)
        {
            if (f.Length == 0
                || row.Sheet.Contains(f, StringComparison.OrdinalIgnoreCase)
                || row.View.Contains(f, StringComparison.OrdinalIgnoreCase)
                || row.Kind.Contains(f, StringComparison.OrdinalIgnoreCase))
                _visible.Add(row);
        }
    }

    private void TickMatching_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visible)
            row.IsSelected = row.IsEnabled && row.Candidate.Matches;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visible) if (row.IsEnabled) row.IsSelected = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visible) row.IsSelected = false;
    }

    private void UpdateCount()
    {
        if (CountText == null) return;
        CountText.Text = $"{_all.Count(r => r.IsSelected)} of {_all.Count} viewports ticked";
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var picked = _all.Where(r => r.IsSelected && r.IsEnabled).Select(r => r.Candidate.ViewportId).ToList();
        if (picked.Count == 0)
        {
            MessageBox.Show(this, "Tick at least one viewport to align.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SelectedIds  = picked;
        DialogResult = true;
    }
}

/// <summary>Row VM for AlignViewportsDialog.</summary>
public sealed class AlignViewportRow : INotifyPropertyChanged
{
    public ViewportAlignCandidate Candidate { get; }

    public string Sheet     => Candidate.SheetNumber;
    public string View      => Candidate.ViewName;
    public string Kind      => Candidate.ViewKind;
    public string ScaleText => Candidate.Scale > 0 ? $"1:{Candidate.Scale}" : "";

    private bool _modelMode = true;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; Changed(); } }
    }

    public bool IsEnabled => !_modelMode || Candidate.ModelBlock == null;

    public string Note
    {
        get
        {
            var parts = new List<string>();
            if (_modelMode && Candidate.ModelBlock != null) parts.Add("Can't align by model position: " + Candidate.ModelBlock);
            if (Candidate.SameSheet) parts.Add("On the reference's own sheet");
            parts.Add(Candidate.SheetName);
            return string.Join(" · ", parts);
        }
    }

    public System.Windows.Visibility NoteVisibility =>
        (_modelMode && Candidate.ModelBlock != null) || Candidate.SameSheet
            ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public AlignViewportRow(ViewportAlignCandidate candidate) => Candidate = candidate;

    public void SetMode(bool modelMode)
    {
        _modelMode = modelMode;
        if (!IsEnabled) IsSelected = false;
        Changed(nameof(IsEnabled));
        Changed(nameof(Note));
        Changed(nameof(NoteVisibility));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
