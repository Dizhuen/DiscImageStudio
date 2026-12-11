using System.Text;
using System.Text.Json.Nodes;

namespace DiscImageStudio.Automation;

/// <summary>
/// Newline-delimited JSON-RPC 2.0 stdio transport for Model Context Protocol (MCP) clients.
/// All diagnostics go strictly to stderr so stdout remains clean JSON-RPC frames.
/// </summary>
public sealed class McpStdioServer
{
    private readonly McpProtocolHandler _handler;

    public McpStdioServer(McpProtocolHandler handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public async Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? response = await _handler.HandleJsonRpcAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                continue;
            }

            string serialized = response.ToJsonString(AutomationJson.CompactOptions);
            await output.WriteLineAsync(serialized.AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    public Task<int> RunConsoleAsync(CancellationToken cancellationToken = default)
    {
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return RunAsync(Console.In, Console.Out, cancellationToken);
    }
}
