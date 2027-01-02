using System.Collections.Concurrent;
using System.Text;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.ComplianceTests;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Persistence.ClaimCheck;

/// <summary>
/// A file attached to a message is read by its handler, whichever way the message gets there.
/// </summary>
public class attachments_reach_the_handler : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "wolverine-attachment-tests-" + Guid.NewGuid().ToString("N"));

    private readonly FilesRead theFilesRead = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private int payloadCount => Directory.GetFiles(_directory, "*.bin").Length;

    private Task<IHost> hostAsync(Action<WolverineOptions>? configure = null, bool withStore = true)
    {
        return Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(attachments_reach_the_handler).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Services.AddSingleton(theFilesRead);

            if (withStore)
            {
                opts.UseClaimCheck(x => x.UseFileSystem(_directory));
            }

            configure?.Invoke(opts);
        }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<DeliveryOptions> withFilesAsync(IHost host)
    {
        var store = host.Services.GetRequiredService<IClaimCheckStore>();
        var options = new DeliveryOptions();

        await store.AttachAsync(options, "report.txt", new ForwardOnlyStream("the report"u8.ToArray()), "text/plain",
            TestContext.Current.CancellationToken);
        await store.AttachAsync(options, "photo.jpg", new MemoryStream("the photo"u8.ToArray()), "image/jpeg",
            TestContext.Current.CancellationToken);

        return options;
    }

    private const string BothFiles = "report.txt (text/plain): the report; photo.jpg (image/jpeg): the photo";

    [Fact]
    public async Task over_a_transport_to_several_destinations_saved_once()
    {
        var first = PortFinder.GetAvailablePort();
        var second = PortFinder.GetAvailablePort();

        using var receiver = await hostAsync(opts =>
        {
            opts.Discovery.IncludeType<FileMessageHandler>();
            opts.ListenAtPort(first);
            opts.ListenAtPort(second);
        });

        using var sender = await hostAsync(opts =>
        {
            opts.PublishMessage<FileMessage>().ToPort(first);
            opts.PublishMessage<FileMessage>().ToPort(second);
        });

        var options = await withFilesAsync(sender);
        await sender.TrackActivity().AlsoTrack(receiver)
            .PublishMessageAndWaitAsync(new FileMessage("tcp"), options);

        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles, BothFiles]);
        payloadCount.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task through_a_local_queue(bool durable)
    {
        using var host = await hostAsync(opts =>
        {
            opts.Discovery.IncludeType<FileMessageHandler>();
            if (durable)
            {
                opts.Policies.UseDurableLocalQueues();
            }
        });

        await host.TrackActivity().SendMessageAndWaitAsync(new FileMessage("local"), await withFilesAsync(host));

        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles]);
    }

    [Fact]
    public async Task invoked_inline()
    {
        using var host = await hostAsync(opts => opts.Discovery.IncludeType<FileMessageHandler>());

        await host.MessageBus().InvokeAsync(new FileMessage("inline"), await withFilesAsync(host),
            TestContext.Current.CancellationToken);

        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles]);
    }

    [Fact]
    public async Task scheduled_for_later()
    {
        using var host = await hostAsync(opts => opts.Discovery.IncludeType<FileMessageHandler>());

        var options = await withFilesAsync(host);
        options.ScheduleDelay = 250.Milliseconds();

        // Waited for rather than played: a tracked session plays a scheduled message as a new one without its headers
        await host.TrackActivity().WaitForMessageToBeReceivedAt<FileMessage>(host)
            .SendMessageAndWaitAsync(new FileMessage("later"), options);

        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles]);
    }

    [Fact]
    public async Task each_attempt_reads_the_files_from_their_start()
    {
        using var host = await hostAsync(opts =>
        {
            opts.Discovery.IncludeType<FileMessageHandler>();
            opts.OnException<BadImageFormatException>().RetryTimes(2);
        });

        await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FileMessage("retried", FailedAttempts: 2), await withFilesAsync(host));

        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles, BothFiles, BothFiles]);
    }

    [Fact]
    public async Task every_handler_of_a_message_reads_the_files()
    {
        using var host = await hostAsync(opts => opts.Discovery
            .IncludeType<FileMessageHandler>()
            .IncludeType<AnotherFileMessageHandler>());

        await host.TrackActivity().PublishMessageAndWaitAsync(new FileMessage("both"), await withFilesAsync(host));

        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles]);
        theFilesRead.By<AnotherFileMessageHandler>().ShouldBe([BothFiles]);
    }

    [Fact]
    public async Task on_a_message_a_handler_returns()
    {
        using var host = await hostAsync(opts => opts.Discovery
            .IncludeType<FileMessageHandler>()
            .IncludeType<ForwardFilesHandler>());

        await host.TrackActivity().SendMessageAndWaitAsync(new ForwardFiles(), await withFilesAsync(host));

        // Two that arrived and were passed on, and one the handler wrote
        theFilesRead.By<FileMessageHandler>().ShouldBe([BothFiles + "; notes.txt (text/plain): from the handler"]);
        payloadCount.ShouldBe(3);
    }

    [Fact]
    public async Task a_message_with_no_files_needs_no_store()
    {
        using var host = await hostAsync(opts => opts.Discovery.IncludeType<FileMessageHandler>(), withStore: false);

        await host.MessageBus().InvokeAsync(new FileMessage("none"), TestContext.Current.CancellationToken);

        theFilesRead.By<FileMessageHandler>().ShouldBe([""]);
    }

    [Fact]
    public async Task a_receiver_that_was_given_no_store_is_told_to_have_one()
    {
        using var sender = await hostAsync();
        using var receiver = await hostAsync(opts => opts.Discovery.IncludeType<FileMessageHandler>(),
            withStore: false);

        var options = await withFilesAsync(sender);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => receiver.MessageBus()
            .InvokeAsync(new FileMessage("no store"), options, TestContext.Current.CancellationToken));

        exception.Message.ShouldContain("UseClaimCheck()");
    }

    [Fact]
    public async Task the_handler_of_a_batch_is_refused_them()
    {
        using var host = await hostAsync(opts =>
        {
            opts.Discovery.IncludeType<BatchedFileMessageHandler>();
            opts.BatchMessagesOf<BatchedFileMessage>(x => x.TriggerTime = 50.Milliseconds());
        });

        var options = await withFilesAsync(host);
        var session = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .WaitForMessageToBeDeadLettered<BatchedFileMessage[]>()
            .SendMessageAndWaitAsync(new BatchedFileMessage("batched"), options);

        session.AllExceptions().OfType<InvalidOperationException>().First().Message
            .ShouldContain("one at a time");
        theFilesRead.By<BatchedFileMessageHandler>().ShouldBeEmpty();

        // With no files among them there is nothing to confuse
        await host.TrackActivity().WaitForMessageToBeReceivedAt<BatchedFileMessage[]>(host)
            .SendMessageAndWaitAsync(new BatchedFileMessage("plain"));
        theFilesRead.By<BatchedFileMessageHandler>().ShouldBe([""]);
    }
}

