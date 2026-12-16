using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Http.Diagnostics;
using WolverineWebApi.Marten;

namespace Wolverine.Http.Tests.Marten;

// GH-6671. `wolverine scaffold` writes a query endpoint as
// `public static StreamAggregate<CartItems> Get(Guid id, IDocumentSession s) => new(s, id);`. The HTTP derivation took
// the response type verbatim, so the slice read StreamAggregate`1, and the merge with the model that declared it a
// Query of CartItems raised a SourceDisagreement hotspot that nothing could clear. A Marten.AspNetCore streaming result
// of T reads T, like a [ReadModel] or [Entity] parameter of T. Host-free: the chains are built straight off the methods.
public class event_model_streamed_read_model_6671
{
    private static EventModelSliceDescriptor sliceFor(string methodName)
        => HttpEventModelSource.ForChain(HttpChain.ChainFor(typeof(StreamingEndpoints), methodName));

    [Fact]
    public void a_stream_aggregate_endpoint_reads_the_aggregate()
    {
        // GET /streaming/order/{id} => StreamAggregate<Order>
        var slice = sliceFor(nameof(StreamingEndpoints.GetOrder));

        slice.Pattern.ShouldBe(SlicePattern.Query);
        slice.ReadsFrom.Single().FullName.ShouldBe(typeof(Order).FullName);
        slice.ReadModelTypes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(nameof(StreamingEndpoints.GetOne))]
    [InlineData(nameof(StreamingEndpoints.GetApproved))]
    [InlineData(nameof(StreamingEndpoints.GetPaged))]
    [InlineData(nameof(StreamingEndpoints.GetByCursor))]
    public void every_streaming_result_reads_the_document_it_streams(string methodName)
    {
        // StreamOne<Invoice>, StreamMany<Invoice>, StreamPaged<Invoice>, StreamPagedByCursor<Invoice>
        var slice = sliceFor(methodName);

        slice.Pattern.ShouldBe(SlicePattern.Query);
        slice.ReadsFrom.Single().FullName.ShouldBe(typeof(Invoice).FullName);
    }

    [Fact]
    public void only_a_store_streaming_result_unwraps()
    {
        var chain = HttpChain.ChainFor(typeof(StreamingEndpoints), nameof(StreamingEndpoints.GetOrder));

        HttpEventModelSource.StreamedReadModelOf(chain.ResourceType!).ShouldBe(typeof(Order));
        HttpEventModelSource.StreamedReadModelOf(typeof(List<Order>)).ShouldBe(typeof(List<Order>));
        HttpEventModelSource.StreamedReadModelOf(typeof(Order)).ShouldBe(typeof(Order));
    }
}
