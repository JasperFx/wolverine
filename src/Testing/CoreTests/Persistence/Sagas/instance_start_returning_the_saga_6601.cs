using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence.Sagas;

// GH-6601: an instance Start method that returns a new saga of its own type, and saga types with required members
public class instance_start_returning_the_saga_6601
{
    private static Task<IHost> sagaHost(params Type[] sagaTypes)
        => Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                var discovery = opts.Discovery.DisableConventionalDiscovery();
                foreach (var sagaType in sagaTypes) discovery.IncludeType(sagaType);
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
            }).StartAsync(TestContext.Current.CancellationToken);

    private static T? load<T>(IHost host, Guid id) where T : Saga
        => host.Services.GetRequiredService<InMemorySagaPersistor>().Load<T>(id);

    private static string codeFor<TMessage>(IHost host)
        => host.Services.GetRequiredService<HandlerGraph>().HandlerFor<TMessage>()!.As<MessageHandler>().Chain!.SourceCode!;

    [Fact]
    public async Task an_instance_start_returning_the_saga_stores_the_returned_saga()
    {
        using var host = await sagaHost(typeof(InstanceStartSaga6601));
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new BeginInstanceStart6601(id, "first"));

        var saga = load<InstanceStartSaga6601>(host, id);
        saga.ShouldNotBeNull();
        saga.Name.ShouldBe("first");

        // and its Handle for a later message finds it
        await host.InvokeMessageAndWaitAsync(new TouchInstanceStart6601(id));
        load<InstanceStartSaga6601>(host, id)!.Touches.ShouldBe(1);
    }

    [Fact]
    public async Task an_instance_start_on_a_saga_with_required_members()
    {
        using var host = await sagaHost(typeof(RequiredMemberInstanceStartSaga6601));
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new BeginRequiredMemberInstanceStart6601(id, "funding cycle"));

        var saga = load<RequiredMemberInstanceStartSaga6601>(host, id);
        saga.ShouldNotBeNull();
        saga.FundingCycleName.ShouldBe("funding cycle");
        saga.Status.ShouldBe("Idle");

        // The seed the instance Start is called on, then the saga it returns in its place
        var code = codeFor<BeginRequiredMemberInstanceStart6601>(host);
        code.ShouldContain(
            $"var requiredMemberInstanceStartSaga6601 = System.Activator.CreateInstance<{typeof(RequiredMemberInstanceStartSaga6601).FullNameInCode()}>();");
        code.ShouldContain(
            "requiredMemberInstanceStartSaga6601 = requiredMemberInstanceStartSaga6601.Start(beginRequiredMemberInstanceStart6601);");
    }

    [Fact]
    public async Task an_instance_start_returning_the_saga_when_the_message_also_handles_an_existing_saga()
    {
        using var host = await sagaHost(typeof(MaybeExistingInstanceStartSaga6601));
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new PingMaybeExisting6601(id, "started"));

        var saga = load<MaybeExistingInstanceStartSaga6601>(host, id);
        saga.ShouldNotBeNull();
        saga.Name.ShouldBe("started");
        saga.Pings.ShouldBe(1);

        await host.InvokeMessageAndWaitAsync(new PingMaybeExisting6601(id, "ignored"));

        saga = load<MaybeExistingInstanceStartSaga6601>(host, id);
        saga!.Name.ShouldBe("started");
        saga.Pings.ShouldBe(2);
    }

    [Fact]
    public async Task an_instance_start_returning_the_saga_with_IdNotProvided_for_the_message()
    {
        using var host = await sagaHost(typeof(IdNotProvidedInstanceStartSaga6601));
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new PingIdNotProvided6601(id, "started"));

        var saga = load<IdNotProvidedInstanceStartSaga6601>(host, id);
        saga.ShouldNotBeNull();
        saga.Name.ShouldBe("started");
        saga.Pings.ShouldBe(1);

        await host.InvokeMessageAndWaitAsync(new PingIdNotProvided6601(id, "ignored"));
        load<IdNotProvidedInstanceStartSaga6601>(host, id)!.Pings.ShouldBe(2);

        // No saga id at all goes to IdNotProvided
        var session = await host.InvokeMessageAndWaitAsync(new PingIdNotProvided6601(Guid.Empty, "nowhere"));
        session.NoRoutes.SingleMessage<PingWithoutId6601>().Note.ShouldBe("nowhere");
    }

    [Fact]
    public async Task an_instance_void_start_on_a_saga_with_required_members()
    {
        using var host = await sagaHost(typeof(RequiredMemberVoidStartSaga6601));
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new BeginRequiredMemberVoidStart6601(id, "mutated"));

        var saga = load<RequiredMemberVoidStartSaga6601>(host, id);
        saga.ShouldNotBeNull();
        saga.Name.ShouldBe("mutated");
    }

    [Fact]
    public async Task a_saga_with_required_members_started_for_a_message_it_may_already_handle()
    {
        using var host = await sagaHost(typeof(RequiredMemberMaybeExistingVoidStartSaga6601));
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new PingRequiredMemberMaybeExisting6601(id, "first"));
        await host.InvokeMessageAndWaitAsync(new PingRequiredMemberMaybeExisting6601(id, "second"));

        var saga = load<RequiredMemberMaybeExistingVoidStartSaga6601>(host, id);
        saga.ShouldNotBeNull();
        saga.Name.ShouldBe("first");
        saga.Pings.ShouldBe(2);
    }

    [Fact]
    public void a_saga_with_required_members_is_seeded_without_new()
    {
        CreateNewSagaFrame.NeedsActivator(typeof(RequiredMemberInstanceStartSaga6601)).ShouldBeTrue();
        CreateNewSagaFrame.NeedsActivator(typeof(DerivedRequiredMemberSaga6601)).ShouldBeTrue();

        // Plain new T() where it compiles, so existing generated code does not change
        CreateNewSagaFrame.NeedsActivator(typeof(InstanceStartSaga6601)).ShouldBeFalse();
        CreateNewSagaFrame.NeedsActivator(typeof(SetsRequiredMembersSaga6601)).ShouldBeFalse();
    }
}

