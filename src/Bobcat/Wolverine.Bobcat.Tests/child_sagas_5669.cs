using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;

namespace Wolverine.Bobcat.Tests;

// GH-5669: parent and child sagas told with the saga steps. GivenSaga arranges a parent and its children, links included,
// so a spec can start from the middle of a workflow

public record StartBuild(Guid Id, Guid[] Stages);

public record StartStage(Guid Id);

public record PassStage(Guid Id);

public record FailStage(Guid Id, string Why);

public record AbortBuild(Guid Id);

public record BuildFinished(Guid Id, int Passed, int Failed);

[WolverineIgnore]
public class Build : Saga
{
    public Guid Id { get; set; }
    public int Passed { get; set; }
    public int Failed { get; set; }

    public static (Build, OutgoingMessages) Start(StartBuild command)
    {
        var build = new Build { Id = command.Id };
        var stages = new OutgoingMessages();
        stages.AddRange(command.Stages.Select(x => build.StartChild<Stage>(new StartStage(x))));
        return (build, stages);
    }

    public BuildFinished? Handle(ChildSagaCompleted<Stage> stage)
    {
        Passed++;
        return finishWhenAllAreBack();
    }

    public BuildFinished? Handle(ChildSagaFailed<Stage> stage)
    {
        Failed++;
        return finishWhenAllAreBack();
    }

    // Completing with stages still running cancels them
    public void Handle(AbortBuild _) => MarkCompleted();

    private BuildFinished? finishWhenAllAreBack()
    {
        if (HasRunningChildren()) return null;

        MarkCompleted();
        return new BuildFinished(Id, Passed, Failed);
    }
}

[WolverineIgnore]
public class Stage : Saga
{
    public Guid Id { get; set; }

    public static Stage Start(StartStage command) => new() { Id = command.Id };

    public void Handle(PassStage _) => MarkCompleted();

    public void Handle(FailStage command) => MarkFailed(command.Why);
}

[WolverineIgnore]
public static class BuildFinishedHandler
{
    public static void Handle(BuildFinished finished)
    {
    }
}

public class BuildHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(Build))
                    .IncludeType(typeof(Stage))
                    .IncludeType(typeof(BuildFinishedHandler));
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

[CollectionDefinition(nameof(BuildCollection))]
public class BuildCollection : ICollectionFixture<BuildHost>;

[Collection(nameof(BuildCollection))]
public class child_sagas_5669(BuildHost app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task a_build_starts_a_stage_saga_for_every_stage()
    {
        var theBuild = Guid.NewGuid();
        var firstStage = Guid.NewGuid();
        var secondStage = Guid.NewGuid();

        await WhenReceived(new StartBuild(theBuild, [firstStage, secondStage]));

        ThenHandled<StartStage>();
        await ThenSaga<Stage>(firstStage);
        await ThenSaga<Stage>(secondStage);
        await ThenSaga<Build>(theBuild, Specify<Build>().With(x => x.Passed, 0));
    }

    [Fact]
    public async Task the_last_stage_to_report_back_finishes_the_build()
    {
        var theBuild = Guid.NewGuid();
        var lastStage = Guid.NewGuid();

        // The middle of a build: one stage has passed, the last one is still running
        await GivenSaga<Build>(new Build
        {
            Id = theBuild,
            Passed = 1,
            SagaLinks = new SagaLinks { Children = [new ChildSagaLink(lastStage.ToString(), typeof(Stage).FullName!)] }
        });
        await GivenSaga<Stage>(new Stage
        {
            Id = lastStage,
            SagaLinks = new SagaLinks { Parent = new SagaParentLink(theBuild.ToString(), typeof(Build).FullName!) }
        });

        await WhenReceived(new FailStage(lastStage, "the tests are red"));

        ThenTheSagaHandled<Build, ChildSagaFailed<Stage>>(theBuild);
        ThenHandled<BuildFinished>();
        await ThenNoSaga<Stage>(lastStage);
        await ThenNoSaga<Build>(theBuild);
    }

    [Fact]
    public async Task aborting_the_build_cancels_the_stages_still_running()
    {
        var theBuild = Guid.NewGuid();
        var stages = new[] { Guid.NewGuid(), Guid.NewGuid() };

        await WhenReceived(new StartBuild(theBuild, stages));
        await WhenReceived(new AbortBuild(theBuild));

        ThenHandled<CancelChildSaga<Stage>>();
        ThenNotHandled<ChildSagaCompleted<Stage>>();
        await ThenNoSaga<Build>(theBuild);
        foreach (var stage in stages) await ThenNoSaga<Stage>(stage);
    }
}
