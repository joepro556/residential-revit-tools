// =============================================================================
// CTR.App — Flex Duct Skins dialog
// =============================================================================
// Modal (shown inside FlexDuctSkinCommand.Execute): which flex ducts, the
// pleat shape, material, the plan plate and the DirectShape's category —
// remembered in FlexSkinSettings — or remove every skin. Pure WPF: every
// Revit call happens in the command (LengthText only reads the Document's
// units). Handlers never throw (an exception escaping a WPF handler inside
// Revit kills Revit).
// =============================================================================

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.FlexSkin;
using CTR.App.Trim;

namespace CTR.App.UI;

public partial class FlexDuctSkinDialog : Window
{
    private readonly Document _doc;
    private readonly IReadOnlyList<FlexSkinCategory> _categories;
    private readonly IReadOnlyList<FlexSkinMaterial> _materials;

    internal FlexSkinSettings Settings { get; }
    internal bool RemoveAllRequested { get; private set; }

    internal FlexDuctSkinDialog(Document doc, FlexSkinSettings settings, int selectedCount, int viewCount, int allCount,
                                IReadOnlyList<FlexSkinCategory> categories, IReadOnlyList<FlexSkinMaterial> materials,
                                int existingSkins)
    {
        _doc = doc;
        _categories = categories;
        _materials = materials;
        Settings = settings;
        InitializeComponent();

        SelectedRadio.Content   = $"Selected flex ducts ({selectedCount})";
        SelectedRadio.IsEnabled = selectedCount > 0;
        ViewRadio.Content       = $"Flex ducts in the active view ({viewCount})";
        ViewRadio.IsEnabled     = viewCount > 0;
        AllRadio.Content        = $"All flex ducts in the model ({allCount})";
        AllRadio.IsEnabled      = allCount > 0;
        if (selectedCount > 0) SelectedRadio.IsChecked = true;
        else if (settings.Scope == FlexSkinScope.All && allCount > 0) AllRadio.IsChecked = true;
        else if (viewCount > 0) ViewRadio.IsChecked = true;
        else AllRadio.IsChecked = true;

        PleatHeightBox.Text = LengthText.Format(doc, settings.PleatHeight);
        PitchBox.Text       = LengthText.Format(doc, settings.Pitch);
        CollarBox.Text      = LengthText.Format(doc, settings.Collar);
        AroundBox.Text      = settings.Around.ToString(CultureInfo.InvariantCulture);
        PerPitchBox.Text    = settings.PerPitch.ToString(CultureInfo.InvariantCulture);
        PlateCheck.IsChecked = settings.Plate;
        FlexPatternCheck.IsChecked = settings.FlexPatternUndefined;

        MaterialCombo.ItemsSource  = materials;
        MaterialCombo.SelectedItem =
            materials.FirstOrDefault(m => string.Equals(m.Name, settings.Material, StringComparison.OrdinalIgnoreCase))
            ?? materials.FirstOrDefault();

        CategoryCombo.ItemsSource  = categories;
        CategoryCombo.SelectedItem =
            categories.FirstOrDefault(c => c.Category.ToString() == settings.Category) ?? categories.FirstOrDefault();
        UpdateCategoryNote();
        UpdateWeightHint();

        RemoveButton.Content   = existingSkins > 0 ? $"Remove All Skins ({existingSkins})" : "Remove All Skins";
        RemoveButton.IsEnabled = existingSkins > 0;
    }

    // -------------------------------------------------------------------------
    // Handlers
    // -------------------------------------------------------------------------

    private void Category_Changed(object sender, SelectionChangedEventArgs e) => Safe(UpdateCategoryNote);

    private void Weight_Changed(object sender, TextChangedEventArgs e) => Safe(UpdateWeightHint);

    private void Create_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var errors = new List<string>();
        double height = Length(PleatHeightBox.Text, "Pleat height", errors, allowZero: false);
        double pitch  = Length(PitchBox.Text, "Pleat spacing", errors, allowZero: false);
        double collar = Length(CollarBox.Text, "Smooth collar at each end", errors, allowZero: true);
        int around    = Int(AroundBox.Text, "Facets around", 8, 64, errors);
        int perPitch  = Int(PerPitchBox.Text, "Facets per pleat", 3, 16, errors);
        var category  = CategoryCombo.SelectedItem as FlexSkinCategory;
        if (category == null) errors.Add("Pick a category.");
        if (SelectedRadio.IsChecked != true && ViewRadio.IsChecked != true && AllRadio.IsChecked != true)
            errors.Add("Pick which flex ducts to skin.");

        if (errors.Count > 0)
        {
            ErrorText.Text = string.Join("\n", errors);
            ErrorText.Visibility = System.Windows.Visibility.Visible;
            return;
        }

        Settings.Scope = SelectedRadio.IsChecked == true ? FlexSkinScope.Selected
                       : ViewRadio.IsChecked == true     ? FlexSkinScope.View
                       : FlexSkinScope.All;
        Settings.PleatHeight = height;
        Settings.Pitch       = pitch;
        Settings.Collar      = collar;
        Settings.Around      = around;
        Settings.PerPitch    = perPitch;
        Settings.Plate       = PlateCheck.IsChecked == true;
        Settings.FlexPatternUndefined = FlexPatternCheck.IsChecked == true;
        Settings.Category    = category!.Category.ToString();
        var material = MaterialCombo.SelectedItem as FlexSkinMaterial;
        Settings.Material    = material != null && material.Id != ElementId.InvalidElementId ? material.Name : null;

        DialogResult = true;
    });

    private void RemoveAll_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var answer = MessageBox.Show(this,
            "Delete every flex duct skin in this model?",
            "Flex Duct Skins", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        RemoveAllRequested = true;
        DialogResult = true;
    });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void UpdateCategoryNote()
    {
        if (CategoryNote == null) return;
        var cat = CategoryCombo.SelectedItem as FlexSkinCategory;
        CategoryNote.Text = cat == null
            ? ""
            : cat.TakesSubcategories
                ? $"{cat.Name} takes subcategories: the pleats go on \"{FlexSkinBuilder.PleatSubcategory}\" and the plate on "
                + $"\"{FlexSkinBuilder.PlateSubcategory}\" (Object Styles sets their look)."
                : $"{cat.Name} refuses new subcategories, so the pleats and the plate would share one style and could not be "
                + "hidden separately — pick another category.";
    }

    private void UpdateWeightHint()
    {
        if (WeightHint == null || AroundBox == null || PerPitchBox == null || PitchBox == null) return;
        if (!int.TryParse(AroundBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int around)
            || !int.TryParse(PerPitchBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int per)
            || !LengthText.TryParse(_doc, PitchBox.Text, out double pitch) || pitch <= 0)
        {
            WeightHint.Text = "";
            return;
        }
        double perFoot = around * per * 2 / pitch;      // rings per foot × facets × 2 triangles
        WeightHint.Text = $"About {perFoot:N0} triangles per foot of duct at these settings ({perFoot * 10:N0} for a 10 ft run).";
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

    private static int Int(string text, string label, int min, int max, List<string> errors)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < min || v > max)
        {
            errors.Add($"{label}: enter a whole number from {min} to {max}.");
            return min;
        }
        return v;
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
