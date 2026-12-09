using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using JasperFx;
using JasperFx.Resources;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Postgresql;
using Wolverine.SqlServer;
using Wolverine.Transports.Tcp;

namespace PersistenceTests.Samples;

public class DocumentationSamples
{
    #region sample_programmatic_management_of_message_storage
    // IHost would be your application in a testing harness
    public static async Task testing_setup_or_teardown(IHost host)
    {
        // Programmatically apply any outstanding message store
        // database changes
        await host.SetupResources();

        // Teardown the database message storage
        await host.TeardownResources();

        // Clear out any database message storage
        // also tries to clear out any messages held
        // by message brokers connected to your Wolverine app
        await host.ResetResourceState();

        var store = host.Services.GetRequiredService<IMessageStore>();

        // Rebuild the database schema objects
        // and delete existing message data
        // This is good for testing
        await store.Admin.RebuildAsync();

        // Remove all persisted messages
        await store.Admin.ClearAllAsync();
    }

    #endregion

    #region sample_clear_all_wolverine_storage
    // IHost would be your application in a testing harness
    public static async Task reset_everything(IHost host)
    {
        // Rebuilds the envelope storage schema for every known message store -- the main
        // store, every tenant database, and every ancillary store -- AND leaves the tables
        // of every database-backed queue transport built, but empty.
        //
        // RebuildAsync() / ClearAllAsync() only ever touch envelope storage. This is the
        // one call that also reaches the queue transport tables.
        await host.ClearAllWolverineStorageAsync();
    }

    #endregion

