using DiscImageStudio.Automation;
using DiscImageStudio.Core;

namespace DiscImageStudio.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine("Disc Image Studio | Cross-platform CLI, REST API & MCP Server for CD, DVD and Blu-ray image generation");
            Console.WriteLine("Usage: disc-image-studio COMMAND [OPTIONS]");
            Console.WriteLine("\nAI Automation & MCP");
            Console.WriteLine("  mcp                  Start Model Context Protocol (MCP) server (stdio by default, or --transport http)");
            Console.WriteLine("  api                  Start HTTP REST API + OpenAPI 3.1 + Streamable HTTP MCP server");
            foreach (IOpticalDiscModule module in ConsoleModuleRunner.Catalog.Modules)
            {
                Console.WriteLine($"\n{module.Descriptor.DisplayName}");
                foreach (DiscCommandDescriptor command in module.Descriptor.Commands)
                    Console.WriteLine($"  {command.Name,-20} {command.Description}");
            }
            return 0;
        }

        try
        {
            if (AutomationCommandRunner.IsAutomationCommand(args[0]))
            {
                return AutomationCommandRunner.Run(args, ConsoleModuleRunner.Catalog);
            }

            return ConsoleModuleRunner.Run(args);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"error: {error.Message}");
            return 1;
        }
    }
}
