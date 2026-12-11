using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscImageStudio.Automation;

public sealed record AutomationContentBlock(
    string Type,
    string? Text = null,
    string? Data = null,
    string? MimeType = null)
{
    public static AutomationContentBlock FromText(string text) => new("text", Text: text);

    public static AutomationContentBlock FromImage(string base64Data, string mimeType = "image/png")
        => new("image", Data: base64Data, MimeType: mimeType);
}

public sealed record AutomationToolResult(
    bool IsError,
    object? StructuredData,
    IReadOnlyList<AutomationContentBlock> Content)
{
    public static AutomationToolResult Ok(object? data, string? summaryText = null, IEnumerable<AutomationContentBlock>? extraContent = null)
    {
        List<AutomationContentBlock> blocks = [];
        string jsonText = summaryText ?? JsonSerializer.Serialize(data, AutomationJson.Options);
        blocks.Add(AutomationContentBlock.FromText(jsonText));
        if (extraContent is not null)
        {
            blocks.AddRange(extraContent);
        }

        return new(false, data, blocks);
    }

    public static AutomationToolResult Fail(string message, string? errorCode = null, object? details = null)
    {
        var payload = new
        {
            error = message,
            code = errorCode ?? "tool_error",
            details,
        };
        return new(
            true,
            payload,
            [AutomationContentBlock.FromText(JsonSerializer.Serialize(payload, AutomationJson.Options))]);
    }
}

public sealed record AutomationToolDefinition(
    string Name,
    string Category,
    string Description,
    JsonObject InputSchema,
    Func<JsonObject, CancellationToken, Task<AutomationToolResult>> Handler);

public sealed record AutomationResourceDefinition(
    string Uri,
    string Name,
    string Description,
    string MimeType,
    Func<CancellationToken, Task<string>> Reader);

public sealed record AutomationPromptArgument(
    string Name,
    string Description,
    bool Required = false);

public sealed record AutomationPromptDefinition(
    string Name,
    string Description,
    IReadOnlyList<AutomationPromptArgument> Arguments,
    Func<JsonObject, string> Builder);

public sealed record AutomationJobSnapshot(
    string JobId,
    string Name,
    string Command,
    string Status,
    double? ProgressFraction,
    string? Stage,
    string? Message,
    string? OutputPath,
    string? Error,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc,
    IReadOnlyList<string> RecentLogs);

/// <summary>
/// Optional platform or GUI extension hook (e.g., Windows IMAPI2 burning and live WPF GUI control)
/// registered into <see cref="AutomationToolRegistry"/> when running inside the desktop application.
/// </summary>
public interface IAutomationBridge
{
    string ModeName { get; }

    IReadOnlyList<string> Capabilities { get; }

    void RegisterTools(AutomationToolRegistry registry);

    void RegisterResources(AutomationToolRegistry registry);
}

public static class AutomationJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static JsonObject Schema(
        Action<JsonObject>? configureProperties = null,
        params string[] required)
    {
        JsonObject properties = new();
        configureProperties?.Invoke(properties);
        JsonObject schema = new()
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
        if (required.Length > 0)
        {
            JsonArray req = new();
            foreach (string r in required)
            {
                req.Add(r);
            }

            schema["required"] = req;
        }

        return schema;
    }

    public static JsonObject Prop(string type, string description, string[]? enumValues = null, object? defaultValue = null)
    {
        JsonObject prop = new()
        {
            ["type"] = type,
            ["description"] = description,
        };
        if (enumValues is { Length: > 0 })
        {
            JsonArray arr = new();
            foreach (string v in enumValues)
            {
                arr.Add(v);
            }

            prop["enum"] = arr;
        }

        if (defaultValue is not null)
        {
            prop["default"] = JsonValue.Create(defaultValue);
        }

        return prop;
    }

    public static JsonObject ArrayProp(string itemType, string description)
    {
        return new JsonObject
        {
            ["type"] = "array",
            ["description"] = description,
            ["items"] = new JsonObject { ["type"] = itemType },
        };
    }

    public static string? GetString(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
        {
            return null;
        }

        return node is JsonValue val && val.TryGetValue(out string? s) ? s : node.ToJsonString();
    }

    public static string RequireString(JsonObject obj, string name)
    {
        string? value = GetString(obj, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Missing required parameter '{name}'.");
        }

        return value;
    }

    public static bool? GetBool(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue(out bool b))
            {
                return b;
            }

            if (val.TryGetValue(out string? s) && bool.TryParse(s, out bool parsed))
            {
                return parsed;
            }
        }

        throw new ArgumentException($"Parameter '{name}' must be a boolean.");
    }

    public static int? GetInt(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue(out int i))
            {
                return i;
            }

            if (val.TryGetValue(out long l))
            {
                return checked((int)l);
            }

            if (val.TryGetValue(out double d))
            {
                return checked((int)Math.Round(d));
            }

            if (val.TryGetValue(out string? s) && int.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
        }

        throw new ArgumentException($"Parameter '{name}' must be an integer.");
    }

    public static long? GetLong(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue(out long l))
            {
                return l;
            }

            if (val.TryGetValue(out int i))
            {
                return i;
            }

            if (val.TryGetValue(out double d))
            {
                return checked((long)Math.Round(d));
            }

            if (val.TryGetValue(out string? s) && long.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out long parsed))
            {
                return parsed;
            }
        }

        throw new ArgumentException($"Parameter '{name}' must be a 64-bit integer.");
    }

    public static double? GetDouble(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue(out double d))
            {
                return d;
            }

            if (val.TryGetValue(out long l))
            {
                return l;
            }

            if (val.TryGetValue(out string? s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
            {
                return parsed;
            }
        }

        throw new ArgumentException($"Parameter '{name}' must be a number.");
    }

    public static List<string>? GetStringList(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is not JsonArray arr)
        {
            throw new ArgumentException($"Parameter '{name}' must be an array of strings.");
        }

        List<string> list = new(arr.Count);
        foreach (JsonNode? item in arr)
        {
            if (item is JsonValue val && val.TryGetValue(out string? s))
            {
                list.Add(s);
            }
            else if (item is not null)
            {
                list.Add(item.ToJsonString());
            }
        }

        return list;
    }
}
