using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrderChainWithGrpc.Contracts;
using ProtoBuf.Grpc.Server;
using Wolverine.Grpc.Client;
using Wolverine.Grpc;
using Wolverine;

namespace OrderChainWithGrpc.OrderServer;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class OrderServerProgram
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // The plain HTTP/2 endpoint gRPC needs (no dev certificate) is in appsettings.json, under Kestrel
        builder.Host.UseWolverine(opts =>
        {
            // A distinct service name, so the two servers' log lines are easy to tell apart
            opts.ServiceName = "OrderServer";
        });

        builder.Services.AddCodeFirstGrpc();

        // The external caller names its tenant in a 'tenant-id' header. Wolverine puts it on this server's message
        // context, and the typed client below carries it on to the InventoryServer
        builder.Services.AddWolverineGrpc(grpc => grpc.TenantId.IsRequestHeaderValue("tenant-id"));

        #region sample_order_chain_add_wolverine_grpc_client
        // The one new registration line compared to a normal Wolverine gRPC server. Wolverine resolves
        // IInventoryService into any handler (like PlaceOrderHandler) that asks for it, routes the call
        // through the typed gRPC client, and stamps envelope headers automatically. No GrpcChannel, no
        // Metadata wiring, no custom interceptors.
        builder.Services.AddWolverineGrpcClient<IInventoryService>(o =>
        {
            // http://localhost:5007 in appsettings.json
            o.Address = new Uri(builder.Configuration["InventoryServer:Url"]!);
        });
        #endregion

        var app = builder.Build();
        app.UseRouting();

        // Finds OrderGrpcService by its 'GrpcService' suffix
        app.MapWolverineGrpcServices();

        return await app.RunJasperFxCommands(args);

    }
}
