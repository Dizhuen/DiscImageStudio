using DiscImageStudio.Core;

namespace DiscImageStudio.Automation;

/// <summary>
/// Shared CLI entry point for <c>mcp</c> and <c>api</c> commands across both the
/// cross-platform CLI (<c>disc-image-studio</c>) and the Windows desktop executable (<c>DiscImageStudio.exe</c>).
/// </summary>
public static class AutomationCommandRunner
{
    public const int DefaultPort = 47621;

    public static bool IsAutomationCommand(string command)
        => command.Equals("mcp", StringComparison.OrdinalIgnoreCase)
            || command.Equals("api", StringComparison.OrdinalIgnoreCase);

    public static int Run(
        string[] arguments,
        DiscModuleCatalog catalog,
        IAutomationBridge? bridge = null,
        string version = "1.8.0")
    {
        if (arguments.Length == 0)
        {
            throw new ArgumentException("Missing automation command ('mcp' or 'api').");
        }

        string command = arguments[0].ToLowerInvariant();
        ReadOnlySpan<string> options = arguments.AsSpan(1);

        if (HasFlag(options, "help") || HasFlag(options, "h"))
        {
            PrintUsage(command);
            return 0;
        }

        using AutomationJobManager jobs = new();
        AutomationToolRegistry registry = new(catalog, jobs, bridge, version);
        using CancellationTokenSource cts = new();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += handler;

        try
        {
            if (command == "mcp")
            {
                string? transport = FindOption(options, "transport") ?? "stdio";
                if (transport.Equals("http", StringComparison.OrdinalIgnoreCase))
                {
                    return RunHttpServer(registry, options, cts.Token);
                }

                McpProtocolHandler protocol = new(registry);
                McpStdioServer stdio = new(protocol);
                return stdio.RunConsoleAsync(cts.Token).GetAwaiter().GetResult();
            }

            if (command == "api")
            {
                return RunHttpServer(registry, options, cts.Token);
            }

            throw new ArgumentException($"Unknown automation command '{command}'.");
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static int RunHttpServer(AutomationToolRegistry registry, ReadOnlySpan<string> options, CancellationToken cancellationToken)
    {
        string host = FindOption(options, "host")
            ?? Environment.GetEnvironmentVariable("DISC_IMAGE_STUDIO_API_HOST")
            ?? "127.0.0.1";
        string? portText = FindOption(options, "port")
            ?? Environment.GetEnvironmentVariable("DISC_IMAGE_STUDIO_API_PORT");
        int port = string.IsNullOrWhiteSpace(portText) ? DefaultPort : int.Parse(portText);
        string? token = FindOption(options, "token")
            ?? Environment.GetEnvironmentVariable("DISC_IMAGE_STUDIO_API_TOKEN");

        using AutomationHttpServerHolder holder = new(new AutomationHttpServer(registry, host, port, token));
        Console.Error.WriteLine($"Disc Image Studio AI API & MCP server listening on {holder.Server.BaseUrl}");
        Console.Error.WriteLine($"  MCP (Streamable HTTP): {holder.Server.BaseUrl}/mcp");
        Console.Error.WriteLine($"  REST Tools:            {holder.Server.BaseUrl}/api/v1/tools");
        Console.Error.WriteLine($"  OpenAPI 3.1 Spec:      {holder.Server.BaseUrl}/openapi.json");
        Console.Error.WriteLine($"  Health Check:          {holder.Server.BaseUrl}/health");
        Console.Error.WriteLine($"  Mode: {registry.ModeName} ({registry.GetTools().Count} tools registered). Press Ctrl+C to stop.");

        holder.Server.RunUntilCancelledAsync(cancellationToken).GetAwaiter().GetResult();
        return 0;
    }

    private static void PrintUsage(string command)
    {
        Console.WriteLine(
            $"""
            Disc Image Studio AI Automation ({command})

            Usage:
              mcp [--transport stdio|http] [--host 127.0.0.1] [--port {DefaultPort}] [--token SECRET]
                  Starts the Model Context Protocol (MCP) server (default: stdio JSON-RPC 2.0).

              api [--host 127.0.0.1] [--port {DefaultPort}] [--token SECRET]
                  Starts the HTTP REST API + OpenAPI 3.1 + Streamable HTTP MCP server.

            Environment variables:
              DISC_IMAGE_STUDIO_API_HOST   Default bind host (127.0.0.1)
              DISC_IMAGE_STUDIO_API_PORT   Default port ({DefaultPort})
              DISC_IMAGE_STUDIO_API_TOKEN  Optional Bearer / X-API-Key authentication token
            """);
    }

    private static string? FindOption(ReadOnlySpan<string> args, string key)
    {
        string name = "--" + key;
        string prefix = name + "=";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return args[i][prefix.Length..];
            }

            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static bool HasFlag(ReadOnlySpan<string> args, string key)
    {
        string longName = "--" + key;
        string shortName = "-" + key;
        foreach (string arg in args)
        {
            if (arg.Equals(longName, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(shortName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class AutomationHttpServerHolder(AutomationHttpServer server) : IDisposable
    {
        public AutomationHttpServer Server { get; } = server;

        public void Dispose() => Server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
