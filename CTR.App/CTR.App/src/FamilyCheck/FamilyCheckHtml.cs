// =============================================================================
// CTR.App — Family Check: HTML report
// =============================================================================
// One self-contained page per run: a summary table (one row per family, pass
// / fail with counts) and, per family, the findings grouped by section. Used
// by "Save report…" in the dialog and written automatically beside a folder
// batch. Pure string building; no Revit types.
// =============================================================================

using System.Net;
using System.Text;

namespace CTR.App.FamilyCheck;

public static class FamilyCheckHtml
{
    public static string Build(string standardName, IReadOnlyList<CheckReport> reports, bool includeInfo = true)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Family Check</title>");
        sb.Append("<style>");
        sb.Append("body{font-family:'Segoe UI',Arial,sans-serif;font-size:13px;color:#222;margin:24px;}");
        sb.Append("h1{font-size:20px;margin:0 0 4px 0;} h2{font-size:16px;margin:28px 0 6px 0;border-bottom:1px solid #ddd;padding-bottom:4px;}");
        sb.Append(".meta{color:#666;margin-bottom:16px;}");
        sb.Append("table{border-collapse:collapse;width:100%;} th,td{text-align:left;padding:4px 8px;border-bottom:1px solid #eee;vertical-align:top;}");
        sb.Append("th{background:#f3f6f8;font-weight:600;}");
        sb.Append(".pass{color:#2E7D32;font-weight:600;} .fail{color:#C62828;font-weight:600;}");
        sb.Append(".sev-Error{color:#C62828;font-weight:600;} .sev-Warning{color:#B05A00;font-weight:600;} .sev-Info{color:#0097BC;}");
        sb.Append(".sec{color:#666;white-space:nowrap;} .item{white-space:nowrap;}");
        sb.Append("</style></head><body>");

        sb.Append("<h1>Family Check</h1>");
        sb.Append($"<div class=\"meta\">Standard: <b>{H(standardName)}</b> &middot; {reports.Count} famil{(reports.Count == 1 ? "y" : "ies")} &middot; {H(DateTime.Now.ToString("yyyy-MM-dd HH:mm"))}</div>");

        sb.Append("<table><tr><th>Family</th><th>Result</th><th>Errors</th><th>Warnings</th><th>Info</th><th>File</th></tr>");
        foreach (var r in reports)
        {
            sb.Append("<tr>");
            sb.Append($"<td><a href=\"#{Anchor(r)}\">{H(r.FamilyName)}</a></td>");
            sb.Append(r.Passed ? "<td class=\"pass\">Pass</td>" : "<td class=\"fail\">Fail</td>");
            sb.Append($"<td>{r.Errors}</td><td>{r.Warnings}</td><td>{r.Infos}</td>");
            sb.Append($"<td>{H(r.FilePath)}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</table>");

        foreach (var r in reports)
        {
            sb.Append($"<h2 id=\"{Anchor(r)}\">{H(r.FamilyName)} &mdash; <span class=\"{(r.Passed ? "pass" : "fail")}\">{(r.Passed ? "Pass" : "Fail")}</span> <span class=\"meta\">({H(r.Summary)})</span></h2>");
            var rows = includeInfo ? r.Findings : r.Findings.Where(f => f.Severity != FindingSeverity.Info).ToList();
            if (rows.Count == 0)
            {
                sb.Append("<p class=\"meta\">No findings.</p>");
                continue;
            }
            sb.Append("<table><tr><th>Severity</th><th>Section</th><th>Item</th><th>Finding</th></tr>");
            foreach (var f in rows)
            {
                sb.Append("<tr>");
                sb.Append($"<td class=\"sev-{f.SeverityText}\">{H(f.SeverityText)}</td>");
                sb.Append($"<td class=\"sec\">{H(f.Section)}</td>");
                sb.Append($"<td class=\"item\">{H(f.Item)}</td>");
                sb.Append($"<td>{H(f.Message)}</td>");
                sb.Append("</tr>");
            }
            sb.Append("</table>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    private static string Anchor(CheckReport r)
    {
        var sb = new StringBuilder("f-");
        foreach (char c in r.FamilyName + "-" + r.FilePath)
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        return sb.ToString();
    }
}
