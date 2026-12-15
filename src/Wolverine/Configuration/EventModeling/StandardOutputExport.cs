using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     GH-6095: a process started as <c>describe-event-model --mermaid</c> or <c>--emspec</c> without <c>--out</c> exists
///     to write that export to standard output, for a redirect or a pipe. An application whose <c>Program.cs</c> does work
///     before <c>RunJasperFxCommands</c> hands over to the command -- <c>app.MapWolverineEndpoints()</c> starts the Wolverine
///     runtime and discovers the HTTP endpoints, both of which log -- would put those lines on standard output ahead of
///     the export, before the command can move them. So Wolverine reads the process's own command line when it is
///     registered, and sends every level of console logging to standard error from the first message.
/// </summary>
/// <remarks>
///     GH-6612: the same for <c>scaffold --json</c> and <c>write-specs --json</c>, whose JSON a tool parses whole.
/// </remarks>
internal static class StandardOutputExport
{
    private const string Describe = "describe-event-model";

    // GH-6612: the commands whose --json is a document on standard output, rather than a path to write one to
    private static readonly string[] JsonCommands = ["scaffold", "write-specs"];

    /// <summary>Whether <paramref name="commandLine" /> runs an Event Model command that writes its output to standard output.</summary>
    internal static bool IsRequestedBy(IReadOnlyList<string> commandLine)
        => IsRequestedBy(commandLine, Console.IsOutputRedirected);

    /// <summary>
    ///     As <see cref="IsRequestedBy(IReadOnlyList{string})" />, saying whether standard output is redirected: the
    ///     plain-text <c>describe-event-model</c> report is what the command writes when it is, and a redirected report is a
    ///     document for a file or a pipe as much as an export (the Wolverine 7.2 release rehearsal, F13).
    /// </summary>
    internal static bool IsRequestedBy(IReadOnlyList<string> commandLine, bool outputRedirected)
    {
        for (var i = 0; i < commandLine.Count; i++)
        {
            var arg = commandLine[i];
            if (string.Equals(arg, Describe, StringComparison.OrdinalIgnoreCase)) return describeExports(commandLine, i, outputRedirected);
            if (JsonCommands.Any(x => string.Equals(arg, x, StringComparison.OrdinalIgnoreCase))) return hasFlag(commandLine, i, "--json");
        }

        return false;
    }

    private static bool describeExports(IReadOnlyList<string> commandLine, int index, bool outputRedirected)
    {
        var exporting = false;
        for (var i = index + 1; i < commandLine.Count; i++)
        {
            var arg = commandLine[i];
            if (isFlag(arg, "--out")) return false;
            if (isFlag(arg, "--mermaid") || isFlag(arg, "--emspec")) exporting = true;
        }

        return exporting || outputRedirected;
    }

    private static bool hasFlag(IReadOnlyList<string> commandLine, int index, string flag)
    {
        for (var i = index + 1; i < commandLine.Count; i++)
        {
            if (isFlag(commandLine[i], flag)) return true;
        }

        return false;
    }

    /// <summary>
    ///     When <paramref name="commandLine" /> asks for output on standard output, every console logger the
    ///     container builds writes every level to standard error. A post-configuration, so it holds whether the console
    ///     logger is added before or after Wolverine and whatever the configuration says.
    /// </summary>
    internal static void RouteConsoleLoggingToStandardError(IServiceCollection services, IReadOnlyList<string> commandLine)
    {
        if (!IsRequestedBy(commandLine)) return;

        services.PostConfigure<ConsoleLoggerOptions>(x => x.LogToStandardErrorThreshold = LogLevel.Trace);
    }

    /// <summary>
    ///     GH-6612. Run <paramref name="command" /> with everything that writes to the console -- the host's console
    ///     logging, Wolverine's discovery, a <c>Console.WriteLine</c> in the application -- on standard error, and hand
    ///     it the standard output this started with for the one document it writes there. The command builds the host
    ///     itself, so the console logger is moved once the host exists: the command calls the function it is handed
    ///     (<see cref="RouteLoggingOf" />) with the host, and disposes what it returns when it is done.
    /// </summary>
    internal static async Task<T> OnStandardErrorAsync<T>(Func<TextWriter, Func<IHost, IDisposable?>, Task<T>> command)
    {
        var stdout = Console.Out;
        Console.SetOut(Console.Error);
        try
        {
            return await command(stdout, RouteLoggingOf);
        }
        finally
        {
            Console.SetOut(stdout);
        }
    }

    /// <summary>
    ///     A host built before the command ran (<c>WebApplication.CreateBuilder(...).Build()</c> in Program.cs) has a
    ///     console logger that already holds the real standard output, which <c>Console.SetOut</c> cannot reach. Every
    ///     console logger reads this one options instance per message, so every level goes to standard error until the
    ///     returned scope is disposed.
    /// </summary>
    internal static IDisposable RouteLoggingOf(IHost host)
    {
        if (host.Services.GetService<IOptionsMonitor<ConsoleLoggerOptions>>() is not { } monitor) return NoScope.Instance;

        var console = monitor.CurrentValue;
        var threshold = console.LogToStandardErrorThreshold;
        console.LogToStandardErrorThreshold = LogLevel.Trace;
        return new Restore(() => console.LogToStandardErrorThreshold = threshold);
    }

    private static bool isFlag(string arg, string flag) => string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase);

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();
        public void Dispose()
        {
        }
    }
}
