using Messages;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Ponger.UsingMessageContext;

// The PingHandler of the PingPong sample before it became a pure function returning Respond.ToSender(), kept to show a
// handler taking in the current IMessageContext

#region sample_handler_using_imessagecontext
public class PingHandler
{
    public ValueTask Handle(Ping ping, ILogger<PingHandler> logger, IMessageContext context)
    {
        logger.LogInformation("Got Ping #{Number}", ping.Number);
        return context.RespondToSenderAsync(new Pong(ping.Number));
    }
}
#endregion
