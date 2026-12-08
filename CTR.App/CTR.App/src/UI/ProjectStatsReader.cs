// =============================================================================
// CTR.App — Project Stats Reader
// =============================================================================
// Populates the Option Solver dialog's Solve Stats card from the active Revit
// document at dialog-open time. Each source is read inside its own try/catch
// so a missing parameter / schedule / element never breaks the dialog — the
// affected field just keeps its "—" placeholder.
//
// Sources today:
//   • Model Name        ← ProjectInformation.Name (built-in Project Name)
//   • Number            ← ProjectInformation.Number
//   • Bedrooms          ← "Room Schedule" grand-total of "Qty.Beds" column
//   • Baths (Half/Full) ← "Room Schedule" grand-totals of "Qty.Bath.Half"
//                          and "Qty.Bath.Full" columns, formatted "H / F"
//   • Total Sq. Footage ← "Area Schedule (Gross Building)" grand-total of
//                          its Area column (Revit's own unit formatting)
//
// Total Build Cost remains a placeholder pending the canonical data source.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.App.UI.ViewModels;

namespace CTR.App.UI;

internal static class ProjectStatsReader
{
    private const string RoomScheduleName = "Room Schedule";
    private const string BedsHeader       = "Qty.Beds";
    private const string FullBathsHeader  = "Qty.Bath.Full";
    private const string HalfBathsHeader  = "Qty.Bath.Half";
    private const string AreaScheduleName = "Area Schedule (Gross Building)";

    public static void Populate(SolverStats stats, Document doc)
    {
        TryReadProjectInfo(stats, doc);
        TryReadRoomScheduleTotals(stats, doc);
        TryReadAreaScheduleTotal(stats, doc);
        // Total Build Cost: TBD — leave as "—".
    }

    // -------------------------------------------------------------------------
    // Project Information (built-in Name + Number)
    // -------------------------------------------------------------------------

    private static void TryReadProjectInfo(SolverStats stats, Document doc)
    {
        try
        {
            var pi = doc.ProjectInformation;
            if (pi == null) return;

            if (!string.IsNullOrWhiteSpace(pi.Name))   stats.ModelName   = pi.Name;
            if (!string.IsNullOrWhiteSpace(pi.Number)) stats.ModelNumber = pi.Number;
        }
        catch
        {
            // Leave placeholders — the dialog continues to work.
        }
    }

    // -------------------------------------------------------------------------
    // Room schedule grand-totals → Bedrooms / Baths
    // -------------------------------------------------------------------------

    private static void TryReadRoomScheduleTotals(SolverStats stats, Document doc)
    {
        try
        {
            ViewSchedule? schedule = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSchedule))
                .Cast<ViewSchedule>()
                .FirstOrDefault(s => string.Equals(s.Name, RoomScheduleName, StringComparison.OrdinalIgnoreCase));
            if (schedule == null) return;

            TableSectionData? body = schedule.GetTableData()?.GetSectionData(SectionType.Body);
            if (body == null || body.NumberOfRows < 2 || body.NumberOfColumns == 0) return;

            // Column indices come from the first body row, which Revit uses for
            // column headers in a default ViewSchedule layout.
            int bedsCol = -1, fullCol = -1, halfCol = -1;
            for (int c = 0; c < body.NumberOfColumns; c++)
            {
                string header = (body.GetCellText(0, c) ?? string.Empty).Trim();
                if      (string.Equals(header, BedsHeader,      StringComparison.OrdinalIgnoreCase)) bedsCol = c;
                else if (string.Equals(header, FullBathsHeader, StringComparison.OrdinalIgnoreCase)) fullCol = c;
                else if (string.Equals(header, HalfBathsHeader, StringComparison.OrdinalIgnoreCase)) halfCol = c;
            }

            // Grand totals sit on the last row when "Show grand totals" is on.
            int totalsRow = body.NumberOfRows - 1;

            if (bedsCol >= 0 &&
                int.TryParse((body.GetCellText(totalsRow, bedsCol) ?? string.Empty).Trim(),
                             out int beds))
            {
                stats.Bedrooms = beds.ToString();
            }

            if (halfCol >= 0 && fullCol >= 0 &&
                int.TryParse((body.GetCellText(totalsRow, halfCol) ?? string.Empty).Trim(),
                             out int half) &&
                int.TryParse((body.GetCellText(totalsRow, fullCol) ?? string.Empty).Trim(),
                             out int full))
            {
                stats.Baths = $"{half} / {full}";
            }
        }
        catch
        {
            // Leave placeholders.
        }
    }

    // -------------------------------------------------------------------------
    // Area schedule grand-total → Total Sq. Footage
    // -------------------------------------------------------------------------

    private static void TryReadAreaScheduleTotal(SolverStats stats, Document doc)
    {
        try
        {
            ViewSchedule? schedule = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSchedule))
                .Cast<ViewSchedule>()
                .FirstOrDefault(s => string.Equals(s.Name, AreaScheduleName, StringComparison.OrdinalIgnoreCase));
            if (schedule == null) return;

            TableSectionData? body = schedule.GetTableData()?.GetSectionData(SectionType.Body);
            if (body == null || body.NumberOfRows < 2 || body.NumberOfColumns == 0) return;

            // Find the area column. The schedule has only one numeric column;
            // match its header by "Area" (case-insensitive) to be robust to
            // whatever exact header text the user has set.
            int areaCol = -1;
            for (int c = 0; c < body.NumberOfColumns; c++)
            {
                string header = (body.GetCellText(0, c) ?? string.Empty).Trim();
                if (header.IndexOf("Area", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    areaCol = c;
                    break;
                }
            }
            if (areaCol < 0) return;

            // Grand total sits on the last row. Revit already formats schedule
            // cells with the project's area units (e.g. "2,350 SF") so we can
            // surface the cell text directly.
            int totalsRow = body.NumberOfRows - 1;
            string total = (body.GetCellText(totalsRow, areaCol) ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(total))
            {
                stats.TotalSqFootage = total;
            }
        }
        catch
        {
            // Leave placeholder.
        }
    }
}
