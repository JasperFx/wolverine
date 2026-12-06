using JasperFx.Core;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.SignalR;
using Wolverine;
using WolverineChat;

namespace WolverineChat;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class WolverineChatProgram
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        #region sample_configuring_signalr_on_server_side
        builder.UseWolverine(opts =>
        {
            var azureSignalR = builder.Configuration.GetConnectionString("azure-signalr");
            if (string.IsNullOrEmpty(azureSignalR))
            {
                // This is the only single line of code necessary
                // to wire SignalR services into Wolverine itself
                // This does also call IServiceCollection.AddSignalR()
                // to register DI services for SignalR as well
                opts.UseSignalR(o =>
                {
                    // Optionally configure the SignalR HubOptions
                    // for the WolverineHub
                    o.ClientTimeoutInterval = 10.Seconds();
                });
            }
            else
            {
                // Instead of self-hosting, it's also possible to
                // use Azure SignalR. Only one of the two SignalR
                // registrations is necessary. Both register the
                // required services in DI
                opts.UseAzureSignalR(hub =>
                {
                    // Optionally configure the SignalR HubOptions
                    // for the WolverineHub
                    hub.ClientTimeoutInterval = 10.Seconds();
                }, service =>
                {
                    // And optionally configure the Azure SignalR
                    // options for the connection.
                    service.ApplicationName = "wolverine";
                    service.ConnectionString = azureSignalR;
                });
            }

            // Using explicit routing to send specific
            // messages to SignalR
            opts.Publish(x =>
            {
                // WolverineChatWebSocketMessage is a marker interface
                // for messages within this sample application that
                // is simply a convenience for message routing
                x.MessagesImplementing<WolverineChatWebSocketMessage>();
                x.ToSignalR();
            });
        });
        #endregion

        // Pings every connected browser once a second
        builder.Services.AddHostedService<Pinging>();

        #region sample_using_map_wolverine_signalrhub
        var app = builder.Build();

        // wwwroot/index.html and wwwroot/chat.js are the browser side of the chat
        app.UseDefaultFiles();
        app.UseStaticFiles();

        // This line puts the SignalR hub for Wolverine at the
        // designated route for your clients
        app.MapWolverineSignalRHub("/api/messages");

        return await app.RunJasperFxCommands(args);
        #endregion

    }
}
