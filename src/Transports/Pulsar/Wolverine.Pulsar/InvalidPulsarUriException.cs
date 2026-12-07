using JasperFx;

namespace Wolverine.Pulsar;

public class InvalidPulsarUriException : Exception
{
    public InvalidPulsarUriException(Uri actualUri) : base(
        $"Invalid Wolverine Pulsar Uri '{actualUri}'. Should be of form 'pulsar://persistent/non-persistent/tenant/namespace/topic'")
    {
        HelpLink = WolverineErrorReference.For("invalid-pulsar-uri-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}