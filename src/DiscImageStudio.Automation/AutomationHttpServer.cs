using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscImageStudio.Automation;

/// <summary>
/// Self-hosted HTTP server exposing:
/// - Streamable HTTP MCP endpoint (<c>POST /mcp</c>, <c>GET /mcp</c>, <c>DELETE /mcp</c>)
/// - Full REST API (<c>GET /api/v1/tools</c>, <c>POST /api/v1/tools/{name}</c>, <c>GET /api/v1/jobs</c>, etc.)
/// - JSON-RPC 2.0 endpoint (<c>POST /api/v1/rpc</c>)
/// - Auto-generated OpenAPI 3.1 specification (<c>GET /openapi.json</c>)
/// - Health check (<c>GET /health</c>)
/// </summary>
public sealed class AutomationHttpServer : IAsyncDisposable
{
    private readonly AutomationToolRegistry _registry;
    private readonly McpProtocolHandler _mcp;
    private readonly string _host;
    private readonly int _port;
    private readonly string? _bearerToken;
    private readonly HttpListener _listener = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public AutomationHttpServer(
        AutomationToolRegistry registry,
        string host = "127.0.0.1",
        int port = 47621,
        string? bearerToken = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _mcp = new McpProtocolHandler(_registry);
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        _port = port is > 0 and <= 65535 ? port : throw new ArgumentOutOfRangeException(nameof(port));
        _bearerToken = string.IsNullOrWhiteSpace(bearerToken) ? null : bearerToken.Trim();
    }

    public string BaseUrl => $"http://{_host}:{_port}";

    public bool IsRunning => _listener.IsListening;

