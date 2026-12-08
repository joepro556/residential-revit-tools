// =============================================================================
// CTR.App — Wall Sweep dialog
// =============================================================================
// Modal (shown inside WallSweepCommand.Execute): base or crown, the wall
// sweep type (project types, then the office library's), the height above
// the wall's base or below its top, the side and the offset — remembered per
// mode in WallSweepSettings. Pure WPF apart from LengthText reading the
// Document's units. Handlers never throw (an exception escaping a WPF handler
// inside Revit kills Revit).
// =============================================================================

using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.Trim;

namespace CTR.App.UI;

public partial class WallSweepDialog : Window
{
    private readonly Document _doc;
    private readonly IReadOnlyList<WallSweepTypeItem> _types;
    private readonly double _crownDefault;
    private TrimMode _mode;
    private bool _loading = true;

    internal WallSweepSettings Settings { get; }
    internal WallSweepTypeItem? ChosenType { get; private set; }

    internal WallSweepDialog(Document doc, int wallCount, IReadOnlyList<WallSweepTypeItem> types,
                             WallSweepSettings settings, double crownDefault)
    {
        _doc = doc;
        _types = types;
        _crownDefault = crownDefault;
        Settings = settings;
        InitializeComponent();

        WallsText.Text = wallCount == 1 ? "1 wall selected." : $"{wallCount} walls selected.";
        TypeCombo.ItemsSource = types;

        _mode = settings.Mode;
        (settings.Mode == TrimMode.Crown ? CrownRadio : BaseRadio).IsChecked = true;
        ShowSettings(settings.For(_mode));
        _loading = false;
    }

    // -------------------------------------------------------------------------
    // Handlers
    // -------------------------------------------------------------------------

    private void Mode_Changed(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_loading || TypeCombo == null) return;
        var mode = CrownRadio.IsChecked == true ? TrimMode.Crown : TrimMode.Base;
        if (mode == _mode) return;
        Keep(Settings.For(_mode), quiet: true);   // switching back finds what was typed
        _mode = mode;
        ShowSettings(Settings.For(_mode));
    });

    private void Type_Changed(object sender, SelectionChangedEventArgs e) => Safe(() =>
    {
        var item = TypeCombo.SelectedItem as WallSweepTypeItem;
        TypeHint.Text = item == null ? "" : item.Detail;
    });

    private void Place_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var errors = Keep(Settings.For(_mode), quiet: false);
        if (TypeCombo.SelectedItem is not WallSweepTypeItem item) errors.Add("Pick a wall sweep type.");
        if (errors.Count > 0)
        {
            ErrorText.Text = string.Join("\n", errors);
            ErrorText.Visibility = System.Windows.Visibility.Visible;
            return;
        }
        Settings.Mode = _mode;
        ChosenType = (WallSweepTypeItem)TypeCombo.SelectedItem;
        DialogResult = true;
    });

    // -------------------------------------------------------------------------
    // Settings ↔ controls
    // -------------------------------------------------------------------------

    private void ShowSettings(WallSweepModeSettings m)
    {
        TypeCombo.SelectedItem =
            _types.FirstOrDefault(t => m.Type != null && string.Equals(t.Name, m.Type, StringComparison.OrdinalIgnoreCase))
            ?? _types.FirstOrDefault();
        double distance = m.Distance ?? (_mode == TrimMode.Crown ? _crownDefault : 0);
        DistanceBox.Text = LengthText.Format(_doc, distance);
        MeasureCombo.SelectedIndex = m.Measure == SweepMeasure.FromTop ? 1 : 0;
        SideCombo.SelectedIndex = (int)m.Side;
        OffsetBox.Text = LengthText.Format(_doc, m.Offset);
        FlipCheck.IsChecked = m.Flip;
        ErrorText.Visibility = System.Windows.Visibility.Collapsed;
    }

    /// <summary>Controls → <paramref name="m"/>; the problems found (none stored for a bad box unless quiet).</summary>
    private List<string> Keep(WallSweepModeSettings m, bool quiet)
    {
        var errors = new List<string>();
        if (TypeCombo.SelectedItem is WallSweepTypeItem item) m.Type = item.Name;
        if (LengthText.TryParse(_doc, DistanceBox.Text, out double d) && d >= 0) m.Distance = d;
        else if (!quiet) errors.Add("Height: enter a length of 0 or more (a bare number is inches).");
        m.Measure = MeasureCombo.SelectedIndex == 1 ? SweepMeasure.FromTop : SweepMeasure.FromBase;
        m.Side = (SweepSideChoice)Math.Max(0, SideCombo.SelectedIndex);
        if (LengthText.TryParse(_doc, OffsetBox.Text, out double o)) m.Offset = o;
        else if (!quiet) errors.Add("Offset from wall: enter a length (a bare number is inches).");
        m.Flip = FlipCheck.IsChecked == true;
        return errors;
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
