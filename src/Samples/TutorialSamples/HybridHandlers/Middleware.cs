using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;

namespace HybridHandlers;

#region sample_hybrid_middleware_class
public static class OriginLoggingMiddleware
{
    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static void LogRequest(HttpContext context, ILogger logger)
        => logger.LogInformation("HTTP request from {Address}", context.Connection.RemoteIpAddress);

    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static void LogMessage(Envelope envelope, ILogger logger)
        => logger.LogInformation("Message from {Source} at {Uri}", envelope.Source, envelope.Destination);

    // No scoping, so this applies to both
    public static void Finally(ILogger logger)
        => logger.LogInformation("Finished");
}
#endregion