public record BeginInstanceStart6601(Guid Id, string Name);

public record TouchInstanceStart6601(Guid Id);

public class InstanceStartSaga6601 : Saga
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Touches { get; set; }

    public InstanceStartSaga6601 Start(BeginInstanceStart6601 command) => new() { Id = command.Id, Name = command.Name };

    public void Handle(TouchInstanceStart6601 command) => Touches++;
}

public record BeginRequiredMemberInstanceStart6601(Guid FundingCycleId, string FundingCycleName);

// The shape of the saga in GH-6601
public class RequiredMemberInstanceStartSaga6601 : Saga
{
    public Guid Id { get; set; }
    public required string FundingCycleName { get; set; }
    public string? Status { get; set; }

    public RequiredMemberInstanceStartSaga6601 Start(BeginRequiredMemberInstanceStart6601 command)
    {
        return new RequiredMemberInstanceStartSaga6601
        {
            Id = command.FundingCycleId,
            FundingCycleName = command.FundingCycleName,
            Status = "Idle"
        };
    }
}

public class DerivedRequiredMemberSaga6601 : RequiredMemberInstanceStartSaga6601;

public class SetsRequiredMembersSaga6601 : Saga
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public SetsRequiredMembersSaga6601()
    {
        Name = "";
    }

    public Guid Id { get; set; }
    public required string Name { get; set; }
}

public record PingMaybeExisting6601(Guid Id, string Name);

// Start and Handle for the same message: the saga may or may not exist yet
public class MaybeExistingInstanceStartSaga6601 : Saga
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int Pings { get; set; }

    public MaybeExistingInstanceStartSaga6601 Start(PingMaybeExisting6601 ping)
        => new() { Id = ping.Id, Name = ping.Name, Pings = 1 };

    public void Handle(PingMaybeExisting6601 ping) => Pings++;
}

public record PingIdNotProvided6601(Guid Id, string Name);

public record PingWithoutId6601(string Note);

public class IdNotProvidedInstanceStartSaga6601 : Saga
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public int Pings { get; set; }

    public IdNotProvidedInstanceStartSaga6601 Start(PingIdNotProvided6601 ping)
        => new() { Id = ping.Id, Name = ping.Name, Pings = 1 };

    public void Handle(PingIdNotProvided6601 ping) => Pings++;

    public static PingWithoutId6601 IdNotProvided(PingIdNotProvided6601 ping) => new(ping.Name);
}

public record BeginRequiredMemberVoidStart6601(Guid Id, string Name);

public class RequiredMemberVoidStartSaga6601 : Saga
{
    public Guid Id { get; set; }
    public required string Name { get; set; }

    public void Start(BeginRequiredMemberVoidStart6601 command)
    {
        Id = command.Id;
        Name = command.Name;
    }
}

public record PingRequiredMemberMaybeExisting6601(Guid Id, string Name);

public class RequiredMemberMaybeExistingVoidStartSaga6601 : Saga
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public int Pings { get; set; }

    public void Start(PingRequiredMemberMaybeExisting6601 ping)
    {
        Id = ping.Id;
        Name = ping.Name;
        Pings = 1;
    }

    public void Handle(PingRequiredMemberMaybeExisting6601 ping) => Pings++;
}
