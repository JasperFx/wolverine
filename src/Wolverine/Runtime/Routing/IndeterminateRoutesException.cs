using JasperFx;
using JasperFx.Core.Reflection;

namespace Wolverine.Runtime.Routing;

public class IndeterminateRoutesException : Exception
{
    public IndeterminateRoutesException(Envelope? envelope) : base(
        $"Could not determine any valid routes for {envelope}")
    {
        HelpLink = WolverineErrorReference.For("indeterminate-routes-exception");
    }

    public IndeterminateRoutesException(Type messageType, string? message = null) : base(
        $"Could not determine any valid subscribers or local handlers for message type {messageType.FullNameInCode()}{Environment.NewLine}{message}")
    {
        HelpLink = WolverineErrorReference.For("indeterminate-routes-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}