using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace ActorTests.Marten;

// GH-5666. The fan-in pattern of the saga docs, as an actor: every reply for one backup waits in that backup's mailbox
// and runs one at a time, so 25 replies arriving together never fight over the saga document. No IRevisioned retry
// policy and no partitioning rules for the reply types are configured here, on purpose
public class fan_in_actor_5666 : IAsyncLifetime
{
    private const string Schema = "fan_in_actor_5666";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        FileShare.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                #region sample_fan_in_actor_configuration

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                // The backup actors live on four slots. Each slot belongs to one node at a time,
                // and each actor in it has a mailbox of its own
                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("backups", 4)));

                // A file that can't be read isn't worth retrying
                opts.OnException<IOException>().MoveToErrorQueue();

                #endregion

                // GH-6345 is fixed, so the actor hears about a failed step without this. Kept so this test's behaviour
                // is unchanged from when it was written
                opts.PublishFaultEvents();

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<BackupActor>()
                    .IncludeType(typeof(FileCopier));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task every_reply_is_counted_once_and_the_backup_finishes()
    {
        var files = Enumerable.Range(1, 25).Select(i => $"/share/file{i}.txt").ToArray();
        FileShare.Unreadable.Add("/share/file7.txt");

        var backupId = Guid.NewGuid();
        // file7's copy fails on purpose
        await _host.TrackActivity().IncludeExternalTransports().Timeout(60.Seconds()).DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new BackUpFolder(backupId, files));

        var finished = FileShare.Finished.ShouldHaveSingleItem();
        finished.BackupId.ShouldBe(backupId);
        finished.FilesCopied.ShouldBe(24);
        finished.TotalBytes.ShouldBe(24 * 100);
        finished.Failed.ShouldBe(["/share/file7.txt"]);
    }

    [Fact]
    public async Task twenty_five_replies_at_once_need_no_retries()
    {
        var files = Enumerable.Range(1, 25).Select(i => $"/share/file{i}.txt").ToArray();
        var backupId = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(60.Seconds())
            .SendMessageAndWaitAsync(new BackUpFolder(backupId, files));

        FileShare.Finished.ShouldHaveSingleItem().FilesCopied.ShouldBe(25);
    }

    [Fact]
    public async Task an_empty_folder_finishes_at_once()
    {
        var backupId = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new BackUpFolder(backupId, []));

        FileShare.Finished.ShouldHaveSingleItem().FilesCopied.ShouldBe(0);
    }
}

#region sample_fan_in_actor

public record BackUpFolder([property: SagaIdentity] Guid BackupId, string[] Files);

// The work for one file, done by an ordinary handler wherever it runs
public record CopyFile(Guid BackupId, string Path);

// The reply, back to the actor that asked
public record FileCopied([property: SagaIdentity] Guid BackupId, string Path, long Bytes);

public record FolderBackedUp(Guid BackupId, int FilesCopied, long TotalBytes, string[] Failed);

// An actor is a saga with a mailbox: Wolverine runs this backup's messages one at a time, on the one
// node that owns it, so the replies below never race each other for the saga document
[Actor("backup")]
[WolverineIgnore] // Only so the other hosts in this test assembly, which don't use actors, still start
public class BackupActor : Actor, IRevisioned
{
    public Guid Id { get; set; }

    // The pending set. Removing a path as its reply arrives also makes a duplicate reply harmless
    public List<string> Pending { get; set; } = [];
    public List<string> Failed { get; set; } = [];
    public int FilesCopied { get; set; }
    public long TotalBytes { get; set; }

    public static (BackupActor, OutgoingMessages) Start(BackUpFolder command)
    {
        var backup = new BackupActor { Id = command.BackupId, Pending = [..command.Files] };

        // Fan out: one message per file
        var messages = new OutgoingMessages();
        messages.AddRange(command.Files.Select(file => new CopyFile(command.BackupId, file)));

        // Nothing will ever reply to an empty folder, so finish now
        if (command.Files.Length == 0) messages.Add(backup.finishWhenDone()!);

        return (backup, messages);
    }

    // Fan in
    public FolderBackedUp? Handle(FileCopied copied)
    {
        if (!Pending.Remove(copied.Path)) return null;

        FilesCopied++;
        TotalBytes += copied.Bytes;
        return finishWhenDone();
    }

    // A copy that failed for good comes back as its fault, into the same mailbox
    public FolderBackedUp? Handle(Fault<CopyFile> fault)
    {
        if (!Pending.Remove(fault.Message.Path)) return null;

        Failed.Add(fault.Message.Path);
        return finishWhenDone();
    }

    private FolderBackedUp? finishWhenDone()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new FolderBackedUp(Id, FilesCopied, TotalBytes, [..Failed]);
    }
}

#endregion

public static class FileCopier
{
    public static FileCopied Handle(CopyFile command)
    {
        if (FileShare.Unreadable.Contains(command.Path)) throw new IOException($"{command.Path} could not be read");
        return new FileCopied(command.BackupId, command.Path, 100);
    }

    public static void Handle(FolderBackedUp finished) => FileShare.Finished.Enqueue(finished);
}

public static class FileShare
{
    public static ConcurrentBag<string> Unreadable { get; private set; } = [];
    public static ConcurrentQueue<FolderBackedUp> Finished { get; private set; } = new();

    public static void Reset()
    {
        Unreadable = [];
        Finished = new ConcurrentQueue<FolderBackedUp>();
    }
}
