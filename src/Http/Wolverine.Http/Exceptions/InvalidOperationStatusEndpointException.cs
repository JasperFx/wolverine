using JasperFx;

namespace Wolverine.Http;

/// <summary>
///     GH-6631. The status endpoint of an HTTP endpoint that returns an AcceptedOperation cannot be built. Found while the endpoints are built or their code is generated, which is at startup
///     in most applications. Derives from <see cref="InvalidOperationException" />, so a catch written for the plain
///     InvalidOperationException that Wolverine.HTTP threw before 7.2 still catches it.
/// </summary>
public class InvalidOperationStatusEndpointException : InvalidOperationException
{
    public InvalidOperationStatusEndpointException(string message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-operation-status-endpoint-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
