using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;
using Dart.UI.Contracts;

namespace Dart.UI.Avalonia;

/// <summary>
/// Boundary decoder translating A2UI v1.0 JSON message arrays into immutable A2UiSurfaceView records.
/// </summary>
public static class A2UiJsonDecoder
{
    public const string ExpectedCatalogId = "urn:canonflow:a2ui:dart-sonde:1";

    public static A2UiDecodeOutcome Decode(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new A2UiDecodeOutcome.Invalid("A2UI JSON stream cannot be empty.");
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new A2UiDecodeOutcome.Invalid("A2UI v1.0 stream must be a JSON array of messages.");
            }

            var surfaceId = string.Empty;
            var catalogId = string.Empty;
            var rootId = string.Empty;
            var dataModel = new Dictionary<string, string>(StringComparer.Ordinal);
            var hasComponents = false;
            JsonElement rawComponents = default;

            foreach (var message in doc.RootElement.EnumerateArray())
            {
                if (message.TryGetProperty("createSurface", out var createEl))
                {
                    surfaceId = ReadString(createEl, "surfaceId");
                    catalogId = ReadString(createEl, "catalogId");
                    rootId = ReadString(createEl, "rootId");
                }
                else if (message.TryGetProperty("updateComponents", out var updateCompEl)
                    && updateCompEl.TryGetProperty("components", out var compsArr)
                    && compsArr.ValueKind == JsonValueKind.Array)
                {
                    hasComponents = true;
                    rawComponents = compsArr.Clone();
                }
                else if (message.TryGetProperty("updateDataModel", out var dataEl)
                    && dataEl.TryGetProperty("value", out var valObj)
                    && valObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in valObj.EnumerateObject())
                    {
                        dataModel[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? string.Empty
                            : prop.Value.GetRawText();
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(surfaceId) || string.IsNullOrWhiteSpace(rootId))
            {
                return new A2UiDecodeOutcome.Invalid("Missing createSurface surfaceId or rootId.");
            }

            if (!string.Equals(catalogId, ExpectedCatalogId, StringComparison.Ordinal))
            {
                return new A2UiDecodeOutcome.Invalid($"Unsupported A2UI catalogId '{catalogId}'.");
            }

            if (!hasComponents)
            {
                return new A2UiDecodeOutcome.Invalid("Missing updateComponents array.");
            }

            var componentsArray = rawComponents;

            var nodes = ImmutableArray.CreateBuilder<A2UiComponentNode>();
            var primaryCount = 0;

            foreach (var comp in componentsArray.EnumerateArray())
            {
                var id = ReadString(comp, "id");
                var kind = ReadString(comp, "component");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(kind))
                {
                    return new A2UiDecodeOutcome.Invalid("A2UI component requires non-empty id and component type.");
                }

                switch (kind)
                {
                    case "Card":
                        nodes.Add(new A2UiComponentNode.Card(id, ReadString(comp, "child")));
                        break;

                    case "Column":
                        nodes.Add(new A2UiComponentNode.Column(id, ReadStringArray(comp, "children")));
                        break;

                    case "Row":
                        nodes.Add(new A2UiComponentNode.Row(id, ReadStringArray(comp, "children")));
                        break;

                    case "Text":
                        nodes.Add(new A2UiComponentNode.Text(id, ResolveBoundText(comp, "text", dataModel)));
                        break;

                    case "StatusPill":
                        nodes.Add(new A2UiComponentNode.StatusPill(id, ResolveBoundText(comp, "text", dataModel)));
                        break;

                    case "CodeBlock":
                        nodes.Add(new A2UiComponentNode.CodeBlock(id, ResolveBoundText(comp, "text", dataModel)));
                        break;

                    case "Button":
                        primaryCount++;
                        if (primaryCount > 1)
                        {
                            return new A2UiDecodeOutcome.Invalid("Cognitive budget violation: more than 1 primary Button.");
                        }

                        var accessible = ReadString(comp, "accessibleLabel");
                        if (string.IsNullOrWhiteSpace(accessible))
                        {
                            return new A2UiDecodeOutcome.Invalid($"Button '{id}' is missing required accessibleLabel.");
                        }

                        var label = ResolveBoundText(comp, "label", dataModel);
                        nodes.Add(new A2UiComponentNode.PrimaryButton(id, label, accessible, ReadString(comp, "actionId"), 48));
                        break;

                    default:
                        return new A2UiDecodeOutcome.Invalid($"Unadmitted A2UI component '{kind}'.");
                }
            }

            foreach (var node in nodes)
            {
                if (node is A2UiComponentNode.PrimaryButton button && (surfaceId, button.ActionId) is not
                    (("dart-tx-receipt", "verify_linked_sonde") or
                     ("dart-sonde-cockpit", "seal_sonde_bundle" or "send_context_to_agent") or
                     ("dart-agent-merge", "accept_agent_proposal")))
                {
                    return new A2UiDecodeOutcome.Invalid("Missing or unsupported action for this surface.");
                }
            }

            return new A2UiDecodeOutcome.Valid(
                new A2UiSurfaceView(surfaceId, catalogId, rootId, nodes.ToImmutable()));
        }
        catch (JsonException ex)
        {
            return new A2UiDecodeOutcome.Invalid($"Malformed A2UI JSON: {ex.Message}");
        }
    }

    private static string ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;

    private static ImmutableArray<string> ReadStringArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return ImmutableArray<string>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is string val)
            {
                builder.Add(val);
            }
        }

        return builder.ToImmutable();
    }

    private static string ResolveBoundText(
        JsonElement obj,
        string propertyName,
        Dictionary<string, string> dataModel)
    {
        if (!obj.TryGetProperty(propertyName, out var propEl))
        {
            return string.Empty;
        }

        if (propEl.ValueKind == JsonValueKind.String)
        {
            return propEl.GetString() ?? string.Empty;
        }

        if (propEl.ValueKind == JsonValueKind.Object
            && propEl.TryGetProperty("@path", out var pathEl)
            && pathEl.ValueKind == JsonValueKind.String)
        {
            var rawPath = pathEl.GetString() ?? string.Empty;
            var key = rawPath.TrimStart('/');
            return dataModel.TryGetValue(key, out var resolved) ? resolved : string.Empty;
        }

        return string.Empty;
    }
}
