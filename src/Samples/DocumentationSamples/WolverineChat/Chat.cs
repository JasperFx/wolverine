using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.SignalR;

namespace WolverineChat;

#region sample_wolverinechatwebsocketmessage
// Marker interface for the sample application just to facilitate
// message routing
public interface WolverineChatWebSocketMessage : WebSocketMessage;
#endregion

#region sample_signalr_message_types
public record ChatMessage(string User, string Text) : WolverineChatWebSocketMessage;
public record ResponseMessage(string User, string Text) : WolverineChatWebSocketMessage;

public record Ping(int Number) : WolverineChatWebSocketMessage;
#endregion

// A ChatMessage arrives from one browser through SignalR. The ResponseMessage the
// handler returns is a cascading message, routed by Program.cs to SignalR, which
// sends it to every connected browser
public static class ChatMessageHandler
{
    public static ResponseMessage Handle(ChatMessage message)
        => new(message.User, message.Text);
}

#region sample_signalr_pinging
public class Pinging(IWolverineRuntime runtime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var number = 0;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // This is being published to all connected SignalR
            // applications
            await new MessageBus(runtime).PublishAsync(new Ping(++number));
        }
    }
}
#endregion
