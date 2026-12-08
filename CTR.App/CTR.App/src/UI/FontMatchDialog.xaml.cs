// =============================================================================
// CTR.App — Font Match Dialog (code-behind)
// =============================================================================
// Inputs for the FontMatchCommand: target font name, optional RGB color, and
// whether to also round-trip every loaded annotation family.
//
// The font dropdown lists every installed system font via WPF's
// Fonts.SystemFontFamilies — no System.Drawing dependency needed.
//
// Color: the "Change font color" checkbox enables a Pick Color… button that
// opens the standard Windows color picker (System.Windows.Forms.ColorDialog).
// The dialog updates the swatch preview + RGB readout, and exposes R/G/B
// byte properties to the command.
// =============================================================================

using System.Windows;
using System.Windows.Media;

namespace CTR.App.UI;

public partial class FontMatchDialog : Window
{
    public string TargetFont    { get; private set; } = string.Empty;
    public bool   ChangeColor   { get; private set; }
    public byte   R             { get; private set; }
    public byte   G             { get; private set; }
    public byte   B             { get; private set; }
    public bool   ProcessFamilies { get; private set; }

    public FontMatchDialog()
    {
        InitializeComponent();
        PopulateFonts();
        UpdateColorUi();
    }

    private void PopulateFonts()
    {
        // Fonts.SystemFontFamilies is the WPF-native list of installed fonts
        // (replaces InstalledFontCollection from System.Drawing). FontFamily
        // .Source is the public face name we'd pass to Revit's TEXT_FONT.
        var names = Fonts.SystemFontFamilies
            .Select(f => f.Source ?? string.Empty)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var n in names)
            FontCombo.Items.Add(n);

        // Default to Arial when present — it's the Revit out-of-box default
        // and a safe fallback that exists on every Windows install.
        int defaultIdx = names.FindIndex(n => n.Equals("Arial", StringComparison.OrdinalIgnoreCase));
        FontCombo.SelectedIndex = defaultIdx >= 0 ? defaultIdx : 0;
    }

    // -------------------------------------------------------------------------
    // Color row
    // -------------------------------------------------------------------------

    private void ColorCheck_Toggle(object sender, RoutedEventArgs e)
    {
        // ColorRow may not exist yet during InitializeComponent (the checkbox
        // event fires from XAML attribute defaults before sibling elements
        // are created).
        if (ColorRow == null) return;
        ColorRow.IsEnabled = ColorCheck.IsChecked == true;
    }

    private void PickColor_Click(object sender, RoutedEventArgs e)
    {
        // The classic Windows color picker — same dialog Paint, Office, etc.
        // expose. FullOpen=true shows the "Define Custom Colors" panel by
        // default so the user can dial in an exact RGB without an extra click.
        using var dlg = new System.Windows.Forms.ColorDialog
        {
            Color    = System.Drawing.Color.FromArgb(R, G, B),
            FullOpen = true,
            AnyColor = true,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return;

        R = dlg.Color.R;
        G = dlg.Color.G;
        B = dlg.Color.B;
        UpdateColorUi();
    }

    private void UpdateColorUi()
    {
        if (ColorPreview == null || ColorReadout == null) return;
        ColorPreview.Background = new SolidColorBrush(Color.FromRgb(R, G, B));
        ColorReadout.Text       = $"RGB({R}, {G}, {B})";
    }

    // -------------------------------------------------------------------------
    // Submit
    // -------------------------------------------------------------------------

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string font = (FontCombo.Text ?? string.Empty).Trim();
        if (font.Length == 0)
        {
            MessageBox.Show(this, "Please pick or type a target font name.",
                "Font Match", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        TargetFont      = font;
        ChangeColor     = ColorCheck.IsChecked == true;
        ProcessFamilies = FamiliesCheck.IsChecked == true;

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
