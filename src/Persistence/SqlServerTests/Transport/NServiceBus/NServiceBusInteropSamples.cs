using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport.NServiceBus;

namespace SqlServerTests.Transport.NServiceBus;

public interface IOrderContract;

public record OrderPlaced(Guid OrderId) : IOrderContract;

public static class NServiceBusInteropSamples
{
    public static void configure(HostApplicationBuilder builder, string connectionString)
    {
        #region sample_nservicebus_sql_server_interop
        builder.UseWolverine(opts =>
        {
            // Wolverine's own durable inbox/outbox still lives in SQL Server
            opts.PersistMessagesWithSqlServer(connectionString, "wolverine");

            opts.UseNServiceBusSqlServerInterop();

            // Publish to an NServiceBus endpoint's queue table
            opts.PublishMessage<OrderPlaced>().ToNServiceBusSqlServerQueue("nsb");

            // Listen to Wolverine's own queue table and use it for replies
            opts.ListenToNServiceBusSqlServerQueue("wolverine").UseForReplies();

            // Bind NServiceBus interface-typed messages to Wolverine's concrete types
            opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
        });
        #endregion
    }
}
