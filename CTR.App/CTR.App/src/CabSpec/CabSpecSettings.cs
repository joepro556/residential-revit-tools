// =============================================================================
// CTR.App — CabSpec settings (remembered per user)
// =============================================================================
// %APPDATA%\CTR\Revit\CabSpec.json — the masters folder, the output
// folder and the wizard's last choices, so a re-run after a refused size starts
// where the user left off. Missing / unreadable file → defaults.
// =============================================================================

using System.IO;
using System.Text.Json;
using CTR.App.DockablePanes;

namespace CTR.App.CabSpec;

public sealed class CabSpecSettings
{
    public string?       MastersFolder { get; set; }
    public string?       OutputFolder  { get; set; }
    public string?       TypeId        { get; set; }
    public string?       StyleId       { get; set; }
    public List<double>  Widths        { get; set; } = new();
    public double?       Height        { get; set; }
    public double?       Depth         { get; set; }
    public bool          DrawersEqual  { get; set; } = true;
    public double?       TopDrawerHeight { get; set; }
    public bool          Shelf         { get; set; } = true;
    public bool          DrawerBoxes   { get; set; } = true;
    public bool          TypeCatalog   { get; set; } = true;
    public CabSpecOutput Output        { get; set; } = CabSpecOutput.LoadableFamily;

    public static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "CabSpec.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static CabSpecSettings Load()
    {
        CabSpecSettings s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<CabSpecSettings>(File.ReadAllText(FilePath), Json) ?? new()
                : new();
        }
        catch { s = new(); }
        if (string.IsNullOrWhiteSpace(s.MastersFolder) || !Directory.Exists(s.MastersFolder))
            s.MastersFolder = DefaultMastersFolder() ?? s.MastersFolder;
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { /* not worth failing the command over */ }
    }

    /// <summary>&lt;library&gt;\_CabSpec when the configured Content Browser library has one.</summary>
    public static string? DefaultMastersFolder()
    {
        try
        {
            string? library = FamilyBrowserConfig.GetLibraryPath();
            if (string.IsNullOrEmpty(library)) return null;
            string dir = Path.Combine(library, "_CabSpec");
            return Directory.Exists(dir) ? dir : null;
        }
        catch { return null; }
    }
}
