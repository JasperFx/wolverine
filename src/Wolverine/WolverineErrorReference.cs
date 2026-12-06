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
}
