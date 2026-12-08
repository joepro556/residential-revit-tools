// =============================================================================
// CTR.Core — Settings Service Implementation
// =============================================================================
// Reads model settings via ILogicGraphStorage and overlays values from a
// machine-local JSON file (path stored in a sidecar next to the host
// assembly, so it survives across model loads).
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Settings;

public sealed class SettingsService : ISettingsService
{
    private const string SidecarFilename = "ctr_local_settings.json";
    private const string OverridePathKey = "override_path";

    private readonly ILogicGraphStorage _storage;
    private readonly string _sidecarPath;

    public SettingsService(ILogicGraphStorage storage, string? sidecarFolder = null)
    {
        _storage = storage;
        _sidecarPath = Path.Combine(
            sidecarFolder ?? Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!,
            SidecarFilename);
    }

    // -------------------------------------------------------------------------
    // Resolve
    // -------------------------------------------------------------------------

    public CtrSettings Resolve(Document doc)
    {
        var settings = _storage.GetSettings(doc);

        var overrides = LoadOverrides();
        if (overrides.Count == 0)
            return settings;

        if (overrides.TryGetValue("PreserveElementIDsInGroups", out var v0) && v0 is bool b0)
            settings.PreserveElementIDsInGroups = b0;
        if (overrides.TryGetValue("AddGridlinesToContainers", out var v1) && v1 is bool b1)
            settings.AddGridlinesToContainers = b1;
        if (overrides.TryGetValue("MasterSetTitleBlock", out var v2) && v2 is string s2)
            settings.MasterSetTitleBlock = s2;
        if (overrides.TryGetValue("GenerateViewForNewLevels", out var v3) && v3 is bool b3)
            settings.GenerateViewForNewLevels = b3;

        return settings;
    }

    public IReadOnlySet<string> GetOverriddenKeys()
    {
        var keys = new HashSet<string>();
        var overrides = LoadOverrides();
        foreach (var k in KnownKeys)
        {
            if (overrides.ContainsKey(k))
                keys.Add(k);
        }
        return keys;
    }

    // -------------------------------------------------------------------------
    // Sidecar path management
    // -------------------------------------------------------------------------

    public string? GetOverridePath()
    {
        if (!File.Exists(_sidecarPath))
            return null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(_sidecarPath));
            string? path = node?[OverridePathKey]?.GetValue<string>();
            return !string.IsNullOrEmpty(path) && File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    public void SetOverridePath(string? path)
    {
        var node = new JsonObject { [OverridePathKey] = path ?? string.Empty };
        File.WriteAllText(_sidecarPath, node.ToIndentedJson());
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private Dictionary<string, object?> LoadOverrides()
    {
        var path = GetOverridePath();
        if (path == null)
            return new Dictionary<string, object?>();

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var result = new Dictionary<string, object?>();
            if (node == null) return result;

            foreach (var (key, value) in node)
            {
                if (value is JsonValue jv)
                {
                    if (jv.TryGetValue<bool>(out var b))   result[key] = b;
                    else if (jv.TryGetValue<int>(out var i))    result[key] = i;
                    else if (jv.TryGetValue<double>(out var d)) result[key] = d;
                    else if (jv.TryGetValue<string>(out var s)) result[key] = s;
                }
            }
            return result;
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }

    private static readonly string[] KnownKeys =
    {
        "PreserveElementIDsInGroups",
        "AddGridlinesToContainers",
        "MasterSetTitleBlock",
        "GenerateViewForNewLevels"
    };
}
