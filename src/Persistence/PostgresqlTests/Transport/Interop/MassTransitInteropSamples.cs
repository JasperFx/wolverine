using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport.MassTransit;

namespace PostgresqlTests.Transport.Interop;

public interface IOrderContract;

public record OrderPlaced(Guid OrderId) : IOrderContract;

public static class MassTransitInteropSamples
{
    public static void configure(HostApplicationBuilder builder, string connectionString)
    {
        #region sample_masstransit_postgresql_interop
        builder.UseWolverine(opts =>
        {
            opts.PersistMessagesWithPostgresql(connectionString, "wolverine");

            opts.UseMassTransitPostgresqlInterop(autoProvision: true);

            opts.PublishMessage<OrderPlaced>().ToMassTransitPostgresqlQueue("masstransit");

            opts.ListenToMassTransitPostgresqlQueue("wolverine").UseForReplies();

            opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
        });
        #endregion
    }
}
