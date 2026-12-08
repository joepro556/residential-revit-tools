// =============================================================================
// CTR.App — Drawing Package: Option Section Sub-Dialog
// =============================================================================
// Small modal launched from the wizard's Option Views step. Collects the
// parameters for one section view of an option (direction, name, margins);
// the wizard's code-behind runs the actual SectionViewFactory transaction so
// this dialog stays Revit-free.
// =============================================================================

using System.Windows;
using CTR.App.DrawingPackage;

namespace CTR.App.UI;

public partial class OptionSectionDialog : Window
{
    public OptionSectionDialog(string optionDisplay, string defaultViewName)
    {
        InitializeComponent();
        OptionNameText.Text = optionDisplay;
        ViewNameBox.Text    = defaultViewName;
    }

    public SectionDirection Direction =>
        DirSouth.IsChecked == true ? SectionDirection.LookingSouth
        : DirEast.IsChecked == true ? SectionDirection.LookingEast
        : DirWest.IsChecked == true ? SectionDirection.LookingWest
        : SectionDirection.LookingNorth;

    public string ViewName => ViewNameBox.Text.Trim();

    public double SideMarginFeet =>
        double.TryParse(MarginBox.Text, out double v) && v >= 0 && v <= 100 ? v : 2.0;

    public double DepthPaddingFeet =>
        double.TryParse(DepthBox.Text, out double v) && v >= 0 && v <= 100 ? v : 1.0;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ViewNameBox.Text))
        {
            MessageBox.Show(this, "Enter a name for the section view.",
                "Generate Option Section", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}
