using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Actors;
using Wolverine.Core.FSharpFixture.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Runtime.Handlers;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Core.FSharpTests;

/// <summary>
///     GH-7093. F# actors with <c>OnActivated</c> and <c>OnPassivating</c> methods (Wolverine.Core.FSharpFixture/Actors.fs):
///     their handlers, and the code that calls their lifecycle methods, rendered to F#, built in the fixture, and run on
///     that pre-generated F# under <see cref="TypeLoadMode.Static" />. The actors, their registry and their slots are in
///     a SQLite file, so this needs no server
/// </summary>
[Collection("CoreFSharp")]
public class actor_lifecycle_fsharp_codegen(ITestOutputHelper output)
{
    private static readonly Type[] Messages =
    [
        typeof(InstallLamp), typeof(SwitchLamp), typeof(InstallBuzzer), typeof(PressBuzzer),

        // Every host with actors handles these, and Static mode asks for all of them at startup
        typeof(StopActor), typeof(PassivateActor), typeof(PauseActor), typeof(ResumeActor), typeof(CancelActorStep),
        typeof(ControlActorReminder), typeof(PurgeActorTenant)
    ];

    /// <summary>Shared by the generation and the run on the generated F#, so both build the same chains</summary>
    private static void configureActors(WolverineOptions opts, string file)
    {
        // A SQLite file has one writer
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.UseSqlitePersistenceAndTransport($"Data Source={file}");
        opts.Discovery.DisableConventionalDiscovery().IncludeType<LampActor>().IncludeType<BuzzerActor>();
        opts.AddSagaType<LampActor>();
        opts.AddSagaType<BuzzerActor>();
        opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("fsharp_actors", 2)));
        opts.Services.AddSingleton<HouseLog>();
    }

    private static string generate()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts => configureActors(opts, "fsharp-actors.db"))
                .Build();

            var files = host.Services.GetServices<ICodeFileCollection>().SelectMany(x => x.BuildFiles()).ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            foreach (var message in Messages)
            {
                var chain = handlerGraph.ChainFor(message)
                            ?? throw new InvalidOperationException($"No handler chain was built for {message.Name}.");
                ((ICodeFile)chain).AssembleTypes(generatedAssembly);
            }

            // One file for each actor type's lifecycle methods, beside the handlers
            var lifecycles = files.Where(x => x.FileName.Contains("Lifecycle")).ToArray();
            lifecycles.Length.ShouldBe(2);
            foreach (var lifecycle in lifecycles) lifecycle.AssembleTypes(generatedAssembly);

            return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    [Fact]
    public async Task actors_with_lifecycle_methods_render_fsharp_that_compiles()
    {
        var code = generate();
        output.WriteLine(code);

        // Both code generation frames: the cast in the lifecycle handler, and the activation in an actor's own handler
        code.ShouldContain(":?> Wolverine.Core.FSharpFixture.Actors.LampActor");
        code.ShouldContain($"{nameof(ActorExecution)}.{nameof(ActorExecution.ActivateAsync)}(");

        await File.WriteAllTextAsync(FixtureBuild.PathTo("ActorsGenerated.fs"), code, TestContext.Current.CancellationToken);
        await FixtureBuild.ShouldBuildAsync(output);
    }

    [Fact]
    public async Task actors_with_lifecycle_methods_run_on_pre_generated_fsharp()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), $"fsharp_actors_{Guid.NewGuid():N}.db");

        using (var host = await Host.CreateDefaultBuilder()
                   .UseWolverine(opts =>
                   {
                       configureActors(opts, file);
                       opts.Services.AddResourceSetupOnStartup();

                       // The F# the compile gate generates, compiled into the fixture assembly
                       opts.ApplicationAssembly = Assembly.Load("Wolverine.Core.FSharpFixture");
                       opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
                   })
                   .StartAsync(cancellation))
        {
            var log = host.Services.GetRequiredService<HouseLog>();
            var registry = host.Services.GetRequiredService<IActorRegistry>();

            Task sendAsync(object message) => host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
                .SendMessageAndWaitAsync(message);

            async Task passivateAsync(string alias, Guid id, string entry)
            {
                (await registry.PassivateAsync(ActorIdentity.UriFor(alias, id), cancellation)).Outcome
                    .ShouldBe(ActorControlOutcome.Accepted);

                var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
                while (!log.Entries.Contains(entry) && DateTimeOffset.UtcNow < deadline) await Task.Delay(50, cancellation);
            }

            var lamp = Guid.NewGuid();
            await sendAsync(new InstallLamp(lamp));
            await sendAsync(new SwitchLamp(lamp));
            await sendAsync(new SwitchLamp(lamp));
            await passivateAsync("fsharp-lamp", lamp, "lamp passivating");
            await sendAsync(new SwitchLamp(lamp));

            var buzzer = Guid.NewGuid();
            await sendAsync(new InstallBuzzer(buzzer));
            await sendAsync(new PressBuzzer(buzzer));
            await passivateAsync("fsharp-buzzer", buzzer, "buzzer passivating");
            await sendAsync(new PressBuzzer(buzzer));

            log.Entries.ShouldBe([
                "lamp activated",
                "lamp switched 1 with a bulb",
                "lamp switched 2 with a bulb",
                "lamp passivating",
                "lamp activated",
                "lamp switched 3 with a bulb",
                "buzzer activated",
                "buzzer pressed 1 with a tone",
                "buzzer passivating",
                "buzzer activated",
                "buzzer pressed 2 with a tone"
            ]);

            await host.StopAsync(cancellation);
        }

        File.Delete(file);
    }
}
