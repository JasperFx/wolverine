using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
#region sample_pinghandler
using Messages;
using Wolverine;

namespace Ponger;

public static class PingHandler
{
    // A pure function: it takes the Ping and says what should happen next. Respond.ToSender()
    // sends the Pong back to whichever application sent the Ping, because Wolverine puts the
    // sender's reply address on every message it sends
    public static RespondToSender Handle(Ping ping, ILogger logger)
    {
        logger.LogInformation("Got Ping #{Number}", ping.Number);
        return Respond.ToSender(new Pong(ping.Number));
    }
}
#endregion
