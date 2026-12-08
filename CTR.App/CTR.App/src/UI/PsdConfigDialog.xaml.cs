// =============================================================================
// CTR.App — PSD Names editor
// =============================================================================
// Small modal for editing the per-profile psd_config.json. Doors + Windows
// get psd_name / size / width / height fields; Fixtures (MV blocks) get
// psd_name + the key field (the PSD property whose value keys fixture_map.json,
// default MVBlockStyles_CM:Name). Closes with Result = the new PsdConfig on
// Save, or null on Cancel.
// =============================================================================

using System.Windows;
using CTR.App.Cad2Revit;

namespace CTR.App.UI;

public partial class PsdConfigDialog : Window
{
    /// <summary>Populated with the saved config when the user clicks Save.</summary>
    public PsdConfig? Result { get; private set; }

    private readonly string _mapDir;

    public PsdConfigDialog(string mapDir, PsdConfig current, string? profileLabel = null)
    {
        InitializeComponent();
        _mapDir = mapDir;

        if (!string.IsNullOrWhiteSpace(profileLabel))
            Title = $"CT | Revit — PSD Names  —  Profile: {profileLabel}";

        Fill(current);
    }

    private void Fill(PsdConfig cfg)
    {
        DoorsPsd.Text           = cfg.Doors.PsdName     ?? string.Empty;
        DoorsSizeField.Text     = cfg.Doors.SizeField   ?? "WidthHeight";
        DoorsWidthField.Text    = cfg.Doors.WidthField  ?? string.Empty;
        DoorsHeightField.Text   = cfg.Doors.HeightField ?? string.Empty;
        WindowsPsd.Text         = cfg.Windows.PsdName     ?? string.Empty;
        WindowsSizeField.Text   = cfg.Windows.SizeField   ?? "WidthHeight";
        WindowsWidthField.Text  = cfg.Windows.WidthField  ?? string.Empty;
        WindowsHeightField.Text = cfg.Windows.HeightField ?? string.Empty;
        FixturesPsd.Text        = cfg.Fixtures.PsdName    ?? string.Empty;
        FixturesKeyField.Text   = string.IsNullOrWhiteSpace(cfg.Fixtures.StyleField)
            ? "Name" : cfg.Fixtures.StyleField;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        Fill(PsdConfig.Defaults());
        StatusLabel.Text = "Reset to defaults (not yet saved).";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string doorsPsd      = (DoorsPsd.Text          ?? string.Empty).Trim();
        string doorsSizeFld  = (DoorsSizeField.Text    ?? string.Empty).Trim();
        string doorsWFld     = (DoorsWidthField.Text   ?? string.Empty).Trim();
        string doorsHFld     = (DoorsHeightField.Text  ?? string.Empty).Trim();
        string windowsPsd    = (WindowsPsd.Text        ?? string.Empty).Trim();
        string winSizeFld    = (WindowsSizeField.Text  ?? string.Empty).Trim();
        string winWFld       = (WindowsWidthField.Text ?? string.Empty).Trim();
        string winHFld       = (WindowsHeightField.Text?? string.Empty).Trim();
        string fixturesPsd   = (FixturesPsd.Text       ?? string.Empty).Trim();
        string fixturesKey   = (FixturesKeyField.Text  ?? string.Empty).Trim();

        if (doorsPsd.Length == 0 || windowsPsd.Length == 0 || fixturesPsd.Length == 0)
        {
            StatusLabel.Text = "PSD Name is required for Doors, Windows and Fixtures.";
            return;
        }

        // Width + Height must be set as a pair: one without the other is a
        // user error — the importer would silently skip every opening.
        if ((doorsWFld.Length > 0) ^ (doorsHFld.Length > 0))
        {
            StatusLabel.Text = "Doors: set BOTH Width Field and Height Field, or leave both blank.";
            return;
        }
        if ((winWFld.Length > 0) ^ (winHFld.Length > 0))
        {
            StatusLabel.Text = "Windows: set BOTH Width Field and Height Field, or leave both blank.";
            return;
        }

        // Style is always pulled from the opening's top-level styleName —
        // PsdSpec.StyleField is retained for back-compat with old JSON files
        // but never read at runtime. Defaults to "Style" so saved JSON
        // remains valid against the legacy schema readers.
        var cfg = new PsdConfig
        {
            Doors   = new PsdSpec(doorsPsd,
                                  "Style",
                                  doorsSizeFld.Length > 0 ? doorsSizeFld : "WidthHeight",
                                  doorsWFld, doorsHFld),
            Windows = new PsdSpec(windowsPsd,
                                  "Style",
                                  winSizeFld.Length > 0 ? winSizeFld : "WidthHeight",
                                  winWFld, winHFld),
            // Fixtures: the map key is the PSD's StyleField value (default Name);
            // size/width/height don't apply to MV blocks.
            Fixtures = new PsdSpec(fixturesPsd,
                                   styleField: fixturesKey.Length > 0 ? fixturesKey : "Name"),
        };

        try
        {
            PsdConfigFile.Save(_mapDir, cfg);
        }
        catch (System.Exception ex)
        {
            MessageBox.Show(this,
                "Failed to save psd_config.json:\n\n" + ex.Message,
                "Save error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        Result = cfg;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
