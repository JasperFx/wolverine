using Alba;
using JasperFx;
using JasperFx.Events.EventModeling;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http.Diagnostics;

namespace Wolverine.Http.Tests;

// Event Model labels ([EventModelLabel] in JasperFx) on HTTP endpoints: the request and response types carry their
// labels through TypeDescriptor.For, and their fields through the same reflected shapes as a message handler's. A slice
// named for its route keeps the route.
//
// GH-6271: run against a real Alba host. The endpoints answer over HTTP first, then the Event Model comes from the
// Wolverine.HTTP source that the running host registered, not from a chain built by hand.
public class event_model_labels_over_http : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.ServiceName = "labelled-claims";
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(event_model_labels_over_http).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the labelled claim endpoints",
                    type => type != typeof(LabelledClaimEndpoints)))));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    private async Task<EventModelDescriptor> describeAsync()
    {
        var source = _host.Services.GetServices<IEventModelDefinitionSource>().OfType<HttpEventModelSource>().Single();
        var model = await source.TryCreateAsync(_host.Services, TestContext.Current.CancellationToken);
        model.ShouldNotBeNull();
        return model;
    }

    [Fact]
    public async Task a_labelled_request_type_heads_its_slice_and_its_card()
    {
        var claimId = Guid.NewGuid();
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new FileClaim(claimId, "Hagelschaden")).ToUrl("/claims/file");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsJsonAsync<ClaimReceipt>())!.ClaimId.ShouldBe(claimId);

        var model = await describeAsync();
        var slice = model.Slices.Single(x => x.Name == nameof(FileClaim));

        slice.Label.ShouldBe("Schaden einreichen");
        slice.Elements.Single(x => x.Kind == EventModelElementKind.Command).Label.ShouldBe("Schaden einreichen");
    }

    [Fact]
    public async Task the_request_and_response_types_carry_their_type_and_field_labels_into_the_shapes()
    {
        await _host.Scenario(x =>
        {
            x.Post.Json(new FileClaim(Guid.NewGuid(), "Sturmschaden")).ToUrl("/claims/file");
            x.StatusCodeShouldBeOk();
        });

        var model = await describeAsync();

        var request = model.Shapes.Single(x => x.Type.Name == nameof(FileClaim));
        request.Type.Label.ShouldBe("Schaden einreichen");
        request.Fields.Select(x => (x.Name, x.Label)).ShouldBe([
            (nameof(FileClaim.ClaimId), "Schadennummer"), (nameof(FileClaim.Description), null)
        ]);

        var response = model.Shapes.Single(x => x.Type.Name == nameof(ClaimReceipt));
        response.Type.Label.ShouldBe("Eingangsbestätigung");
        response.Find(nameof(ClaimReceipt.ReceivedAt))!.Label.ShouldBe("Eingegangen am");
    }

    [Fact]
    public async Task a_slice_named_for_its_route_keeps_the_route_and_shows_what_it_reads_by_its_label()
    {
        var claimId = Guid.NewGuid();
        var result = await _host.GetAsJson<ClaimReceipt>($"/claims/{claimId}/receipt");
        result!.ClaimId.ShouldBe(claimId);

        var model = await describeAsync();
        var slice = model.Slices.Single(x => x.Name == "GET /claims/{claimId}/receipt");

        slice.Label.ShouldBeNull();

        // GH-4975: a GET is a query that reads its response's type
        slice.ReadsFrom.ShouldHaveSingleItem().Label.ShouldBe("Eingangsbestätigung");
        var cards = slice.Elements.Where(x => x.Type?.Name == nameof(ClaimReceipt)).ToList();
        cards.ShouldNotBeEmpty();
        cards.ShouldAllBe(x => x.Label == "Eingangsbestätigung");
    }
}

[EventModelLabel("Schaden einreichen")]
public record FileClaim([EventModelLabel("Schadennummer")] Guid ClaimId, string Description);

[EventModelLabel("Eingangsbestätigung")]
public record ClaimReceipt(Guid ClaimId, [EventModelLabel("Eingegangen am")] DateTimeOffset ReceivedAt);

public class LabelledClaimEndpoints
{
    [WolverinePost("/claims/file")]
    public ClaimReceipt File(FileClaim command) => new(command.ClaimId, DateTimeOffset.UtcNow);

    [WolverineGet("/claims/{claimId}/receipt")]
    public ClaimReceipt Receipt(Guid claimId) => new(claimId, DateTimeOffset.UtcNow);
}
