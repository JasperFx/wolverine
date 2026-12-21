using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Wolverine;

namespace InMemoryMediator.Shipping;

#region sample_plain_mediator_handler
public record GetShippingQuote(string PostalCode, decimal WeightInKilograms);

public record ShippingQuote(string PostalCode, decimal Price);

public static class GetShippingQuoteHandler
{
    public static ShippingQuote Handle(GetShippingQuote query)
    {
        var price = 5m + query.WeightInKilograms * 1.25m;
        return new ShippingQuote(query.PostalCode, price);
    }
}
#endregion

public static class PlainMediatorProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        #region sample_plain_mediator_program
        var builder = WebApplication.CreateBuilder(args);

        builder.Host.UseWolverine(opts =>
        {
            // This application only calls InvokeAsync(), so turn off
            // everything that's only there for asynchronous messaging
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
        });

        var app = builder.Build();

        app.MapPost("/shipping/quote", (GetShippingQuote query, IMessageBus bus)
            => bus.InvokeAsync<ShippingQuote>(query));

        // Adds Wolverine's command line tools, including "codegen write"
        return await app.RunJasperFxCommands(args);
        #endregion
    }
}
