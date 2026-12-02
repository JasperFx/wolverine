using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     GH-6095: a process started as <c>describe-event-model --mermaid</c> or <c>--emspec</c> without <c>--out</c> exists
///     to write that export to standard output, for a redirect or a pipe. An application whose <c>Program.cs</c> does work
///     before <c>RunJasperFxCommands</c> hands over to the command -- <c>app.MapWolverineEndpoints()</c> starts the Wolverine
///     runtime and discovers the HTTP endpoints, both of which log -- would put those lines on standard output ahead of
///     the export, before the command can move them. So Wolverine reads the process's own command line when it is
///     registered, and sends every level of console logging to standard error from the first message.
/// </summary>
internal static class StandardOutputExport
{
    private const string Command = "describe-event-model";

    /// <summary>Whether <paramref name="commandLine" /> runs an Event Model export that is written to standard output.</summary>
    internal static bool IsRequestedBy(IReadOnlyList<string> commandLine)
    {
        var index = -1;
        for (var i = 0; i < commandLine.Count; i++)
        {
            if (string.Equals(commandLine[i], Command, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index < 0) return false;

        var exporting = false;
        for (var i = index + 1; i < commandLine.Count; i++)
        {
            var arg = commandLine[i];
            if (isFlag(arg, "--out")) return false;
            if (isFlag(arg, "--mermaid") || isFlag(arg, "--emspec")) exporting = true;
        }

        return exporting;
    }

    /// <summary>
    ///     When <paramref name="commandLine" /> asks for an export on standard output, every console logger the
    ///     container builds writes every level to standard error. A post-configuration, so it holds whether the console
    ///     logger is added before or after Wolverine and whatever the configuration says.
    /// </summary>
    internal static void RouteConsoleLoggingToStandardError(IServiceCollection services, IReadOnlyList<string> commandLine)
    {
        if (!IsRequestedBy(commandLine)) return;

        services.PostConfigure<ConsoleLoggerOptions>(x => x.LogToStandardErrorThreshold = LogLevel.Trace);
    }

    private static bool isFlag(string arg, string flag) => string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase);
}
