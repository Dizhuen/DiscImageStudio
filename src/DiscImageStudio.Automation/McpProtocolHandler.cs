using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscImageStudio.Automation;

/// <summary>
/// Full Model Context Protocol (MCP) JSON-RPC 2.0 protocol handler supporting
/// protocol versions 2025-03-26 and 2024-11-05 (tools, resources, prompts, ping).
/// </summary>
public sealed class McpProtocolHandler
{
    public const string ServerName = "disc-image-studio";
    public const string ProtocolVersion = "2025-03-26";

    private readonly AutomationToolRegistry _registry;

    public McpProtocolHandler(AutomationToolRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public async Task<JsonNode?> HandleJsonRpcAsync(string rawJson, CancellationToken cancellationToken = default)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            return CreateError(null, -32700, $"Parse error: {ex.Message}");
        }

        if (parsed is JsonArray batch)
        {
            if (batch.Count == 0)
            {
                return CreateError(null, -32600, "Invalid Request: empty batch.");
            }

            JsonArray responses = new();
            foreach (JsonNode? item in batch)
            {
                if (item is JsonObject obj)
                {
                    JsonObject? response = await HandleSingleRequestAsync(obj, cancellationToken).ConfigureAwait(false);
                    if (response is not null)
                    {
                        responses.Add(response);
                    }
                }
                else
                {
                    responses.Add(CreateError(null, -32600, "Invalid Request element in batch."));
                }
            }

            return responses.Count == 0 ? null : responses;
        }

        if (parsed is JsonObject single)
        {
            return await HandleSingleRequestAsync(single, cancellationToken).ConfigureAwait(false);
        }

