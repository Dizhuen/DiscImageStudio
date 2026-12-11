using System.IO;
using System.Runtime.InteropServices;

namespace DiscImageStudio;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        if (arguments.Length == 0 || IsGuiLaunchWithAutomationFlags(arguments))
        {
            return AppHost.Run(arguments);
        }

        AttachToParentConsole();
        return UnifiedCommandRunner.Run(arguments);
    }

    private static bool IsGuiLaunchWithAutomationFlags(string[] arguments)
    {
        return arguments[0].StartsWith("--api-", StringComparison.OrdinalIgnoreCase);
    }

    private static void AttachToParentConsole()
    {
        if (!OperatingSystem.IsWindows() || !AttachConsole(AttachParentProcess))
        {
            return;
        }

        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }

    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
}
