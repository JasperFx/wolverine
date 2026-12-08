using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
/// GH-6317. A required logical deduplication id that never arrived throws with the chain's description, which
/// the generated handler embeds as a string literal. SourceWriter turns every backtick into a double quote, so
/// a description holding a backtick ended the literal early and the handler did not compile.
/// </summary>
/// <remarks>
/// In 6.x a separated chain's description carried the handler method's CLR signature, and a generic type put a
/// backtick in it. Wolverine 7 describes a separated chain by handler type in C# syntax, so the description
/// with a backtick, quote and backslash is set by a policy instead.
/// </remarks>
public class missing_deduplication_id_description_6317 : IAsyncLifetime
{
    public const string DescriptionNeedingEscapes =
        "Probe for ILogger`1[T] with a \"quoted\" name and a C:\\path";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<FirstSeparatedProbeHandler>()
                    .IncludeType<SecondSeparatedProbeHandler>()
                    .IncludeType<DescribedProbeHandler>();

                opts.Policies.RequireDeduplicationId(
                    chain => chain.MessageType == typeof(SeparatedProbeMessage) ||
                             chain.MessageType == typeof(DescribedProbeMessage),
                    new DeduplicationRequirement());

                opts.Policies.Add(new DescribeProbeChain());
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
        var chains = theGraph.Chains.Where(x => x.MessageType == typeof(SeparatedProbeMessage)).ToArray();
        chains.Length.ShouldBe(2);

        foreach (var chain in chains)
        {
            theGraph.HandlerForChain(chain).ShouldNotBeNull();
        }

        var session = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new SeparatedProbeMessage(Guid.NewGuid()));

        var messages = session.AllExceptions().OfType<MissingDeduplicationIdException>()
            .Select(x => x.Message).ToArray();

        foreach (var chain in chains)
        {
            messages.ShouldContain(x => x.Contains(namingTheChain(chain.Description)));
        }
    }

    [Fact]
    public async Task a_description_with_a_backtick_quote_and_backslash_reaches_the_exception_verbatim()
    {
        var chain = theGraph.Chains.Single(x => x.MessageType == typeof(DescribedProbeMessage));
        chain.Description.ShouldBe(DescriptionNeedingEscapes);

        theGraph.HandlerForChain(chain).ShouldNotBeNull();

        var session = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new DescribedProbeMessage(Guid.NewGuid()));

        var exceptions = session.AllExceptions().OfType<MissingDeduplicationIdException>().ToArray();
        exceptions.ShouldNotBeEmpty();
        exceptions.ShouldAllBe(x => x.Message.Contains(namingTheChain(DescriptionNeedingEscapes)));
    }

    // The exception wraps the description in a sentence of its own
    private static string namingTheChain(string description) => $" was not supplied for {description}. ";
}

public record SeparatedProbeMessage(Guid Id);

public record DescribedProbeMessage(Guid Id);

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class FirstSeparatedProbeHandler
{
    public IReadOnlyList<object> Handle(SeparatedProbeMessage message, ILogger<SeparatedProbeMessage> logger) => [];
}

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class SecondSeparatedProbeHandler
{
    public IReadOnlyList<object> Handle(SeparatedProbeMessage message, ILogger<SeparatedProbeMessage> logger) => [];
}

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class DescribedProbeHandler
{
    public void Handle(DescribedProbeMessage message)
    {
    }
}

// Deduplication frames are woven at code generation, after the handler policies, so they read this description
public class DescribeProbeChain : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(x => x.MessageType == typeof(DescribedProbeMessage)))
        {
            chain.OverrideDescription(missing_deduplication_id_description_6317.DescriptionNeedingEscapes);
        }
    }
}
