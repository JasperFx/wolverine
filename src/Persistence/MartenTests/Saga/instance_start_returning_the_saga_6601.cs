using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace MartenTests.Saga;

// GH-6601: an instance Start that returns a new saga of its own type, on a saga with a required member
public class instance_start_returning_the_saga_6601 : PostgresqlContext
{
    [Fact]
    public async Task the_returned_saga_is_stored_in_marten()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "gh6601";
                    })
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(LatestFundingCycleNotification6601));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        var id = Guid.NewGuid();
        await host.InvokeMessageAndWaitAsync(new FundingCycleCreated6601(id, "Spring 2027"));

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var saga = await session.LoadAsync<LatestFundingCycleNotification6601>(id, TestContext.Current.CancellationToken);
            saga.ShouldNotBeNull();
            saga.FundingCycleName.ShouldBe("Spring 2027");
            saga.Status.ShouldBe(FundingCycleNotificationStatus6601.Idle);
        }

        // and a later message reaches the stored saga
        await host.InvokeMessageAndWaitAsync(new FundingCycleNotificationSent6601(id, "sent"));

        await using (var session = store.LightweightSession())
        {
            var saga = await session.LoadAsync<LatestFundingCycleNotification6601>(id, TestContext.Current.CancellationToken);
            saga.ShouldNotBeNull();
            saga.FundingCycleName.ShouldBe("Spring 2027");
            saga.Status.ShouldBe(FundingCycleNotificationStatus6601.Sent);
            saga.StatusMessage.ShouldBe("sent");
        }

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record FundingCycleCreated6601(Guid FundingCycleId, string FundingCycleName);

public record FundingCycleNotificationSent6601(Guid LatestFundingCycleNotification6601Id, string Message);

public enum FundingCycleNotificationStatus6601
{
    Idle,
    Sent
}

// The shape of the saga in GH-6601
public class LatestFundingCycleNotification6601 : Wolverine.Saga
{
    public Guid Id { get; set; }

    public required string FundingCycleName { get; set; }

    public string? StatusMessage { get; set; }

    public FundingCycleNotificationStatus6601 Status { get; set; }

    public LatestFundingCycleNotification6601 Start(FundingCycleCreated6601 cmd)
    {
        return new LatestFundingCycleNotification6601
        {
            FundingCycleName = cmd.FundingCycleName,
            Id = cmd.FundingCycleId,
            Status = FundingCycleNotificationStatus6601.Idle,
            StatusMessage = null
        };
    }

    public void Handle(FundingCycleNotificationSent6601 sent)
    {
        Status = FundingCycleNotificationStatus6601.Sent;
        StatusMessage = sent.Message;
    }
}
