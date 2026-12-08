// =============================================================================
// CTR.App — AlwaysAvailable Command Availability
// =============================================================================
// Wire this onto a ribbon ToggleButton / PushButton via ButtonData
// .AvailabilityClassName when the button should stay enabled even with no
// Revit document open. Used by the Content Browser dock toggles so the user
// can browse the library on the start screen — only the Insert / Load actions
// inside the pane actually need an active doc, and they show their own
// "open a project first" message when clicked without one.
// =============================================================================

using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.Commands;

public sealed class AlwaysAvailable : IExternalCommandAvailability
{
    public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories)
        => true;
}
