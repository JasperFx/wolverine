using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
#region sample_ponghandler
using Messages;

namespace Pinger;

public static class PongHandler
{
    // Wolverine passes in an ILogger for the message type being handled
    public static void Handle(Pong pong, ILogger logger)
    {
        logger.LogInformation("Received Pong #{Number}", pong.Number);
    }
}
#endregion