/// <summary>What each handler was given, in words.</summary>
public class FilesRead
{
    private readonly ConcurrentQueue<(Type Handler, string Files)> _read = new();

    public string[] By<T>() => _read.Where(x => x.Handler == typeof(T)).Select(x => x.Files).ToArray();

    public async Task ReadAsync<T>(IMessageAttachments attachments, CancellationToken cancellation)
    {
        var files = new List<string>();
        foreach (var file in attachments.Files)
        {
            await using var stream = await attachments.OpenAsync(file.Name, cancellation);
            using var reader = new StreamReader(stream);
            files.Add($"{file.Name} ({file.ContentType}): {await reader.ReadToEndAsync(cancellation)}");
        }

        _read.Enqueue((typeof(T), string.Join("; ", files)));
    }
}

public record FileMessage(string Name, int FailedAttempts = 0);

public class FileMessageHandler
{
    public static async Task Handle(FileMessage message, IMessageAttachments attachments, Envelope envelope,
        FilesRead read, CancellationToken cancellation)
    {
        await read.ReadAsync<FileMessageHandler>(attachments, cancellation);

        if (envelope.Attempts <= message.FailedAttempts)
        {
            throw new BadImageFormatException("Not this time");
        }
    }
}

public class AnotherFileMessageHandler
{
    public static Task Handle(FileMessage message, IMessageAttachments attachments, FilesRead read,
        CancellationToken cancellation)
        => read.ReadAsync<AnotherFileMessageHandler>(attachments, cancellation);
}

public record ForwardFiles;

public class ForwardFilesHandler
{
    public static async Task<object> Handle(ForwardFiles message, IMessageAttachments attachments,
        IClaimCheckStore store, CancellationToken cancellation)
    {
        var options = new DeliveryOptions();
        foreach (var file in attachments.Files)
        {
            options.Attach(file);
        }

        await store.AttachAsync(options, "notes.txt",
            (target, token) => target.WriteAsync(Encoding.UTF8.GetBytes("from the handler"), token).AsTask(),
            "text/plain", cancellation);

        return new FileMessage("forwarded").WithDeliveryOptions(options);
    }
}

public record BatchedFileMessage(string Name);

public class BatchedFileMessageHandler
{
    public static Task Handle(BatchedFileMessage[] messages, IMessageAttachments attachments, FilesRead read,
        CancellationToken cancellation)
        => read.ReadAsync<BatchedFileMessageHandler>(attachments, cancellation);
}
