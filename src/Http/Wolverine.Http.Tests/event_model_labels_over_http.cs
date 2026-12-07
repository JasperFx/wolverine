using JasperFx;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Http.Diagnostics;

namespace Wolverine.Http.Tests;

// Event Model labels ([EventModelLabel] in JasperFx) on HTTP endpoints: the request and response types carry their
// labels through TypeDescriptor.For, and their fields through the same reflected shapes as a message handler's. A slice
// named for its route keeps the route.
public class event_model_labels_over_http
{
    [Fact]
    public void a_labelled_request_type_heads_its_slice_and_its_card()
    {
        var slice = HttpEventModelSource.ForChain(HttpChain.ChainFor<LabelledClaimEndpoints>(x => x.File(null!)));

        slice.Name.ShouldBe(nameof(FileClaim));
        slice.Label.ShouldBe("Schaden einreichen");
        slice.Elements.Single(x => x.Kind == EventModelElementKind.Command).Label.ShouldBe("Schaden einreichen");
    }

    [Fact]
    public void the_request_and_response_types_carry_their_type_and_field_labels_into_the_shapes()
    {
        var model = HttpEventModelSource.Describe("claims", [HttpChain.ChainFor<LabelledClaimEndpoints>(x => x.File(null!))]);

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
    public void a_slice_named_for_its_route_keeps_the_route_and_shows_what_it_reads_by_its_label()
    {
        var slice = HttpEventModelSource.ForChain(HttpChain.ChainFor<LabelledClaimEndpoints>(x => x.Receipt(Guid.Empty)));

        slice.Name.ShouldBe("GET /claims/{claimId}/receipt");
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
