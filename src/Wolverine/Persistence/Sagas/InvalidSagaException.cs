using JasperFx;

namespace Wolverine.Persistence.Sagas;

public class InvalidSagaException : Exception
{
    public InvalidSagaException(string? message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-saga-exception");
    }

    public InvalidSagaException(string? message, Exception? innerException) : base(message, innerException)
    {
        HelpLink = WolverineErrorReference.For("invalid-saga-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}