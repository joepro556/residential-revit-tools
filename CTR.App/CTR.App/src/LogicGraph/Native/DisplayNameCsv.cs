// =============================================================================
// CTR.App — Native Logic Graph — display names from a CSV (format v3)
// =============================================================================
// Reads the option/choice export the Alder graph was built from (a Chorus
// "options and choices" CSV): one row per choice, a "Condition" column holding
// the selection key "OPTION-CODE:value-name" (exactly the Logic Graph's
// Code:ValueName) and a "Choice" column holding the buyer-facing name. Only
// those two columns are read; the header match ignores case and surrounding
// spaces, so the column order does not matter.
//
// RFC 4180: comma-separated, a field may be quoted ("…"), a quoted field may
// hold commas, CR/LF line breaks and doubled quotes (""). Rows end at CRLF or
// LF. Pure parsing — GraphEditSession.ImportDisplayNames applies the rows.
// =============================================================================

using System.Text;

namespace CTR.App.LogicGraph.Native;

internal static class DisplayNameCsv
{
    public const string ConditionColumn = "Condition";
    public const string ChoiceColumn = "Choice";

    /// <summary>The file's text: a byte-order mark wins (UTF-8 / UTF-16);
    /// otherwise strict UTF-8, and when the bytes are not valid UTF-8 the
    /// Windows-1252 code page Excel's "CSV (Comma delimited)" save uses (so a
    /// curly apostrophe or an en dash survives instead of turning into "�").
    /// <paramref name="note"/> names the fallback when it was used.</summary>
    public static string Decode(byte[] bytes, out string? note)
    {
        note = null;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            note = "read as Windows-1252 (ANSI), not UTF-8";
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(1252).GetString(bytes);
            }
            catch
            {
                return Encoding.Latin1.GetString(bytes);
            }
        }
    }

    /// <summary>The (Condition, Choice) pair of every data row, in file order
    /// (rows with an empty Condition included — the importer skips them).
    /// <paramref name="error"/> is set, and the list empty, when the text has no
    /// header row or the header lacks either column.</summary>
    public static List<(string Condition, string Choice)> Read(string text, out string? error)
    {
        error = null;
        var result = new List<(string, string)>();
        var records = Parse(text);
        if (records.Count == 0)
        {
            error = "The file is empty.";
            return result;
        }

        var header = records[0];
        int condition = ColumnIndex(header, ConditionColumn);
        int choice = ColumnIndex(header, ChoiceColumn);
        if (condition < 0 || choice < 0)
        {
            var missing = new List<string>();
            if (condition < 0) missing.Add($"\"{ConditionColumn}\"");
            if (choice < 0) missing.Add($"\"{ChoiceColumn}\"");
            error = $"The header row has no {string.Join(" or ", missing)} column (expected {ConditionColumn} = OPTION:value and {ChoiceColumn} = display name).";
            return result;
        }

        for (int r = 1; r < records.Count; r++)
        {
            var row = records[r];
            if (row.Count == 1 && row[0].Length == 0) continue;     // blank line
            string c = condition < row.Count ? row[condition] : string.Empty;
            string n = choice < row.Count ? row[choice] : string.Empty;
            result.Add((c, n));
        }
        return result;
    }

    private static int ColumnIndex(List<string> header, string name)
    {
        for (int i = 0; i < header.Count; i++)
            if (string.Equals(header[i].Trim().TrimStart('\uFEFF').Trim(), name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    /// <summary>RFC 4180 records → fields. A trailing line break does not make
    /// an extra (empty) record.</summary>
    internal static List<List<string>> Parse(string text)
    {
        var records = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, any = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(c);
                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    any = true;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    any = true;
                    break;
                case '\r':
                case '\n':
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(field.ToString());
                    field.Clear();
                    records.Add(row);
                    row = new List<string>();
                    any = false;
                    break;
                default:
                    field.Append(c);
                    any = true;
                    break;
            }
        }
        if (any || field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            records.Add(row);
        }
        return records;
    }
}
