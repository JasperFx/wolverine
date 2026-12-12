using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc;
using Shouldly;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.Grpc.Tests.Deduplication;

/// <summary>
///     GH-5831. A <c>[Deduplicated]</c> gRPC method counts how each call ended on
///     <c>wolverine.grpc.deduplication.outcomes</c>, as message handlers and HTTP endpoints already do on their own
///     counters, so a service exposing one operation over HTTP and gRPC doesn't undercount its duplicates.
/// </summary>
[Collection(GrpcDeduplicationTestsCollection.Name)]
public class grpc_deduplication_outcomes_5831
{
    private static CallContext WithKey(string? key)
    {
        if (key == null) return new CallContext();
        return new CallContext(new CallOptions(new Metadata { { "idempotency-key", key } }));
    }

    [Fact]
    public async Task a_kept_claim_and_a_refused_duplicate_are_each_counted_once()
    {
        await using var host = await DeduplicationGrpcHost.StartAsync(opts => opts.ServiceName = "grpc-outcomes");
        using var outcomes = new GrpcOutcomeListener(host.Services);
        var client = host.CreateClient<IDeduplicatedEchoService>();

        await client.Echo(new DedupEchoRequest { Name = "first" }, WithKey("order-5831"));
        await Should.ThrowAsync<RpcException>(async () =>
            await client.Echo(new DedupEchoRequest { Name = "second" }, WithKey("order-5831")));

        outcomes.All.Select(x => x.Outcome).ShouldBe(["claimed", "duplicate"]);

        // GH-6448: capitalized like every other Wolverine unit
        outcomes.Unit.ShouldBe("Calls");

        foreach (var outcome in outcomes.All)
        {
            // The gRPC names a client calls, from ServerCallContext.Method, not a .NET type name
            outcome.Service.ShouldNotBeNull().ShouldEndWith("DeduplicatedEchoService");
            outcome.Method.ShouldBe("Echo");
            outcome.Source.ShouldBe("grpc-outcomes");
        }
    }

    [Fact]
    public async Task a_failed_call_gives_its_claim_back_and_is_not_counted()
    {
        await using var host = await DeduplicationGrpcHost.StartAsync();
        using var outcomes = new GrpcOutcomeListener(host.Services);
        var client = host.CreateClient<IDeduplicatedEchoService>();

        await Should.ThrowAsync<RpcException>(async () =>
            await client.Echo(new DedupEchoRequest { Name = DedupEchoHandler.FailingName }, WithKey("order-fails")));

        host.Deduplicator.Releases.ShouldBe(["order-fails"]);
        outcomes.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task calls_without_a_key_and_unguarded_methods_count_nothing()
    {
        await using var host = await DeduplicationGrpcHost.StartAsync();
        using var outcomes = new GrpcOutcomeListener(host.Services);
        var client = host.CreateClient<IDeduplicatedEchoService>();

        await client.EchoOptional(new DedupEchoRequest { Name = "no key" }, WithKey(null));
        await client.EchoUnguarded(new DedupEchoRequest { Name = "unguarded" }, WithKey("order-unguarded"));

        outcomes.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_generated_code_records_both_outcomes_on_each_deduplicated_method()
    {
        await using var host = await DeduplicationGrpcHost.StartAsync();

        var chain = host.Services.GetRequiredService<GrpcGraph>().CodeFirstChains
            .Single(c => c.ServiceContractType == typeof(IDeduplicatedEchoService));
        var source = chain.SourceCode.ShouldNotBeNull();

        // Echo and EchoOptional, not EchoUnguarded
        (source.Split("DeduplicatedExecutionOutcome.Claimed").Length - 1).ShouldBe(2);
        (source.Split("DeduplicatedExecutionOutcome.Duplicate").Length - 1).ShouldBe(2);
    }

    [Theory]
    [InlineData("/greet.Greeter/SayHello", "greet.Greeter", "SayHello")]
    [InlineData("/Greeter/SayHello", "Greeter", "SayHello")]
    [InlineData("SayHello", null, "SayHello")]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    public void splitting_the_full_method_name(string? fullMethod, string? service, string? method)
    {
        GrpcDeduplicationOutcomes.SplitMethod(fullMethod).ShouldBe((service, method));
    }

    private sealed class GrpcOutcomeListener : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly ConcurrentQueue<GrpcOutcome> _measurements = new();

        public string? Unit { get; private set; }

        public GrpcOutcomeListener(IServiceProvider services)
        {
            var meter = services.GetRequiredService<IWolverineRuntime>().Meter;

            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, meter) &&
                        instrument.Name == MetricsConstants.GrpcDeduplicationOutcomes)
                    {
                        Unit = instrument.Unit;
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };

            _listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
            {
                var measured = new Dictionary<string, object?>();
                foreach (var tag in tags) measured[tag.Key] = tag.Value;

                for (var i = 0; i < value; i++)
                {
                    _measurements.Enqueue(new GrpcOutcome(
                        (string?)measured.GetValueOrDefault(MetricsConstants.DeduplicationOutcomeKey),
                        (string?)measured.GetValueOrDefault(MetricsConstants.RpcServiceKey),
                        (string?)measured.GetValueOrDefault(MetricsConstants.RpcMethodKey),
                        (string?)measured.GetValueOrDefault(MetricsConstants.SourceKey)));
                }
            });

            _listener.Start();
        }

        public IReadOnlyList<GrpcOutcome> All => _measurements.ToArray();

        public void Dispose() => _listener.Dispose();
    }

    private sealed record GrpcOutcome(string? Outcome, string? Service, string? Method, string? Source);
}
