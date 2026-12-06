using JasperFx;

namespace Wolverine.Runtime.RemoteInvocation;

public class WolverineRequestReplyException : Exception
{
    public WolverineRequestReplyException(string failureMessage)
        : base("Request failed: " + failureMessage)
    {
        HelpLink = WolverineErrorReference.For("wolverine-request-reply-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}