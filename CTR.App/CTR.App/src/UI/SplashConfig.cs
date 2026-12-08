// =============================================================================
// CTR.App — Splash Screen Configuration
// =============================================================================
// Persists whether the startup splash shows, in a small JSON sidecar next to
// the host assembly. This is MACHINE-LOCAL (not stored in the project): the
// splash is shown at Revit startup before any document is open, so the
// preference can't live in the model-stored CtrSettings.
//
// File:  <assembly dir>\splash_config.json
// Shape: { "show_on_startup": true }
//
// Defaults to true (show) when the file is missing or unreadable, preserving
// the out-of-box behavior.
// =============================================================================

using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.UI;

public static class SplashConfig
{
    private const string ConfigFileName    = "splash_config.json";
    private const string ShowOnStartupKey  = "show_on_startup";

    /// <summary>Whether the startup splash should be shown. Defaults to true.</summary>
    public static bool GetShowOnStartup()
    {
        try
        {
            var path = ConfigPath();
            if (!File.Exists(path)) return true;

            var node = JsonNode.Parse(File.ReadAllText(path));
            return node?[ShowOnStartupKey]?.GetValue<bool>() ?? true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Persist the splash-on-startup preference.</summary>
    public static void SetShowOnStartup(bool show)
    {
        try
        {
            var node = new JsonObject { [ShowOnStartupKey] = show };
            File.WriteAllText(
                ConfigPath(),
                node.ToIndentedJson());
        }
        catch
        {
            // Best-effort — a failed write just means the splash keeps showing.
        }
    }

    private static string ConfigPath()
    {
        var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
               ?? Environment.CurrentDirectory;
        return Path.Combine(dir, ConfigFileName);
    }
}
