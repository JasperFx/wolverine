using System.Diagnostics;
using System.Diagnostics.Metrics;
using Grpc.Core;
using Wolverine.Persistence;
using Wolverine.Runtime;

namespace Wolverine.Grpc;

/// <summary>
/// GH-5831. Records how each call to a <c>[Deduplicated]</c> gRPC method ended, on the
/// <see cref="MetricsConstants.GrpcDeduplicationOutcomes" /> counter and as an event on the call's span. The gRPC
/// twin of what message handlers and HTTP endpoints record (GH-5613). Public only because generated code calls it.
/// </summary>
/// <remarks>
/// A call that fails gives its claim back and is not counted, as on HTTP. The service and method come from
/// <see cref="ServerCallContext.Method" /> (<c>/package.Service/Method</c>), so proto-first, code-first and
/// hand-written services all report the name a gRPC client called, not a .NET type name.
/// </remarks>
public sealed class GrpcDeduplicationOutcomes
{
    private readonly Counter<int> _outcomes;
    private readonly string _serviceName;

    public GrpcDeduplicationOutcomes(IWolverineRuntime runtime)
    {
        _serviceName = runtime.Options.ServiceName;
        _outcomes = runtime.Meter.CreateCounter<int>(MetricsConstants.GrpcDeduplicationOutcomes, MetricsConstants.Calls,
            "Number of calls to [Deduplicated] gRPC methods, by how they ended: claimed or duplicate");
    }

    /// <param name="context">The call being handled</param>
    /// <param name="outcome">How it ended</param>
    public void Record(ServerCallContext context, DeduplicatedExecutionOutcome outcome)
    {
        var (value, eventName) = outcome switch
        {
            DeduplicatedExecutionOutcome.Claimed => ("claimed", WolverineTracing.DeduplicationClaimed),
            DeduplicatedExecutionOutcome.Duplicate => ("duplicate", WolverineTracing.DeduplicationDuplicate),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };

        if (_outcomes.Enabled)
        {
            var (service, method) = SplitMethod(context.Method);

            _outcomes.Add(1, new TagList
            {
                { MetricsConstants.DeduplicationOutcomeKey, value },
                { MetricsConstants.RpcServiceKey, service },
                { MetricsConstants.RpcMethodKey, method },
                { MetricsConstants.SourceKey, _serviceName }
            });
        }

        // The ASP.NET Core request span: Wolverine's own span for the forwarded message hasn't started yet
        Activity.Current?.AddEvent(new ActivityEvent(eventName));
    }

    /// <summary>
    /// Splits gRPC's <c>/package.Service/Method</c> into the service and the method.
    /// </summary>
    internal static (string? Service, string? Method) SplitMethod(string? fullMethod)
    {
        if (string.IsNullOrEmpty(fullMethod)) return (null, null);

        var trimmed = fullMethod.AsSpan().TrimStart('/');
        var slash = trimmed.LastIndexOf('/');

        return slash < 0
            ? (null, trimmed.ToString())
            : (trimmed[..slash].ToString(), trimmed[(slash + 1)..].ToString());
    }
}
