using JasperFx;

namespace Wolverine;

/// <summary>
///     Denotes a Handler method that is invalid for Wolverine
/// </summary>
public class InvalidHandlerException : Exception
{
    public InvalidHandlerException(string? message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-handler-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}