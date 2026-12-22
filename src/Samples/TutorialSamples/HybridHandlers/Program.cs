using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.RabbitMQ;

namespace HybridHandlers;

public static class HybridHandlersProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        #region sample_hybrid_program
        var builder = WebApplication.CreateBuilder(args);

        builder.Host.UseWolverine(opts =>
        {
            opts.UseRabbitMqUsingNamedConnection("rabbitmq").AutoProvision();

            // The warehouse system sends its commands to this queue
            opts.ListenToRabbitQueue("order-commands");

            // And this application tells the warehouse about a refused cancellation on this one
            opts.PublishMessage<CancellationRejected>().ToRabbitQueue("order-rejections");

            opts.Policies.AutoApplyTransactions();
        });

        builder.Services.AddMarten(opts =>
        {
            opts.Connection(builder.Configuration.GetConnectionString("postgres")!);
        }).IntegrateWithWolverine();

        builder.Services.AddResourceSetupOnStartup();
        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);
        #endregion
    }

    public static void ErrorHandling(WolverineOptions opts)
    {
        #region sample_hybrid_error_handling
        opts.Policies.OnException<NpgsqlException>()
            // Both HTTP requests and messages are retried right away
            .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())

            // Messages only. An HTTP client can't wait this long
            .Then.ScheduleRetry(1.Minutes(), 5.Minutes());
        #endregion
    }

    public static void RegisterMiddleware(WebApplicationBuilder builder, WebApplication app)
    {
        #region sample_hybrid_middleware_policies
        // Message handlers only
        builder.Host.UseWolverine(opts =>
        {
            opts.Policies.AddMiddleware<MessageAuditMiddleware>();
        });

        // HTTP endpoints only
        app.MapWolverineEndpoints(opts =>
        {
            opts.AddMiddleware<RequestAuditMiddleware>();
        });
        #endregion
    }
}

#region sample_hybrid_middleware_attribute
public static class ArchiveOrderHandler
{
    [Middleware(typeof(OriginLoggingMiddleware))]
    [WolverinePost("/orders/archive")]
    public static void Handle(ArchiveOrder command)
    {
        // archive the order
    }
}
#endregion

public record ArchiveOrder(Guid OrderId);

#region sample_hybrid_middleware_attribute_scoping
public static class RefundOrderHandler
{
    // RemoteAddressMiddleware needs an HttpContext, so it's only
    // applied to the HTTP endpoint and left out of the message handler
    [Middleware(typeof(RemoteAddressMiddleware), Scoping = MiddlewareScoping.HttpEndpoints)]
    [WolverinePost("/orders/refund")]
    public static void Handle(RefundOrder command)
    {
        // refund the order
    }
}
#endregion

public record RefundOrder(Guid OrderId);

public static class RemoteAddressMiddleware
{
    public static int Calls;
    public static void Before(Microsoft.AspNetCore.Http.HttpContext context) => Calls++;
}

public class MessageAuditMiddleware
{
    public static int Calls;
    public void Before(Envelope envelope) => Calls++;
}

public class RequestAuditMiddleware
{
    public static int Calls;
    public void Before(Microsoft.AspNetCore.Http.HttpContext context) => Calls++;
}
