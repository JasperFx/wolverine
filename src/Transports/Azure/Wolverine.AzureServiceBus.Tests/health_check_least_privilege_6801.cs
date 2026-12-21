using Azure.Messaging.ServiceBus;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-6801. The health check read the namespace properties, which needs Manage rights, so an application on a
/// least-privilege Listen/Send identity read as permanently Unhealthy, and a response or retry queue that was never
/// created was invisible to it. It now probes the entities the application uses through the data plane. These tests
/// need no broker: the probe of each entity is replaced with what the Service Bus client throws
/// </summary>
public class health_check_least_privilege_6801
{
    private const string FakeConnectionString =
        "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=listen-send;SharedAccessKey=y";

    private static IWolverineRuntime runtimeFor(WolverineOptions options)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Logger.Returns(NullLogger.Instance);
        return runtime;
    }

    private static async Task<AzureServiceBusTransport> transportFor(Action<WolverineOptions, AzureServiceBusConfiguration> configure)
    {
        var options = new WolverineOptions { ServiceName = "HealthApp" };
        options.Durability.Mode = DurabilityMode.Solo;
        var configuration = options.UseAzureServiceBus(FakeConnectionString);
        configure(options, configuration);

        var transport = options.Transports.GetOrCreate<AzureServiceBusTransport>();
        await transport.InitializeEndpointsAsync(runtimeFor(options));
        return transport;
    }

    private static Task<TransportHealthResult> checkAsync(AzureServiceBusTransport transport,
        Func<AzureServiceBusHealthCheck.ProbeTarget, Exception?> failure)
    {
        var check = new AzureServiceBusHealthCheck(transport)
        {
            ProbeOverride = (target, _) => failure(target) is { } e ? Task.FromException(e) : Task.CompletedTask
        };

        return check.CheckHealthAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_system_queues_and_a_listened_queue_are_peeked()
    {
        var transport = await transportFor((opts, _) =>
        {
            opts.ListenToAzureServiceBusQueue("orders");
            opts.PublishAllMessages().ToAzureServiceBusQueue("outgoing");
        });

        var targets = AzureServiceBusHealthCheck.PlanProbes(transport);

        targets.Where(x => x.IsSystem).Select(x => x.EntityPath)
            .ShouldContain(x => x.StartsWith("wolverine.response.HealthApp."));
        targets.Where(x => x.IsSystem).Select(x => x.EntityPath).ShouldContain("wolverine.retries.healthapp");
        targets.ShouldAllBe(x => x.Listen);

        targets.Single(x => !x.IsSystem).EntityPath.ShouldBe("orders");
    }

    [Fact]
    public async Task with_no_listener_a_send_link_is_opened_to_a_queue_the_application_sends_to()
    {
        var transport = await transportFor((opts, asb) =>
        {
            asb.SystemQueuesAreEnabled(false);
            opts.PublishAllMessages().ToAzureServiceBusQueue("outgoing");
        });

        var target = AzureServiceBusHealthCheck.PlanProbes(transport).ShouldHaveSingleItem();
        target.EntityPath.ShouldBe("outgoing");
        target.Listen.ShouldBeFalse();
    }

    [Fact]
    public async Task a_session_enabled_queue_is_skipped_for_a_subscription()
    {
        var transport = await transportFor((opts, asb) =>
        {
            asb.SystemQueuesAreEnabled(false);
            opts.ListenToAzureServiceBusQueue("sessions").RequireSessions();
            opts.ListenToAzureServiceBusSubscription("audit").FromTopic("events");
        });

        var target = AzureServiceBusHealthCheck.PlanProbes(transport).ShouldHaveSingleItem();
        target.EntityPath.ShouldBe("events");
        target.SubscriptionName.ShouldBe("audit");
        target.Listen.ShouldBeTrue();
    }

    [Fact]
    public async Task healthy_when_every_probe_succeeds_with_listen_and_send_rights_only()
    {
        var transport = await transportFor((opts, _) => opts.ListenToAzureServiceBusQueue("orders"));

        var result = await checkAsync(transport, _ => null);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
    }

    [Fact]
    public async Task a_missing_response_queue_is_degraded_and_names_the_fix()
    {
        var transport = await transportFor((opts, _) => opts.ListenToAzureServiceBusQueue("orders"));

        var result = await checkAsync(transport, target => target.EntityPath.StartsWith("wolverine.response.")
            ? new ServiceBusException("not there", ServiceBusFailureReason.MessagingEntityNotFound)
            : null);

        result.Status.ShouldBe(TransportHealthStatus.Degraded);
        result.Message!.ShouldContain("system queue wolverine.response.HealthApp.");
        result.Message!.ShouldContain("SystemQueuesAreEnabled(false)");
    }

    [Fact]
    public async Task a_refused_listened_queue_is_degraded()
    {
        var transport = await transportFor((opts, _) => opts.ListenToAzureServiceBusQueue("orders"));

        var result = await checkAsync(transport, target => target.EntityPath == "orders"
            ? new UnauthorizedAccessException("no Listen claim")
            : null);

        result.Status.ShouldBe(TransportHealthStatus.Degraded);
        result.Message!.ShouldContain("queue orders refused this identity's Listen rights");
    }

    [Fact]
    public async Task not_reaching_the_namespace_is_unhealthy()
    {
        var transport = await transportFor((opts, _) => opts.ListenToAzureServiceBusQueue("orders"));

        var result = await checkAsync(transport,
            _ => new ServiceBusException("no route", ServiceBusFailureReason.ServiceCommunicationProblem));

        result.Status.ShouldBe(TransportHealthStatus.Unhealthy);
        result.Message!.ShouldContain("connectivity check failed");
    }
}

/// <summary>
/// GH-6801 against the emulator: the data-plane probes run for real. The emulator has only its root
/// (Manage) key, so a Listen/Send-only identity itself cannot be tested here
/// </summary>
public class health_check_against_the_emulator_6801 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ServiceName = "health6801";
                opts.UseAzureServiceBusTesting();
                opts.ListenToAzureServiceBusQueue("health6801");
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task peeks_the_queues_the_application_uses_and_names_a_system_queue_that_is_gone()
    {
        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<AzureServiceBusTransport>();
        var check = new AzureServiceBusHealthCheck(transport);

        var healthy = await check.CheckHealthAsync(TestContext.Current.CancellationToken);
        healthy.Status.ShouldBe(TransportHealthStatus.Healthy, healthy.Message);

        var response = AzureServiceBusHealthCheck.PlanProbes(transport)
            .Single(x => x.EntityPath.StartsWith("wolverine.response."));
        await transport.ManagementClient.DeleteQueueAsync(response.EntityPath, TestContext.Current.CancellationToken);

        var degraded = await check.CheckHealthAsync(TestContext.Current.CancellationToken);
        degraded.Status.ShouldBe(TransportHealthStatus.Degraded);
        degraded.Message!.ShouldContain($"system queue {response.EntityPath} does not exist");
    }
}
