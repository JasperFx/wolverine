using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Xunit;

namespace CoreTests.Runtime.Handlers;

/// <summary>
/// GH-6323. Text the generated handler embeds between quotes has to come out as an escaped string literal.
/// SourceWriter turns every backtick into a double quote, and a quote or a backslash ends or escapes a
/// hand-written literal, so an envelope header name or an [Audit] heading holding any of them produced a
/// handler that did not compile.
/// </summary>
public class text_embedded_in_generated_handlers_6323 : IAsyncLifetime
{
    public const string HeaderNeedingEscapes = "x-tick`d \"quoted\" C:\\path";
    public const string HeadingNeedingEscapes = "Say \"hi\" from C:\\path`d";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<EnvelopeHeaderEmbedHandler>()
                    .IncludeType<AuditHeadingEmbedHandler>();

                // Puts the [Audit] heading into the generated log template
                opts.Policies.LogMessageStarting(LogLevel.Debug);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task string_envelope_header_whose_name_needs_escaping()
    {
        var options = new DeliveryOptions().WithHeader(HeaderNeedingEscapes, "hello");

        var answer = await _host.MessageBus().InvokeAsync<string>(new ReadStringHeader(), options, TestContext.Current.CancellationToken);

        answer.ShouldBe("hello");
    }

    [Fact]
    public async Task parsed_envelope_header_whose_name_needs_escaping()
    {
        var options = new DeliveryOptions().WithHeader(HeaderNeedingEscapes, "42");

        var answer = await _host.MessageBus().InvokeAsync<string>(new ReadIntHeader(), options, TestContext.Current.CancellationToken);

        answer.ShouldBe("42");
    }

    [Fact]
    public async Task audit_heading_that_needs_escaping()
    {
        var answer = await _host.MessageBus().InvokeAsync<string>(new AuditedWithHeading("abc"), TestContext.Current.CancellationToken);

        answer.ShouldBe("abc");
    }
}

public record ReadStringHeader;

public record ReadIntHeader;

public record AuditedWithHeading([property: Audit(text_embedded_in_generated_handlers_6323.HeadingNeedingEscapes)] string Name);

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class EnvelopeHeaderEmbedHandler
{
    public string Handle(ReadStringHeader message,
        [EnvelopeHeaderProbe(text_embedded_in_generated_handlers_6323.HeaderNeedingEscapes)] string? value)
        => value ?? "none";

    public string Handle(ReadIntHeader message,
        [EnvelopeHeaderProbe(text_embedded_in_generated_handlers_6323.HeaderNeedingEscapes)] int value)
        => value.ToString();
}

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class AuditHeadingEmbedHandler
{
    public string Handle(AuditedWithHeading message) => message.Name;
}

/// <summary>
/// Binds a handler parameter to an envelope header through <see cref="IChain.TryFindVariable" />.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public class EnvelopeHeaderProbeAttribute : WolverineParameterAttribute
{
    public EnvelopeHeaderProbeAttribute(string header)
    {
        FromHeader = header;
    }

    public override Variable Modify(IChain chain, ParameterInfo parameter, IServiceContainer container,
        GenerationRules rules)
    {
        chain.TryFindVariable(ArgumentName, ValueSource, parameter.ParameterType, out var variable).ShouldBeTrue();
        return variable;
    }
}

/// <summary>
/// GH-6323. A generic saga's FullName holds a backtick. The saga type tag embeds it as an escaped literal, so the
/// generated C# for its start and continue chains has to compile and run.
/// </summary>
public class generic_saga_type_tag_6323
{
    [Fact]
    public async Task generic_saga_starts_and_continues()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<GenericEmbedSaga<StartGenericEmbed>>();
            }).StartAsync(TestContext.Current.CancellationToken);

        var id = Guid.NewGuid().ToString();
        await host.MessageBus().InvokeAsync(new StartGenericEmbed(id), TestContext.Current.CancellationToken);
        await host.MessageBus().InvokeAsync(new ContinueGenericEmbed(id), TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record StartGenericEmbed(string Id);

public record ContinueGenericEmbed(string Id);

// Hidden from conventional discovery so it cannot leak into every other host in this assembly
[WolverineIgnore]
public class GenericEmbedSaga<T> : Saga
{
    public string? Id { get; set; }

    public static GenericEmbedSaga<T> Start(StartGenericEmbed command) => new() { Id = command.Id };

    public void Handle(ContinueGenericEmbed command) => MarkCompleted();
}
