using IntegrationTests;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.Hosting;
using Wolverine.Marten;

namespace Wolverine.Bobcat.Tests;

public sealed class AppointmentsHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bobcat_specs";
                        m.DisableNpgsqlLogging = true;
                        m.Projections.Snapshot<Appointment>(SnapshotLifecycle.Inline);

                        // A snapshot keyed by a strong-typed identity, loaded through LoadAsync<T>(object) (wolverine#6026)
                        m.Projections.Snapshot<Visit>(SnapshotLifecycle.Inline);

                        // A multi-stream view, which ThenSingleReadModel refuses (wolverine#4865)
                        m.Projections.Add<PatientAppointmentsProjection>(ProjectionLifecycle.Inline);
                    })
                    .IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(ScheduleAppointmentHandler))
                    .IncludeType(typeof(ConfirmAppointmentHandler))
                    .IncludeType(typeof(CheckInPatientHandler))
                    .IncludeType(typeof(SendConfirmationEmailHandler))
                    .IncludeType(typeof(PatientArrivedHandler))
                    // GH-5077
                    .IncludeType(typeof(AwaitConfirmationHandler))
                    .IncludeType(typeof(ConfirmationOverdueHandler))
                    .IncludeType(typeof(EscalateUnconfirmedAppointmentHandler))
                    .IncludeType(typeof(CheckInWindowClosedHandler))
                    // GH-7068
                    .IncludeType(typeof(RemindPatientHandler))
                    .IncludeType(typeof(PatientRemindedHandler));
            })
            .StartAsync();

        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

[CollectionDefinition(nameof(AppointmentsCollection))]
public class AppointmentsCollection : ICollectionFixture<AppointmentsHost>;
