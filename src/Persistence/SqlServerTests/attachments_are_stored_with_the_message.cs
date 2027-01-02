using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.SqlServer;

namespace SqlServerTests;

/// <summary>
/// A message waits in the database, and the application that sent it has stopped by the time it is handled. What is
/// attached to it is in the claim check store, and the message's headers, which are kept with it, say where.
/// </summary>
public class attachments_are_stored_with_the_message : IDisposable
{
    private const string Schema = "attachments";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "wolverine-attachment-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    private async Task<IHost> startAsync(StoredFile file, Action<WolverineOptions> configure)
    {
        return await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery().IncludeType<StoredFileMessageHandler>();
            opts.Services.AddSingleton(file);

            opts.UseClaimCheck(x => x.UseFileSystem(_directory));
            opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
            opts.Policies.UseDurableLocalQueues();
            opts.Durability.Mode = DurabilityMode.Solo;

            configure(opts);
        }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task and_read_by_another_process_later()
    {
        var file = new StoredFile();

        using (var sender = await startAsync(file, opts =>
               {
                   // This one never gets to the message
                   opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                   opts.Durability.ScheduledJobPollingTime = 1.Hours();
               }))
        {
            await sender.ResetResourceState(TestContext.Current.CancellationToken);

            var store = sender.Services.GetRequiredService<IClaimCheckStore>();
            var options = new DeliveryOptions { ScheduleDelay = 500.Milliseconds() };
            await store.AttachAsync(options, "Überweisung.txt", new MemoryStream("the file"u8.ToArray()), "text/plain",
                TestContext.Current.CancellationToken);
            await sender.MessageBus().SendAsync(new StoredFileMessage(), options);

            await sender.StopAsync(TestContext.Current.CancellationToken);
        }

        file.Content.Task.IsCompleted.ShouldBeFalse();

        using var receiver = await startAsync(file, opts =>
        {
            opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
            opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();
        });

        (await file.Content.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken))
            .ShouldBe("Überweisung.txt: the file");
    }
}

public class StoredFile
{
    public TaskCompletionSource<string> Content { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public record StoredFileMessage;

public class StoredFileMessageHandler
{
    public static async Task Handle(StoredFileMessage message, IMessageAttachments attachments, StoredFile file,
        CancellationToken cancellation)
    {
        var name = attachments.Files.Single().Name;
        await using var stream = await attachments.OpenAsync(name, cancellation);
        using var reader = new StreamReader(stream);

        file.Content.TrySetResult($"{name}: {await reader.ReadToEndAsync(cancellation)}");
    }
}
