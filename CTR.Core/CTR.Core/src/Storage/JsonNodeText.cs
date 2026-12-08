// =============================================================================
// CTR.Core — JsonNode → text without JsonSerializer
// =============================================================================
// Revit 2025 runs us on .NET 8, where System.Text.Json's reflection-based
// serializer is a process-wide feature switch. Revit itself leaves it on, but
// any co-loaded add-in (BHoM, pyRevit, …) can flip it off — and then EVERY
// call shaped like
//
//     node.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
//
// throws "JsonSerializerOptions instance must specify a TypeInfoResolver
// setting before being marked as read-only", because ToJsonString routes
// through JsonSerializer. First seen in the field 2026-08-18 (workset
// standards save).
//
// A JSON DOM doesn't need a serializer at all: Utf8JsonWriter walks the node
// tree directly. These extensions are the drop-in replacements — use them for
// ALL JsonNode-to-text conversion in this codebase.
//
// Non-finite numbers: JSON has no NaN/Infinity, and Utf8JsonWriter throws
// ArgumentException on them — which took down a whole Datasmith export
// (2026-09-16) over one degenerate Revit parameter value. The writer here walks
// the tree itself and emits such values as null instead of failing. Callers
// should still avoid producing them (they carry no information), but a stray
// one must never kill a save or export.
// =============================================================================

using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CTR.Core.Storage;

public static class JsonNodeText
{
    /// <summary>Pretty-printed JSON text (the WriteIndented=true replacement).
    /// Pass an encoder to override escaping (e.g. UnsafeRelaxedJsonEscaping).</summary>
    public static string ToIndentedJson(this JsonNode node, JavaScriptEncoder? encoder = null)
        => ToJson(node, indented: true, encoder);

    /// <summary>Single-line JSON text (the parameterless ToJsonString replacement).</summary>
    public static string ToCompactJson(this JsonNode node)
        => ToJson(node, indented: false, encoder: null);

    private static string ToJson(JsonNode node, bool indented, JavaScriptEncoder? encoder)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream,
                   new JsonWriterOptions { Indented = indented, Encoder = encoder }))
            WriteNode(writer, node);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Recursive tree walk equivalent to node.WriteTo(writer), except
    /// that a NaN / ±Infinity leaf becomes JSON null instead of throwing.</summary>
    private static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;

            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var kv in obj)
                {
                    writer.WritePropertyName(kv.Key);
                    WriteNode(writer, kv.Value);
                }
                writer.WriteEndObject();
                break;

            case JsonArray arr:
                writer.WriteStartArray();
                foreach (var item in arr)
                    WriteNode(writer, item);
                writer.WriteEndArray();
                break;

            case JsonValue val:
                if (IsNonFinite(val)) writer.WriteNullValue();
                else val.WriteTo(writer);
                break;

            default:
                node.WriteTo(writer);
                break;
        }
    }

    /// <summary>True for a double/float leaf holding NaN or ±Infinity. Parsed
    /// (JsonElement-backed) numbers are always finite; string/bool leaves fail
    /// TryGetValue and fall through as false.</summary>
    private static bool IsNonFinite(JsonValue val)
        => (val.TryGetValue<double>(out var d) && !double.IsFinite(d))
        || (val.TryGetValue<float>(out var f) && !float.IsFinite(f));
}
