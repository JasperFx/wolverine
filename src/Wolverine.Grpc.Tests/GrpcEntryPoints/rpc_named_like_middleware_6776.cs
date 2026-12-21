using System.ServiceModel;
using Grpc.Core;
using JasperFx;
using ProtoBuf.Grpc;
using Shouldly;
using Wolverine.Grpc.Tests.GrpcEntryPoints.Generated;
using Wolverine.Grpc.Tests.HandWrittenChain;
using Xunit;

namespace Wolverine.Grpc.Tests.GrpcEntryPoints;

// GH-6776. An RPC method whose name is a middleware convention (Authorize, Validate, Load, After, ...) is an RPC, never
// before or after middleware of its service. It used to be woven in front of every RPC in the service, its own included,
// as GH-6773 was for HTTP endpoints
public class rpc_named_like_middleware_6776
{
    [Fact]
    public void proto_first_rpc_methods_are_not_middleware_of_their_service()
    {
        var graph = new GrpcGraph(new WolverineOptions(), ServiceContainer.Empty());
        var chain = new GrpcServiceChain(typeof(EntryPointsRpcStub), graph);

        chain.DiscoveredBefores.Select(x => x.Name).ShouldBe(new[] { nameof(EntryPointsRpcStub.Before) });
        chain.DiscoveredAfters.ShouldBeEmpty();
    }

    [Fact]
    public void hand_written_rpc_methods_are_not_middleware_of_their_service()
    {
        var chain = new HandWrittenGrpcServiceChain(typeof(EntryPointsHandWrittenService));

        chain.DiscoveredBefores.Select(x => x.Name).ShouldBe(new[] { nameof(EntryPointsHandWrittenService.Before) });
        chain.DiscoveredAfters.ShouldBeEmpty();
    }

    // Not [WolverineGrpcService]: built directly above, so no host scanning this assembly picks it up
    internal abstract class EntryPointsRpcStub : EntryPointsTest.EntryPointsTestBase
    {
        // Still a before method of the service
        public static void Before(EntryPointRequest request)
        {
        }
    }
}

[ServiceContract]
public interface IEntryPointsHandWrittenService
{
    Task<HandWrittenTestReply> Authorize(HandWrittenTestRequest request, CallContext context = default);

    Task<HandWrittenTestReply> Load(HandWrittenTestRequest request, CallContext context = default);

    Task<HandWrittenTestReply> After(HandWrittenTestRequest request, CallContext context = default);
}

// No "GrpcService" suffix and no [WolverineGrpcService]: built directly by the test above, never discovered
public class EntryPointsHandWrittenService : IEntryPointsHandWrittenService
{
    // Still a before method of the service
    public static Status? Before(HandWrittenTestRequest request) => null;

    public Task<HandWrittenTestReply> Authorize(HandWrittenTestRequest request, CallContext context = default)
        => Task.FromResult(new HandWrittenTestReply { Echo = "authorized" });

    public Task<HandWrittenTestReply> Load(HandWrittenTestRequest request, CallContext context = default)
        => Task.FromResult(new HandWrittenTestReply { Echo = "loaded" });

    public Task<HandWrittenTestReply> After(HandWrittenTestRequest request, CallContext context = default)
        => Task.FromResult(new HandWrittenTestReply { Echo = "after" });
}
