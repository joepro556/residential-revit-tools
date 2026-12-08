// =============================================================================
// CTR.App — Model Orientation Control (shared)
// =============================================================================
// An N/E/S/W compass with the live orientation-sprite preview, a Standard /
// Linear plan toggle, and a Reverse button (flips garage handing; disabled
// while Linear is selected). Used by BOTH the Settings dialog and the Generate
// Containers dialog so the two always present the same control and write the
// same values (ModelFrontFaces / ModelGarageSide / PlanStyle).
//
// Call Initialize(...) once after construction to seed the state, then read
// FrontFaces / GarageSide / PlanStyle.
// =============================================================================

using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace CTR.App.UI;

public partial class ModelOrientationControl : UserControl
{
    // -------------------------------------------------------------------------
    // Orientation sprite — 3 cols (base / reverse / linear) × 4 rows (N/E/S/W).
    // -------------------------------------------------------------------------
    private const int    SpriteWidth  = 1200;
    private const int    SpriteHeight = 1600;
    private const int    SpriteCols   = 3;
    private const int    SpriteRows   = 4;
    private const string SpriteFile   = "new_orientation_sprite.png";

    /// <summary>Compass direction → sprite row.</summary>
    private static readonly Dictionary<string, int> DirRow =
        new() { ["N"] = 0, ["E"] = 1, ["S"] = 2, ["W"] = 3 };

    private readonly BitmapImage? _spriteSource = LoadSprite();

    // -------------------------------------------------------------------------
    // State
    // -------------------------------------------------------------------------

    private bool   _loaded;                  // true once Initialize finished wiring
    private string _front     = "N";
    private string _planStyle = "standard";  // "standard" | "linear"
    private bool   _reversed;                // garage flip — true ⇒ garage "L"

    /// <summary>Cardinal direction the home's front faces: "N"/"E"/"S"/"W".</summary>
    public string FrontFaces => _front;

    /// <summary>Garage side: "R" normally, "L" when reversed.</summary>
    public string GarageSide => _reversed ? "L" : "R";

    /// <summary>Plan style: "standard" | "linear".</summary>
    public string PlanStyle  => _planStyle;

    public ModelOrientationControl()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Seed the control's state from persisted values and refresh the sprite.
    /// Call once after construction. Values are normalised; nulls fall back to
    /// the defaults (front "N", garage "R", plan "standard").
    /// </summary>
    public void Initialize(string? frontFaces, string? garageSide, string? planStyle)
    {
        // Guard the Checked handlers while we set the radios programmatically.
        _loaded    = false;
        _front     = NormaliseFront(frontFaces);
        _reversed  = garageSide == "L";
        _planStyle = planStyle == "linear" ? "linear" : "standard";

        FrontRadioFor(_front).IsChecked = true;
        (_planStyle == "linear" ? LinearPlan : StandardPlan).IsChecked = true;
        ReverseButton.IsEnabled = _planStyle == "standard";

        _loaded = true;
        UpdateSprite();
    }

    // -------------------------------------------------------------------------
    // Interaction
    // -------------------------------------------------------------------------

    private RadioButton FrontRadioFor(string code) => code switch
    {
        "E" => FrontE,
        "S" => FrontS,
        "W" => FrontW,
        _   => FrontN,
    };

    private void Front_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (sender is RadioButton { Tag: string code })
        {
            _front = code;
            UpdateSprite();
        }
    }

    private void Plan_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (sender is RadioButton { Tag: string style })
        {
            _planStyle = style;
            // Reverse only applies to a Standard plan (the sprite has no
            // linear-reversed cell).
            ReverseButton.IsEnabled = _planStyle == "standard";
            UpdateSprite();
        }
    }

    private void Reverse_Click(object sender, RoutedEventArgs e)
    {
        _reversed = !_reversed;
        UpdateSprite();
    }

    private void UpdateSprite()
    {
        if (_spriteSource == null) return;

        int row = DirRow.TryGetValue(_front, out int r) ? r : 0;
        int col = _planStyle == "linear" ? 2 : (_reversed ? 1 : 0);

        int colW = SpriteWidth  / SpriteCols;
        int rowH = SpriteHeight / SpriteRows;
        int x = col * colW;
        int y = row * rowH;
        int w = (col == SpriteCols - 1) ? SpriteWidth  - x : colW;
        int h = (row == SpriteRows - 1) ? SpriteHeight - y : rowH;

        try { SpriteImage.Source = new CroppedBitmap(_spriteSource, new Int32Rect(x, y, w, h)); }
        catch { /* bad source — leave previous content */ }
    }

    private static BitmapImage? LoadSprite()
    {
        try
        {
            string dir  = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
            string path = Path.Combine(dir, "Resources", "Sprites", SpriteFile);
            if (!File.Exists(path)) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption  = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(File.ReadAllBytes(path));
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private static string NormaliseFront(string? v)
        => v is "N" or "S" or "E" or "W" ? v : "N";
}
