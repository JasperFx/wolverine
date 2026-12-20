using JasperFx.Core;
using Wolverine.Runtime;

namespace Wolverine.Transports;

/// <summary>
///     The rules every broker transport follows for its per-node system reply endpoint: the response queue, topic,
///     subject or stream that brings the answers to this node's <c>InvokeAsync&lt;T&gt;()</c> calls back to it.
///     One copy here instead of one per transport (GH-6795, GH-6793)
/// </summary>
public static class SystemReplyEndpoint
{
    /// <summary>
    ///     False in <see cref="DurabilityMode.Serverless" /> and <see cref="DurabilityMode.ServerlessWithOutbox" />. Those
    ///     modes run no listeners, so a per-node reply endpoint would be one more queue, topic or stream per cold start
    ///     that nobody consumes, and every outgoing envelope's reply-uri would point at it. GH-5053 (Rabbit MQ), #6757
    ///     (MQTT) and GH-6795 (everything else)
    /// </summary>
    public static bool ShouldBuild(IWolverineRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return ShouldBuild(runtime.Options.Durability.Mode);
    }

    /// <summary>
    ///     False in <see cref="DurabilityMode.Serverless" /> and <see cref="DurabilityMode.ServerlessWithOutbox" />
    /// </summary>
    public static bool ShouldBuild(DurabilityMode mode)
    {
        return mode is not (DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox);
    }

    /// <summary>
    ///     The token that makes a reply endpoint name unique to this node within one application. In
    ///     <see cref="DurabilityMode.Solo" /> every node is node 1 (#3188), so a Solo node uses its always unique
    ///     <see cref="WolverineOptions.UniqueNodeId" />. Every other mode uses the node number, which a
    ///     <see cref="DurabilityMode.Balanced" /> node gets by election (#3189). The node number is unique within one
    ///     application only: see <see cref="ApplicationNodeIdentity" /> for a name that two applications on one broker
    ///     cannot share
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="absolute">Drop the sign of a negative node number, for a broker whose names cannot carry one</param>
    public static string NodeIdentity(IWolverineRuntime runtime, bool absolute = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        if (runtime.Options.Durability.Mode == DurabilityMode.Solo)
        {
            return runtime.Options.UniqueNodeId.ToString("N");
        }

        var number = runtime.DurabilitySettings.AssignedNodeNumber;
        return (absolute ? Math.Abs(number) : number).ToString();
    }

    /// <summary>
    ///     GH-6793. <c>{service name}{separator}{node}</c>: the service name, then <see cref="NodeIdentity" />. Unique
    ///     across applications that share a broker as well as across the nodes of one application. Characters that
    ///     are not letters, digits, '-' or '_' in the service name become '-', and it is lower cased
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="separator">Goes between the service name and the node, '.' or '/' for most brokers</param>
    /// <param name="absolute">Drop the sign of a negative node number</param>
    public static string ApplicationNodeIdentity(IWolverineRuntime runtime, string separator, bool absolute = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(separator);

        return SanitizeServiceName(runtime.Options.ServiceName) + separator + NodeIdentity(runtime, absolute);
    }

    /// <summary>
    ///     The service name as one token of a broker name: lower case, and anything but letters, digits, '-' and '_'
    ///     replaced by '-'. "wolverine" when there is no service name
    /// </summary>
    public static string SanitizeServiceName(string? serviceName)
    {
        if (serviceName.IsEmpty()) return "wolverine";

        var chars = serviceName!.Trim().ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' ? c : '-')
            .ToArray();

        var sanitized = new string(chars).Trim('-');
        return sanitized.IsEmpty() ? "wolverine" : sanitized;
    }
}