    public static async Task configure_all_subscribers_as_durable()
    {
        #region sample_make_all_subscribers_be_durable
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // This forces every outgoing subscriber to use durable
                // messaging
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            }).StartAsync();

        #endregion
    }

    public static async Task configure_one_subscribers_as_durable()
    {
        #region sample_make_specific_subscribers_be_durable
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PublishAllMessages().ToPort(5555)

                    // This option makes just this one outgoing subscriber use
                    // durable message storage
                    .UseDurableOutbox();
            }).StartAsync();

        #endregion
    }

    public static async Task configure_inbox_on_listeners()
    {
        #region sample_configuring_durable_inbox
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ListenAtPort(5555)

                    // Make specific endpoints be enrolled
                    // in the durable inbox
                    .UseDurableInbox();

                // Make every single listener endpoint use
                // durable message storage
                opts.Policies.UseDurableInboxOnAllListeners();
            }).StartAsync();

        #endregion
    }

    public static async Task configure_local_subscribers()
    {
        #region sample_durable_local_queues
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Policies.UseDurableLocalQueues();

                // or

                opts.LocalQueue("important").UseDurableInbox();

                // or conventionally, make the local queues for messages in a certain namespace
                // be durable
                opts.Policies.ConfigureConventionalLocalRouting().CustomizeQueues((type, queue) =>
                {
                    if (type.IsInNamespace("MyApp.Commands.Durable"))
                    {
                        queue.UseDurableInbox();
                    }
                });
            }).StartAsync();

        #endregion
    }

    public static async Task<int> SetupSqlServer(string[] args)
    {
        #region sample_setup_sqlserver_storage
        var builder = WebApplication.CreateBuilder(args);
        var connectionString = builder.Configuration.GetConnectionString("sqlserver");

        builder.Host.UseWolverine(opts =>
        {
            // Setting up Sql Server-backed message storage
            // This requires a reference to Wolverine.SqlServer
            opts.PersistMessagesWithSqlServer(connectionString!);

            // Other Wolverine configuration
        });

        // This is rebuilding the persistent storage database schema on startup
        // and also clearing any persisted envelope state
        builder.Host.UseResourceSetupOnStartup();

        var app = builder.Build();

        // Other ASP.Net Core configuration...

        // Using JasperFx opens up command line utilities for managing
        // the message storage
        return await app.RunJasperFxCommands(args);

        #endregion
    }

    public static async Task<int> SetupPostgresql(string[] args)
    {
        #region sample_setup_postgresql_storage
        var builder = WebApplication.CreateBuilder(args);
        var connectionString = builder.Configuration.GetConnectionString("postgres");

        builder.Host.UseWolverine(opts =>
        {
            // Setting up Postgresql-backed message storage
            // This requires a reference to Wolverine.Postgresql
            opts.PersistMessagesWithPostgresql(connectionString!);

            // Other Wolverine configuration
        });

        // This is rebuilding the persistent storage database schema on startup
        // and also clearing any persisted envelope state
        builder.Host.UseResourceSetupOnStartup();

        var app = builder.Build();

        // Other ASP.Net Core configuration...

        // Using JasperFx opens up command line utilities for managing
        // the message storage
        return await app.RunJasperFxCommands(args);

        #endregion
    }

    public static async Task configure_inbox_keeping()
    {
        #region sample_configuring_keepaftermessagehandling
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // The default is 5 minutes, but if you want to keep
                // messages around longer (or shorter) in case of duplicates,
                // this is how you do it
                opts.Durability.KeepAfterMessageHandling = 10.Minutes();
            }).StartAsync();

        #endregion
    }

    public static async Task configure_persistence_metrics()
    {
        #region sample_configuring_persistence_metrics
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // This does assume that you have *some* kind of message
                // persistence set up
                
                // This is enabled by default, but just showing that
                // you *could* disable it
                opts.Durability.DurabilityMetricsEnabled = true;

                // The default is 5 seconds, but maybe you want it slower
                // because this does have to do a non-trivial query
                opts.Durability.UpdateMetricsPeriod = 10.Seconds();
            }).StartAsync();

        #endregion
    }
    
    
    public static async Task options_important_for_modular_monolith()
    {
        #region sample_important_settings_for_modular_monoliths
        var builder = Host.CreateApplicationBuilder();

        // It's not important that it's Marten here, just that if you have
        // *any* message persistence configured for the transactional inbox/outbox
        // support, it's impacted by the MessageIdentity setting
        builder.Services.AddMarten(opts =>
            {
                var connectionString = builder.Configuration.GetConnectionString("marten");
                opts.Connection(connectionString!);
            })
            
            // This line of code is adding a PostgreSQL backed transactional inbox/outbox 
            // integration using the same database as what Marten is using
            .IntegrateWithWolverine();
        
        builder.UseWolverine(opts =>
        {
            // This helps Wolverine to use a unified envelope storage across all
            // modules, which in turn should help Wolverine be more efficient with
            // your database
            opts.Durability.MessageStorageSchemaName = "wolverine";

            // *If* you may be using external message brokers in such a way that they
            // are "fanning out" a single message sent from an upstream system into
            // multiple listeners within the same Wolverine process, you'll want to make
            // this setting to tell Wolverine to treat that as completely different messages
            // instead of failing by idempotency checks
            opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination;
            
            // Not 100% necessary for "modular monoliths", but this makes the Wolverine durable
            // inbox/outbox feature a lot easier to use and DRYs up your message handlers
            opts.Policies.AutoApplyTransactions();
        });

        #endregion
    }

    public static async Task options_for_bumping_stale_outbox_messages()
    {
        #region sample_configuring_outbox_stale_timeout
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // Bump any persisted message in the outbox tables
                // that is more than an hour old to be globally owned
                // so that the durability agent can recover it and force
                // it to be sent
                opts.Durability.OutboxStaleTime = 1.Hours();
                
                // Same for the inbox, but it's configured independently
                // This should *never* be necessary and the Wolverine
                // team has no clue why this could ever happen and a message
                // could get "stuck", but yet, here this is:
                opts.Durability.InboxStaleTime = 10.Minutes();
            }).StartAsync();

        #endregion
    }

    public static async Task warn_about_unknown_stored_message_types()
    {
        #region sample_warn_about_unknown_stored_message_types
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql("some connection string");

                // Off by default. After startup, look in every message store for
                // stored messages whose message type name no handler or message
                // type alias recognises any more, and log a warning about them
                opts.Durability.WarnAboutUnknownStoredMessageTypes = true;

                // How long the check waits for the message stores. The default is 30 seconds
                opts.Durability.UnknownStoredMessageTypesTimeout = 10.Seconds();
            }).StartAsync();

        #endregion
    }

    public static async Task find_unknown_stored_message_types(IHost host)
    {
        #region sample_find_unknown_stored_message_types
        var report = await host.FindUnknownStoredMessageTypesAsync();

        foreach (var unknown in report.UnknownTypes)
        {
            // The type name as it is stored, where the messages are (Incoming, Scheduled,
            // DeadLetter or ActorReminder), how many there are, and which store holds them
            Console.WriteLine(
                $"{unknown.MessageType}: {unknown.Count} {unknown.Location} in {unknown.StoreUri}");
        }

        // Stores that could not be reached in time
        foreach (var failure in report.Failures)
        {
            Console.WriteLine($"{failure.StoreUri}: {failure.Reason}");
        }

        #endregion
    }
}
