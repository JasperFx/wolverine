using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
/// GH-6317. A required logical deduplication id that never arrived throws with the chain's description, which
/// the generated handler embeds as a string literal. Under Separated a chain's description carries the handler
/// method's CLR signature, where a generic type is written with a backtick; SourceWriter turns every backtick
/// into a double quote, so the literal ended early and the handler did not compile.
/// </summary>
public class missing_deduplication_id_description_6317 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated;

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<FirstSeparatedProbeHandler>()
                    .IncludeType<SecondSeparatedProbeHandler>();

                opts.Policies.RequireDeduplicationId(
                    chain => chain.MessageType == typeof(SeparatedProbeMessage),
                    new DeduplicationRequirement());
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private HandlerGraph theGraph => _host.GetRuntime().Handlers;

    [Fact]
    public async Task separated_chains_with_generic_signatures_compile_and_throw_their_own_description()
    {
        var chains = theGraph.ChainFor<SeparatedProbeMessage>()!.ByEndpoint;
        chains.Count.ShouldBe(2);

        foreach (var chain in chains)
        {
            // The precondition for this bug: the description holds the CLR form of a generic type
            chain.Description.ShouldContain("`");

            theGraph.HandlerFor(typeof(SeparatedProbeMessage), chain.Endpoints.Single()).ShouldNotBeNull();
        }

        var session = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new SeparatedProbeMessage(Guid.NewGuid()));

        var messages = session.AllExceptions().OfType<MissingDeduplicationIdException>()
            .Select(x => x.Message).ToArray();

        foreach (var chain in chains)
        {
            // The exception wraps the description in a sentence of its own
            messages.ShouldContain(x => x.Contains($" was not supplied for {chain.Description}. "));
        }
    }
}

public record SeparatedProbeMessage(Guid Id);

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class FirstSeparatedProbeHandler
{
    public (IReadOnlyList<object>, OutgoingMessages) Handle(SeparatedProbeMessage message,
        ILogger<SeparatedProbeMessage> logger) => ([], new OutgoingMessages());
}

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class SecondSeparatedProbeHandler
{
    public (IReadOnlyList<object>, OutgoingMessages) Handle(SeparatedProbeMessage message,
        ILogger<SeparatedProbeMessage> logger) => ([], new OutgoingMessages());
}
