using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Compilation;

/// <summary>
///     GH-6036. A handler chain whose generated code does not compile must fail with the compiler's own
///     error every time it is asked for, and must leave every other lazily compiled chain in the host alone.
/// </summary>
/// <remarks>
///     The shape that reproduced it: a frame the chain owns resolves a variable that an
///     <see cref="IVariableSource" /> builds a frame for (a document store's session, here
///     <see cref="ThingFromSource" />). JasperFx resolves a frame's variables once and links frames through
///     <c>Next</c> once, so the second attempt at the same chain pulled the already-arranged source frame back in
///     and died with "Frame chain is being re-arranged" instead of the real compile error.
/// </remarks>
public class failed_compile_does_not_poison_later_chains_6036 : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<BrokenCodegenHandler>()
                    .IncludeType<FineCodegenHandler>();

                opts.CodeGeneration.Sources.Add(new ThingFromSourceVariableSource());
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private static void shouldBeTheRealCompileError(Exception exception)
    {
        exception.Message.ShouldContain("Compilation failures!");
        exception.Message.ShouldContain(UncompilableFrame.Nonsense);
        exception.Message.ShouldNotContain("re-arranged");
    }

    /// <summary>
    ///     The listener path: the executor is built when the first envelope arrives, and a failure there sends the
    ///     envelope to the dead letter queue (GH-4151), so the next envelope of that type asks for the handler again
    /// </summary>
    private async Task<Exception> listenerFailureOf(object message)
    {
        var session = await theHost.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .PublishMessageAndWaitAsync(message);

        return session.AllExceptions().ShouldHaveSingleItem();
    }

    /// <summary>
    ///     The invoke path, which has always remembered its failure in a <see cref="NoHandlerExecutor" />
    /// </summary>
    private async Task<Exception> invokeFailureOf(object message)
    {
        return await Should.ThrowAsync<Exception>(() =>
            theHost.MessageBus().InvokeAsync(message, TestContext.Current.CancellationToken));
    }

    private async Task handleFineMessageThroughListener()
    {
        var before = FineCodegenHandler.Handled;
        await theHost.TrackActivity().PublishMessageAndWaitAsync(new FineCodegenMessage());
        FineCodegenHandler.Handled.ShouldBe(before + 1);
    }

    [Fact]
    public async Task every_envelope_of_the_failed_chain_fails_with_the_real_error()
    {
        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));
        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));
        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));
    }

    [Fact]
    public async Task invoking_the_failed_chain_again_fails_with_the_real_error()
    {
        shouldBeTheRealCompileError(await invokeFailureOf(new BrokenCodegenMessage()));
        shouldBeTheRealCompileError(await invokeFailureOf(new BrokenCodegenMessage()));
    }

    [Fact]
    public async Task a_failed_listener_compile_then_an_invoke_reports_the_real_error()
    {
        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));
        shouldBeTheRealCompileError(await invokeFailureOf(new BrokenCodegenMessage()));
        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));
    }

    [Fact]
    public async Task another_chain_compiles_and_runs_after_one_fails_to_compile()
    {
        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));

        await handleFineMessageThroughListener();
        await theHost.MessageBus().InvokeAsync(new FineCodegenMessage(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_chain_that_fails_to_compile_does_not_stop_a_chain_compiled_before_it()
    {
        await handleFineMessageThroughListener();

        shouldBeTheRealCompileError(await listenerFailureOf(new BrokenCodegenMessage()));

        await handleFineMessageThroughListener();
    }
}

public record BrokenCodegenMessage;

public record FineCodegenMessage;

public class ThingFromSource;

/// <summary>
///     Stands in for a document store's session source: builds a new frame for every chain that asks
/// </summary>
public class ThingFromSourceVariableSource : IVariableSource
{
    public bool Matches(Type type) => type == typeof(ThingFromSource);

    public Variable Create(Type type) => new BuildThingFromSourceFrame().Thing;
}

public class BuildThingFromSourceFrame : SyncFrame
{
    public BuildThingFromSourceFrame()
    {
        Thing = new Variable(typeof(ThingFromSource), this);
    }

    public Variable Thing { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"var {Thing.Usage} = new {typeof(ThingFromSource).FullNameInCode()}();");
        Next?.GenerateCode(method, writer);
    }
}

/// <summary>
///     Puts a frame on the chain whose generated code is not C#, so the chain's compile fails at the Roslyn
///     stage, after every frame has been resolved and arranged
/// </summary>
public class EmitsCodeThatCannotCompileAttribute : ModifyChainAttribute
{
    public override void Modify(IChain chain, GenerationRules rules, IServiceContainer container)
    {
        chain.Middleware.Add(new UncompilableFrame());
    }
}

public class UncompilableFrame : SyncFrame
{
    public const string Nonsense = "this_is_not_valid_csharp_6036";
    private Variable _thing = null!;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _thing = chain.FindVariable(typeof(ThingFromSource));
        yield return _thing;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"{Nonsense} {Nonsense} = {_thing.Usage};");
        Next?.GenerateCode(method, writer);
    }
}

// Not discovered conventionally: any host that compiles every chain in this assembly would otherwise fail
[WolverineIgnore]
public class BrokenCodegenHandler
{
    [EmitsCodeThatCannotCompile]
    public void Handle(BrokenCodegenMessage message)
    {
    }
}

[WolverineIgnore]
public class FineCodegenHandler
{
    public static int Handled;

    public void Handle(FineCodegenMessage message)
    {
        Handled++;
    }
}
