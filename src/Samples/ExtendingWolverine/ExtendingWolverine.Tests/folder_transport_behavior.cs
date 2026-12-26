using FolderTransport;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Serialization;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace ExtendingWolverine.Tests;

public class folder_transport_behavior : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private FolderQueue queue(string name) => new(Path.Combine(_root, name));

    private Task<IHost> startAsync(Action<WolverineOptions> configure)
    {
        return Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<FolderTestHandler>();
            configure(opts);
        }).StartAsync();
    }

    [Fact]
    public async Task only_one_consumer_gets_a_message()
    {
        var orders = queue("orders");
        orders.Create();

        for (var i = 0; i < 100; i++) await orders.PublishAsync(Guid.NewGuid(), [1, 2, 3], DateTimeOffset.UtcNow);

        var received = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
            orders.ReceiveAsync(100, DateTimeOffset.UtcNow, CancellationToken.None))));

        received.Sum(x => x.Count).ShouldBe(100);
        orders.CountReady().ShouldBe(0);
    }

    [Fact]
    public async Task a_message_is_not_received_before_it_is_due()
    {
        var orders = queue("orders");
        orders.Create();
        var now = DateTimeOffset.UtcNow;

        await orders.PublishAsync(Guid.NewGuid(), [1], now.AddHours(1));

        (await orders.ReceiveAsync(10, now, CancellationToken.None)).ShouldBeEmpty();
        (await orders.ReceiveAsync(10, now.AddHours(2), CancellationToken.None)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task an_expired_lease_makes_the_message_available_again()
    {
        var orders = queue("orders");
        orders.Create();
        await orders.PublishAsync(Guid.NewGuid(), [1], DateTimeOffset.UtcNow);

        var crashed = (await orders.ReceiveAsync(10, DateTimeOffset.UtcNow, CancellationToken.None)).Single();

        orders.ReleaseExpiredLeases(1.Hours());
        orders.CountReady().ShouldBe(0);

        orders.ReleaseExpiredLeases(TimeSpan.Zero);
        orders.CountReady().ShouldBe(1);
        orders.TryRenewLease(crashed.Receipt).ShouldBeFalse();

        // Too late, and it must not touch the claim of whoever has the message now
        var second = (await orders.ReceiveAsync(10, DateTimeOffset.UtcNow, CancellationToken.None)).Single();
        orders.Acknowledge(crashed.Receipt);
        orders.TryRenewLease(second.Receipt).ShouldBeTrue();
    }

    [Fact]
    public async Task dead_letters_go_to_the_errors_folder_with_the_reason()
    {
        using var host = await startAsync(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.ListenToFolder("orders").ProcessInline();
            opts.PublishMessage<BrokenOrder>().ToFolder("orders");
        });

        await host.TrackActivity().DoNotAssertOnExceptionsDetected().IncludeExternalTransports()
            .SendMessageAndWaitAsync(new BrokenOrder());

        var file = Directory.GetFiles(Path.Combine(_root, "orders", "errors")).ShouldHaveSingleItem();
        var envelope = EnvelopeSerializer.Deserialize(await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));

        envelope.Headers[DeadLetterQueueConstants.ExceptionTypeHeader].ShouldBe(typeof(DivideByZeroException).FullName);
        Directory.GetFiles(Path.Combine(_root, "orders", "claimed")).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_file_that_is_not_an_envelope_does_not_stop_the_listener()
    {
        queue("orders").Create();
        await queue("orders").PublishAsync(Guid.NewGuid(), [1, 2, 3], DateTimeOffset.UtcNow);

        using var host = await startAsync(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.ListenToFolder("orders");
            opts.PublishMessage<Order>().ToFolder("orders");
        });

        var session = await host.TrackActivity().IncludeExternalTransports().SendMessageAndWaitAsync(new Order("good"));

        session.Executed.SingleMessage<Order>().Name.ShouldBe("good");
        queue("orders").CountErrors().ShouldBe(1);
    }

    [Fact]
    public async Task prefixes_and_upper_case_names()
    {
        using var host = await startAsync(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision().PrefixIdentifiers("Dev");
            opts.ListenToFolder("Orders");
            opts.PublishMessage<Order>().ToFolder("Orders");
        });

        await host.TrackActivity().IncludeExternalTransports().SendMessageAndWaitAsync(new Order("one"));

        queue("dev-orders").Exists().ShouldBeTrue();
        queue("orders").Exists().ShouldBeFalse();
    }

    [Fact]
    public async Task the_reply_queue_lives_as_long_as_its_node()
    {
        string[] replyQueues() => Directory.GetDirectories(_root, "wolverine.response.*");

        using (var host = await startAsync(opts => opts.UseFolderTransport(_root).AutoProvision()))
        {
            replyQueues().Length.ShouldBe(1);
            await host.StopAsync(TestContext.Current.CancellationToken);
        }

        replyQueues().ShouldBeEmpty();
    }

    [Fact]
    public async Task resource_commands_manage_the_folders()
    {
        using var host = await startAsync(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.ListenToFolder("orders");
        });

        await host.TeardownResources(TestContext.Current.CancellationToken);
        queue("orders").Exists().ShouldBeFalse();

        await host.SetupResources(TestContext.Current.CancellationToken);
        queue("orders").Exists().ShouldBeTrue();
    }
}

public record Order(string Name);

public record BrokenOrder;

public class FolderTestHandler
{
    public static void Handle(Order order)
    {
    }

    public static void Handle(BrokenOrder order) => throw new DivideByZeroException();
}
