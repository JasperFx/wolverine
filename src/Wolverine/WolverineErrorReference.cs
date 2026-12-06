using JasperFx;

namespace Wolverine;

/// <summary>
///     GH-6186. The Wolverine error reference: one public docs page per exception, which explains the problem and
///     the fix. An exception links to its page through <see cref="Exception.HelpLink" /> and through the last line of
///     its message, <c>See https://wolverinefx.io/errors/&lt;page&gt;</c>, by the convention
///     <see cref="ExceptionHelpLink" /> describes, so a log line, a dead letter or a test failure that keeps only the
///     message still says where to look.
/// </summary>
public static class WolverineErrorReference
{
    /// <summary>
    ///     Root of the Wolverine error reference. Each page is the exception type's name in kebab case, e.g.
    ///     <c>unknown-saga-exception</c>.
    /// </summary>
    public const string Root = "https://wolverinefx.io/errors/";

    /// <summary>
    ///     The address of one page of the error reference.
    /// </summary>
    public static string For(string page) => Root + page;

    /// <summary>
    ///     GH-6202. The exception's message for an API response (a ProblemDetails <c>Detail</c>, a gRPC status detail):
    ///     <see cref="Exception.Message" /> without the trailing <c>See &lt;HelpLink&gt;</c> line that
    ///     <see cref="ExceptionHelpLink.AppendTo" /> adds. The exception itself, and so every log line, keeps the link;
    ///     a client of the API gets the message alone.
    /// </summary>
    public static string MessageForClients(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var message = WithoutHelpLink(exception.Message, exception.HelpLink);

        // An AggregateException's message embeds each inner exception's message, help link line included
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                if (string.IsNullOrEmpty(inner.HelpLink)) continue;
                message = message.Replace(System.Environment.NewLine + ExceptionHelpLink.SeeLine(inner.HelpLink),
                    string.Empty, StringComparison.Ordinal);
            }
        }

        return message;
    }

    /// <summary>
    ///     GH-6202. <paramref name="message" /> without a trailing <c>See &lt;helpLink&gt;</c> line.
    /// </summary>
    public static string WithoutHelpLink(string message, string? helpLink)
    {
        if (string.IsNullOrEmpty(helpLink) || string.IsNullOrEmpty(message)) return message;

        var line = ExceptionHelpLink.SeeLine(helpLink);
        if (!message.EndsWith(line, StringComparison.Ordinal)) return message;

        return message[..^line.Length].TrimEnd();
    }
}
