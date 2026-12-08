// =============================================================================
// CTR.App — 3D Wiring dialog
// =============================================================================
// Modal (shown inside Wiring3DCommand.Execute): tick the circuits to draw,
// routing options and the conduit (type + trade size, from the project's
// conduit types — ConduitCatalog, read by the command) remembered in
// Wiring3DSettings, or remove every run drawn so far. Circuits that can't be
// routed (no panel / no wires / no homerun) are listed but greyed out with
// their reason. Pure WPF — every Revit call happens in the command (LengthText
// only reads the Document's units). Handlers never throw (an exception escaping
// a WPF handler inside Revit kills Revit).
// =============================================================================

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.Trim;
using CTR.App.Wiring;

namespace CTR.App.UI;

public partial class Wiring3DDialog : Window
{
    internal sealed class CircuitItem : INotifyPropertyChanged
    {
        private bool _selected;

        public CircuitItem(long id, string display, string toolTip, bool routable)
        {
            Id = id; Display = display; ToolTip = toolTip; IsRoutable = routable; _selected = routable;
        }

        public long   Id         { get; }
        public string Display    { get; }
        public string ToolTip    { get; }
        public bool   IsRoutable { get; }

        public bool IsSelected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly Document _doc;
    private readonly List<CircuitItem> _items;
    private readonly IReadOnlyList<ConduitTypeChoice> _types;
    private bool _ready;

    internal Wiring3DSettings Settings { get; }
    internal bool RemoveAllRequested { get; private set; }
    internal IReadOnlyList<long> SelectedCircuits =>
        _items.Where(i => i.IsRoutable && i.IsSelected).Select(i => i.Id).ToList();

    internal Wiring3DDialog(Document doc, List<CircuitItem> items, Wiring3DSettings settings,
                            IReadOnlyList<ConduitTypeChoice> types, int existingRuns)
    {
        _doc = doc;
        _items = items;
        _types = types;
        Settings = settings;
        InitializeComponent();

        FeedCombo.SelectedIndex = settings.UpperFloors switch
        {
            FeedMode.Above => 1,
            FeedMode.Below => 2,
            _              => 0,
        };
        RiseBox.Text     = LengthText.Format(doc, settings.InWallRise);
        PlenumBox.Text   = LengthText.Format(doc, settings.PlenumClearance);
        HomerunOffsetBox.Text = LengthText.Format(doc, settings.HomerunOffset);
        ReplaceCheck.IsChecked = settings.Replace;

        TypeCombo.ItemsSource = _types;
        TypeCombo.SelectedItem = ConduitCatalog.DefaultType(_types, settings.ConduitType) ?? _types.FirstOrDefault();
        _ready = true;
        FillSizes(settings.ConduitSize);

        RemoveButton.Content   = existingRuns > 0 ? $"Remove All 3D Wiring ({existingRuns})" : "Remove All 3D Wiring";
        RemoveButton.IsEnabled = existingRuns > 0;

        Items.ItemsSource = _items;
        UpdateCount();
    }

    // -------------------------------------------------------------------------
    // Handlers
    // -------------------------------------------------------------------------

    private void SelectAll_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        foreach (var i in _items.Where(i => i.IsRoutable)) i.IsSelected = true;
        UpdateCount();
    });

    private void SelectNone_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        foreach (var i in _items) i.IsSelected = false;
        UpdateCount();
    });

    private void Item_Changed(object sender, RoutedEventArgs e) => Safe(UpdateCount);

    private void Type_Changed(object sender, SelectionChangedEventArgs e) => Safe(() =>
    {
        if (!_ready) return;
        double keep = (SizeCombo.SelectedItem as ConduitSizeChoice)?.Nominal ?? Settings.ConduitSize;
        FillSizes(keep);
    });

    private void Create_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var errors = new List<string>();
        double rise   = Length(RiseBox.Text, "In-wall run above the box", errors, allowZero: true);
        double plenum = Length(PlenumBox.Text, "Run height above the ceiling", errors, allowZero: true);
        double offset = Length(HomerunOffsetBox.Text, "Homeruns, distance from walls", errors, allowZero: true);
        var type = TypeCombo.SelectedItem as ConduitTypeChoice;
        var size = SizeCombo.SelectedItem as ConduitSizeChoice;
        if (type == null)
            errors.Add("This project has no conduit types. Transfer them from an electrical template "
                     + "(Manage → Transfer Project Standards → Conduit Types).");
        else if (!type.HasBend)
            errors.Add($"\"{type.Name}\" has no bend set, so its pieces can't be joined — pick another type, "
                     + "or set its Bend in Type Properties.");
        if (SelectedCircuits.Count == 0) errors.Add("Tick at least one circuit.");

        if (errors.Count > 0)
        {
            ErrorText.Text = string.Join("\n", errors);
            ErrorText.Visibility = System.Windows.Visibility.Visible;
            return;
        }

        Settings.UpperFloors = FeedCombo.SelectedIndex switch
        {
            1 => FeedMode.Above,
            2 => FeedMode.Below,
            _ => FeedMode.Auto,
        };
        Settings.InWallRise      = rise;
        Settings.PlenumClearance = plenum;
        Settings.HomerunOffset   = offset;
        Settings.ConduitType     = type!.Name;
        if (size != null) Settings.ConduitSize = size.Nominal;
        Settings.Replace         = ReplaceCheck.IsChecked == true;

        DialogResult = true;
    });

    private void RemoveAll_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var answer = MessageBox.Show(this,
            "Delete every run 3D Wiring has drawn in this model — runs drawn from lines and kept runs included?",
            "3D Wiring", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        RemoveAllRequested = true;
        DialogResult = true;
    });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>The selected type's trade sizes, the one nearest <paramref name="nominal"/> selected.</summary>
    private void FillSizes(double nominal)
    {
        if (SizeCombo == null || ConduitNote == null) return;
        var type = TypeCombo.SelectedItem as ConduitTypeChoice;
        SizeCombo.ItemsSource = type?.Sizes;
        SizeCombo.SelectedItem = type != null ? ConduitCatalog.SizeFor(type, nominal) : null;
        SizeCombo.IsEnabled = type?.Sizes.Count > 0;

        ConduitNote.Text = type == null
            ? "This project has no conduit types — transfer them from an electrical template (Manage → Transfer Project Standards → Conduit Types)."
            : !type.HasBend
                ? "This type has no bend set: its pieces can't be joined. Pick another type, or set its Bend in Type Properties."
                : type.WithFittings
                    ? "Bends are fittings. A conduit type without fittings bends the conduit itself, and its run length includes the bends."
                    : "Each run is one bent conduit: the bends count in the run's length (Conduit Run schedule).";
    }

    private void UpdateCount()
    {
        if (CountText == null) return;
        int routable = _items.Count(i => i.IsRoutable);
        int ticked = _items.Count(i => i.IsRoutable && i.IsSelected);
        CountText.Text = routable == _items.Count
            ? $"{ticked} of {routable} circuit(s)"
            : $"{ticked} of {routable} circuit(s) — {_items.Count - routable} can't be routed yet";
    }

    private double Length(string text, string label, List<string> errors, bool allowZero)
    {
        if (!LengthText.TryParse(_doc, text, out double feet) || feet < 0 || (!allowZero && feet <= 0))
        {
            errors.Add($"{label}: enter a length (a bare number is inches).");
            return 0;
        }
        return feet;
    }

    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            try
            {
                ErrorText.Text = ex.Message;
                ErrorText.Visibility = System.Windows.Visibility.Visible;
            }
            catch { /* nothing more to do */ }
        }
    }
}
