using JasperFx;

namespace Wolverine.AmazonSns;

public class WolverineSnsTransportException : Exception
{
    public WolverineSnsTransportException(string? message, Exception? innerException) : base(message, innerException)
    {
        HelpLink = WolverineErrorReference.For("wolverine-sns-transport-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
