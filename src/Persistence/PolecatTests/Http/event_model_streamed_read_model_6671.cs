using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Http;
using Wolverine.Http.Diagnostics;

namespace PolecatTests.Http;

// GH-6671: Polecat.AspNetCore's StreamAggregate<T> (and its StreamOne<T>, StreamMany<T> and StreamPaged<T>) read T on the
// derived Event Model, not the wrapper, so a query slice the scaffold wrote agrees with the model that declared it. The
// twin of Wolverine.Http.Tests.Marten.event_model_streamed_read_model_6671. Host-free: the chains are built straight off
// the GH-6581 endpoints.
public class event_model_streamed_read_model_6671
{
    private static EventModelSliceDescriptor sliceFor(string methodName)
        => HttpEventModelSource.ForChain(HttpChain.ChainFor(typeof(PolecatStreamingEndpoints), methodName));

    [Fact]
    public void a_stream_aggregate_endpoint_reads_the_aggregate()
    {
        var slice = sliceFor(nameof(PolecatStreamingEndpoints.GetTally));

        slice.Pattern.ShouldBe(SlicePattern.Query);
        slice.ReadsFrom.Single().FullName.ShouldBe(typeof(PcStreamedTally).FullName);
        slice.ReadModelTypes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(nameof(PolecatStreamingEndpoints.GetInvoice))]
    [InlineData(nameof(PolecatStreamingEndpoints.GetApproved))]
    [InlineData(nameof(PolecatStreamingEndpoints.GetPaged))]
    public void every_streaming_result_reads_the_document_it_streams(string methodName)
    {
        var slice = sliceFor(methodName);

        slice.Pattern.ShouldBe(SlicePattern.Query);
        slice.ReadsFrom.Single().FullName.ShouldBe(typeof(PcStreamedInvoice).FullName);
    }
}