    public void Start()
    {
        if (_listener.IsListening)
        {
            return;
        }

        string prefixHost = _host is "0.0.0.0" or "*" or "+" ? "+" : _host;
        _listener.Prefixes.Add($"http://{prefixHost}:{_port}/");
        _listener.Start();
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public async Task RunUntilCancelledAsync(CancellationToken cancellationToken)
    {
        Start();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        if (_cts is not null)
        {
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation race.
            }
        }

        if (_listener.IsListening)
        {
            try
            {
                _listener.Stop();
            }
            catch
            {
                // Ignore listener stop race.
            }
        }

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown exceptions.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _listener.Close();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleContextSafeAsync(context, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleContextSafeAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        HttpListenerResponse response = context.Response;
        AddCorsHeaders(response);

        try
        {
            if (string.Equals(context.Request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = 204;
                response.Close();
                return;
            }

            string path = (context.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (string.IsNullOrEmpty(path))
            {
                path = "/";
            }

            if (path is "/" or "/health")
            {
                await WriteJsonAsync(response, 200, new
                {
                    status = "ok",
                    server = McpProtocolHandler.ServerName,
                    version = _registry.Version,
                    mode = _registry.ModeName,
                    toolCount = _registry.GetTools().Count,
                    endpoints = new
                    {
                        mcp = $"{BaseUrl}/mcp",
                        restTools = $"{BaseUrl}/api/v1/tools",
                        jsonRpc = $"{BaseUrl}/api/v1/rpc",
                        openApi = $"{BaseUrl}/openapi.json",
                        jobs = $"{BaseUrl}/api/v1/jobs",
                        resources = $"{BaseUrl}/api/v1/resources",
                    },
                }).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(context.Request))
            {
                await WriteJsonAsync(response, 401, new { error = "Unauthorized. Provide Authorization: Bearer <token> or X-API-Key header." })
                    .ConfigureAwait(false);
                return;
            }

            string method = context.Request.HttpMethod.ToUpperInvariant();

            if (path == "/openapi.json" && method == "GET")
            {
                JsonObject spec = BuildOpenApiSpec();
                await WriteRawJsonAsync(response, 200, spec.ToJsonString(AutomationJson.Options)).ConfigureAwait(false);
                return;
            }

            if (path == "/mcp")
            {
                await HandleMcpEndpointAsync(context, method, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/rpc" && method == "POST")
            {
                string body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                JsonNode? rpcResponse = await _mcp.HandleJsonRpcAsync(body, cancellationToken).ConfigureAwait(false);
                if (rpcResponse is null)
                {
                    response.StatusCode = 202;
                    response.Close();
                    return;
                }

                await WriteRawJsonAsync(response, 200, rpcResponse.ToJsonString(AutomationJson.CompactOptions)).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/tools" && method == "GET")
            {
                var tools = _registry.GetTools().Select(t => new
                {
                    name = t.Name,
                    category = t.Category,
                    description = t.Description,
                    inputSchema = t.InputSchema,
                });
                await WriteJsonAsync(response, 200, new { tools }).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/v1/tools/", StringComparison.OrdinalIgnoreCase) && method == "POST")
            {
                string toolName = Uri.UnescapeDataString(path["/api/v1/tools/".Length..]);
                string body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                JsonObject args = string.IsNullOrWhiteSpace(body)
                    ? new JsonObject()
                    : JsonNode.Parse(body) as JsonObject
                        ?? throw new ArgumentException("Request body must be a JSON object.");

                AutomationToolResult result = await _registry.InvokeToolAsync(toolName, args, cancellationToken).ConfigureAwait(false);
                int statusCode = result.IsError ? 400 : 200;
                await WriteJsonAsync(response, statusCode, new
                {
                    ok = !result.IsError,
                    tool = toolName,
                    data = result.StructuredData,
                    content = result.Content,
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/resources" && method == "GET")
            {
                string? uri = context.Request.QueryString["uri"];
                if (string.IsNullOrWhiteSpace(uri))
                {
                    var resources = _registry.GetResources().Select(r => new
                    {
                        r.Uri,
                        r.Name,
                        r.Description,
                        r.MimeType,
                    });
                    await WriteJsonAsync(response, 200, new { resources }).ConfigureAwait(false);
                    return;
                }

                (AutomationResourceDefinition resource, string text) = await _registry.ReadResourceAsync(uri, cancellationToken).ConfigureAwait(false);
                await WriteJsonAsync(response, 200, new
                {
                    resource.Uri,
                    resource.MimeType,
                    text,
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/prompts" && method == "GET")
            {
                var prompts = _registry.GetPrompts().Select(p => new
                {
                    p.Name,
                    p.Description,
                    p.Arguments,
                });
                await WriteJsonAsync(response, 200, new { prompts }).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/jobs" && method == "GET")
            {
                await WriteJsonAsync(response, 200, new { jobs = _registry.Jobs.ListJobs() }).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/v1/jobs/", StringComparison.OrdinalIgnoreCase))
            {
                string tail = path["/api/v1/jobs/".Length..];
                if (tail.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase) && method == "POST")
                {
                    string jobId = Uri.UnescapeDataString(tail[..^"/cancel".Length]);
                    bool cancelled = _registry.Jobs.CancelJob(jobId);
                    await WriteJsonAsync(response, cancelled ? 200 : 404, new { jobId, cancelled }).ConfigureAwait(false);
                    return;
                }

                if (method == "GET")
                {
                    string jobId = Uri.UnescapeDataString(tail);
                    AutomationJobSnapshot? job = _registry.Jobs.GetJob(jobId);
                    if (job is null)
                    {
                        await WriteJsonAsync(response, 404, new { error = $"Job '{jobId}' not found." }).ConfigureAwait(false);
                        return;
                    }

                    await WriteJsonAsync(response, 200, job).ConfigureAwait(false);
                    return;
                }
            }

            await WriteJsonAsync(response, 404, new { error = $"Route '{method} {path}' not found." }).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(response, 400, new { error = ex.Message }).ConfigureAwait(false);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteJsonAsync(response, 404, new { error = ex.Message }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(response, 500, new { error = ex.Message }).ConfigureAwait(false);
            }
            catch
            {
                // Client disconnected.
            }
        }
    }

    private async Task HandleMcpEndpointAsync(HttpListenerContext context, string method, CancellationToken cancellationToken)
    {
        HttpListenerResponse response = context.Response;
        if (method == "DELETE")
        {
            response.StatusCode = 200;
            response.Close();
            return;
        }

        if (method == "GET")
        {
            response.StatusCode = 200;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers["Cache-Control"] = "no-cache";
            byte[] hello = Encoding.UTF8.GetBytes($"event: endpoint\ndata: {BaseUrl}/mcp\n\n");
            await response.OutputStream.WriteAsync(hello, cancellationToken).ConfigureAwait(false);
            await response.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            response.Close();
            return;
        }

        if (method != "POST")
        {
            await WriteJsonAsync(response, 405, new { error = "Use POST /mcp for JSON-RPC MCP requests." }).ConfigureAwait(false);
            return;
        }

        string body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        JsonNode? rpcResponse = await _mcp.HandleJsonRpcAsync(body, cancellationToken).ConfigureAwait(false);
        if (rpcResponse is null)
        {
            response.StatusCode = 202;
            response.Close();
            return;
        }

        await WriteRawJsonAsync(response, 200, rpcResponse.ToJsonString(AutomationJson.CompactOptions)).ConfigureAwait(false);
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        if (_bearerToken is null)
        {
            return true;
        }

        string? auth = request.Headers["Authorization"];
        if (auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string token = auth["Bearer ".Length..].Trim();
            if (string.Equals(token, _bearerToken, StringComparison.Ordinal))
            {
                return true;
            }
        }

        string? apiKey = request.Headers["X-API-Key"];
        return string.Equals(apiKey?.Trim(), _bearerToken, StringComparison.Ordinal);
    }

    private JsonObject BuildOpenApiSpec()
    {
        JsonObject paths = new()
        {
            ["/health"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["summary"] = "Health check and endpoint discovery",
                    ["responses"] = new JsonObject { ["200"] = new JsonObject { ["description"] = "Server health status" } },
                },
            },
            ["/mcp"] = new JsonObject
            {
                ["post"] = new JsonObject
                {
                    ["summary"] = "Streamable HTTP Model Context Protocol (MCP) JSON-RPC 2.0 endpoint",
                    ["responses"] = new JsonObject { ["200"] = new JsonObject { ["description"] = "JSON-RPC 2.0 response" } },
                },
            },
            ["/api/v1/tools"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["summary"] = "List all registered automation tools and JSON schemas",
                    ["responses"] = new JsonObject { ["200"] = new JsonObject { ["description"] = "Tool list" } },
                },
            },
            ["/api/v1/jobs"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["summary"] = "List all background jobs and progress",
                    ["responses"] = new JsonObject { ["200"] = new JsonObject { ["description"] = "Jobs list" } },
                },
            },
        };

        foreach (AutomationToolDefinition tool in _registry.GetTools())
        {
            paths[$"/api/v1/tools/{tool.Name}"] = new JsonObject
            {
                ["post"] = new JsonObject
                {
                    ["operationId"] = tool.Name,
                    ["tags"] = new JsonArray(tool.Category),
                    ["summary"] = tool.Description,
                    ["requestBody"] = new JsonObject
                    {
                        ["required"] = false,
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = tool.InputSchema.DeepClone(),
                            },
                        },
                    },
                    ["responses"] = new JsonObject
                    {
                        ["200"] = new JsonObject { ["description"] = "Tool executed successfully" },
                        ["400"] = new JsonObject { ["description"] = "Invalid arguments or tool error" },
                    },
                },
            };
        }

        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"] = "Disc Image Studio AI Automation & MCP API",
                ["version"] = _registry.Version,
                ["description"] = "Complete programmatic API and Model Context Protocol (MCP) server for controlling every feature of Disc Image Studio.",
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = BaseUrl }),
            ["paths"] = paths,
        };
    }

    private static void AddCorsHeaders(HttpListenerResponse response)
    {
        response.Headers["Access-Control-Allow-Origin"] = "*";
        response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization, X-API-Key, Mcp-Session-Id";
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
    {
        using StreamReader reader = new(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
        => WriteRawJsonAsync(response, statusCode, JsonSerializer.Serialize(payload, AutomationJson.Options));

    private static async Task WriteRawJsonAsync(HttpListenerResponse response, int statusCode, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.LongLength;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }
}
