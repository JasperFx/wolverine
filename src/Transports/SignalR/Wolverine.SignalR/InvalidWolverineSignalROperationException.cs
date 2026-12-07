using JasperFx;

namespace Wolverine.SignalR;

public class InvalidWolverineSignalROperationException : Exception
{
    public InvalidWolverineSignalROperationException(string? message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-wolverine-signalr-operation-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}