        return CreateError(null, -32600, "Invalid Request.");
    }

    private async Task<JsonObject?> HandleSingleRequestAsync(JsonObject request, CancellationToken cancellationToken)
    {
        JsonNode? id = request.TryGetPropertyValue("id", out JsonNode? idNode) ? idNode?.DeepClone() : null;
        bool isNotification = !request.ContainsKey("id");
        string? method = request.TryGetPropertyValue("method", out JsonNode? methodNode)
            && methodNode is JsonValue mv && mv.TryGetValue(out string? m)
            ? m
            : null;

        if (string.IsNullOrWhiteSpace(method))
        {
            return isNotification ? null : CreateError(id, -32600, "Missing JSON-RPC 'method'.");
        }

        JsonObject parameters = request.TryGetPropertyValue("params", out JsonNode? paramsNode)
            && paramsNode is JsonObject po
            ? po
            : new JsonObject();

        try
        {
            return method switch
            {
                "initialize" => HandleInitialize(id, parameters),
                "notifications/initialized" or "notifications/cancelled" => null,
                "ping" => CreateResult(id, new JsonObject()),
                "tools/list" => HandleToolsList(id),
                "tools/call" => await HandleToolsCallAsync(id, parameters, cancellationToken).ConfigureAwait(false),
                "resources/list" => HandleResourcesList(id),
                "resources/read" => await HandleResourcesReadAsync(id, parameters, cancellationToken).ConfigureAwait(false),
                "prompts/list" => HandlePromptsList(id),
                "prompts/get" => HandlePromptsGet(id, parameters),
                _ => isNotification ? null : CreateError(id, -32601, $"Method not found: '{method}'."),
            };
        }
        catch (OperationCanceledException)
        {
            return isNotification ? null : CreateError(id, -32800, "Request cancelled.");
        }
        catch (ArgumentException ex)
        {
            return isNotification ? null : CreateError(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            return isNotification ? null : CreateError(id, -32603, ex.Message);
        }
    }

    private JsonObject HandleInitialize(JsonNode? id, JsonObject parameters)
    {
        string requestedVersion = AutomationJson.GetString(parameters, "protocolVersion") ?? ProtocolVersion;
        string negotiated = requestedVersion is "2024-11-05" or "2025-03-26"
            ? requestedVersion
            : ProtocolVersion;

        JsonObject result = new()
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
                ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                ["prompts"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = ServerName,
                ["version"] = _registry.Version,
            },
            ["instructions"] =
                "Full AI automation server for Disc Image Studio. Use tools to manage CD/DVD/Blu-ray projects, layers, presets, tone profiles, optical disc image generation, calibration fitting, background jobs, optical burning, and live desktop GUI control.",
        };

        return CreateResult(id, result);
    }

    private JsonObject HandleToolsList(JsonNode? id)
    {
        JsonArray tools = new();
        foreach (AutomationToolDefinition tool in _registry.GetTools())
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = $"[{tool.Category}] {tool.Description}",
                ["inputSchema"] = tool.InputSchema.DeepClone(),
            });
        }

        return CreateResult(id, new JsonObject { ["tools"] = tools });
    }

    private async Task<JsonObject> HandleToolsCallAsync(JsonNode? id, JsonObject parameters, CancellationToken cancellationToken)
    {
        string name = AutomationJson.RequireString(parameters, "name");
        JsonObject arguments = parameters.TryGetPropertyValue("arguments", out JsonNode? argNode)
            && argNode is JsonObject argObj
            ? argObj
            : new JsonObject();

        AutomationToolResult result = await _registry.InvokeToolAsync(name, arguments, cancellationToken).ConfigureAwait(false);

        JsonArray content = new();
        foreach (AutomationContentBlock block in result.Content)
        {
            JsonObject item = new() { ["type"] = block.Type };
            if (block.Type == "text")
            {
                item["text"] = block.Text ?? string.Empty;
            }
            else if (block.Type == "image")
            {
                item["data"] = block.Data ?? string.Empty;
                item["mimeType"] = block.MimeType ?? "image/png";
            }

            content.Add(item);
        }

        JsonObject payload = new()
        {
            ["content"] = content,
            ["isError"] = result.IsError,
        };
        if (result.StructuredData is not null)
        {
            payload["structuredContent"] = JsonSerializer.SerializeToNode(result.StructuredData, AutomationJson.Options);
        }

        return CreateResult(id, payload);
    }

    private JsonObject HandleResourcesList(JsonNode? id)
    {
        JsonArray resources = new();
        foreach (AutomationResourceDefinition resource in _registry.GetResources())
        {
            resources.Add(new JsonObject
            {
                ["uri"] = resource.Uri,
                ["name"] = resource.Name,
                ["description"] = resource.Description,
                ["mimeType"] = resource.MimeType,
            });
        }

        return CreateResult(id, new JsonObject { ["resources"] = resources });
    }

    private async Task<JsonObject> HandleResourcesReadAsync(JsonNode? id, JsonObject parameters, CancellationToken cancellationToken)
    {
        string uri = AutomationJson.RequireString(parameters, "uri");
        (AutomationResourceDefinition resource, string text) = await _registry.ReadResourceAsync(uri, cancellationToken).ConfigureAwait(false);

        JsonArray contents = new()
        {
            new JsonObject
            {
                ["uri"] = resource.Uri,
                ["mimeType"] = resource.MimeType,
                ["text"] = text,
            },
        };

        return CreateResult(id, new JsonObject { ["contents"] = contents });
    }

    private JsonObject HandlePromptsList(JsonNode? id)
    {
        JsonArray prompts = new();
        foreach (AutomationPromptDefinition prompt in _registry.GetPrompts())
        {
            JsonArray args = new();
            foreach (AutomationPromptArgument arg in prompt.Arguments)
            {
                args.Add(new JsonObject
                {
                    ["name"] = arg.Name,
                    ["description"] = arg.Description,
                    ["required"] = arg.Required,
                });
            }

            prompts.Add(new JsonObject
            {
                ["name"] = prompt.Name,
                ["description"] = prompt.Description,
                ["arguments"] = args,
            });
        }

        return CreateResult(id, new JsonObject { ["prompts"] = prompts });
    }

    private JsonObject HandlePromptsGet(JsonNode? id, JsonObject parameters)
    {
        string name = AutomationJson.RequireString(parameters, "name");
        JsonObject args = parameters.TryGetPropertyValue("arguments", out JsonNode? argNode)
            && argNode is JsonObject argObj
            ? argObj
            : new JsonObject();

        (AutomationPromptDefinition prompt, string text) = _registry.BuildPrompt(name, args);
        JsonArray messages = new()
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                },
            },
        };

        return CreateResult(id, new JsonObject
        {
            ["description"] = prompt.Description,
            ["messages"] = messages,
        });
    }

    private static JsonObject CreateResult(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject CreateError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };
}
