using System.Text.Json;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Persistence.Sagas;

// GH-6346: the undo stack reads its entries back by Wolverine's message type name, through the same registry as the
// inbox, so a message type alias keeps a running saga's stack readable after an undo message (or the reply that
// confirms it) is renamed or moved. Entries written before carry only the .NET type name, and still read
public class undo_stack_reads_by_message_type_name_6346
{
    // What the undo message and its reply were called before they were moved into another namespace and renamed
    private const string OldUndoName = "Retired.Seating.FreeTheSeats";
    private const string OldUndoDotNetType = "Retired.Seating.FreeTheSeats, Retired.Seating";
    private const string OldReplyName = "Retired.Seating.SeatsFreed";
    private const string OldReplyDotNetType = "Retired.Seating.SeatsFreed, Retired.Seating";

    private static async Task<IHost> hostAsync(Action<WolverineOptions>? configure = null)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SeatingSaga))
                    .IncludeType(typeof(SeatingDesk));
                configure?.Invoke(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    // The renamed types keep their old names as aliases, as they would for the inbox or the scheduled store
    private static void aliasTheOldNames(WolverineOptions opts)
    {
        opts.RegisterMessageType(typeof(ReleaseSeats), OldUndoName);
        opts.RegisterMessageType(typeof(SeatsReleased), OldReplyName);
    }

    private static Task<ITrackedSession> sendAsync(IHost host, object message)
        => host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(15.Seconds()).SendMessageAndWaitAsync(message);

    private static SeatingSaga saga(IHost host, Guid id)
        => host.Services.GetRequiredService<InMemorySagaPersistor>().Load<SeatingSaga>(id)!;

    // The saga's stack as it was stored, then read back with the saga: each entry rewritten by the test as an earlier
    // build of the application (or of Wolverine) wrote it
    private static void storedEarlier(IHost host, Guid id, Action<Dictionary<string, object?>> rewrite)
    {
        var seating = saga(host, id);
        var entries = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(JsonSerializer.Serialize(seating.UndoStack))!;
        foreach (var entry in entries) rewrite(entry);
        seating.UndoStack = JsonSerializer.Deserialize<List<UndoEntry>>(JsonSerializer.Serialize(entries))!;
    }

    private static void renamedUndoMessage(Dictionary<string, object?> entry)
    {
        entry[nameof(UndoEntry.MessageType)] = OldUndoName;
        entry[nameof(UndoEntry.DotNetType)] = OldUndoDotNetType;
    }

    private static void renamedReply(Dictionary<string, object?> entry)
    {
        entry[nameof(UndoEntry.ConfirmedByMessageType)] = OldReplyName;
        entry[nameof(UndoEntry.ConfirmedBy)] = OldReplyDotNetType;
    }

    // Before GH-6346 an entry had no ConfirmedByMessageType, and was read back by its .NET type names alone
    private static void writtenBeforeTheMessageTypeName(Dictionary<string, object?> entry)
    {
        entry[nameof(UndoEntry.MessageType)] = "";
        entry.Remove(nameof(UndoEntry.ConfirmedByMessageType));
    }

    [Fact]
    public void a_new_entry_carries_both_names_of_the_undo_message_and_its_reply()
    {
        var entry = UndoEntry.For(new ReleaseSeats(Guid.NewGuid()), "seats", typeof(SeatsReleased));

        entry.MessageType.ShouldBe(typeof(ReleaseSeats).ToMessageTypeName());
        entry.DotNetType.ShouldBe($"{typeof(ReleaseSeats).FullName}, {typeof(ReleaseSeats).Assembly.GetName().Name}");
        entry.ConfirmedByMessageType.ShouldBe(typeof(SeatsReleased).ToMessageTypeName());
        entry.ConfirmedBy.ShouldBe($"{typeof(SeatsReleased).FullName}, {typeof(SeatsReleased).Assembly.GetName().Name}");
    }

    [Fact]
    public async Task a_running_saga_whose_undo_message_was_renamed_and_aliased_still_unwinds()
    {
        using var host = await hostAsync(aliasTheOldNames);
        var id = Guid.NewGuid();

        await sendAsync(host, new ReserveSeats(id));
        storedEarlier(host, id, renamedUndoMessage);

        var session = await sendAsync(host, new AbandonSeating(id));

        session.Executed.SingleMessage<ReleaseSeats>().SeatingSagaId.ShouldBe(id);
        saga(host, id).UndoStack.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_running_saga_whose_undo_message_was_renamed_and_aliased_still_unwinds_sequentially()
    {
        using var host = await hostAsync(aliasTheOldNames);
        var id = Guid.NewGuid();

        await sendAsync(host, new ReserveSeats(id));
        storedEarlier(host, id, renamedUndoMessage);

        var session = await sendAsync(host, new SeatTheGuests(id));

        session.Executed.SingleMessage<ReleaseSeats>().SeatingSagaId.ShouldBe(id);
        var seating = saga(host, id);
        seating.Status.ShouldBe(SagaStatus.Compensated);
        seating.UndoStack.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_running_saga_whose_confirming_reply_was_renamed_and_aliased_still_unwinds()
    {
        using var host = await hostAsync(aliasTheOldNames);
        var id = Guid.NewGuid();

        await sendAsync(host, new ReserveSeats(id));
        storedEarlier(host, id, renamedReply);

        var session = await sendAsync(host, new SeatTheGuests(id));

        // The undo message asked for the renamed reply, and the reply confirmed it
        session.Executed.SingleEnvelope<ReleaseSeats>().ReplyRequested.ShouldBe(typeof(SeatsReleased).ToMessageTypeName());
        var seating = saga(host, id);
        seating.Status.ShouldBe(SagaStatus.Compensated);
        seating.UndoStack.ShouldBeEmpty();
        seating.CompensationLog.Single().Undone!.Single().Step.ShouldBe("seats");
    }

    [Fact]
    public async Task an_entry_written_before_the_message_type_name_still_reads()
    {
        using var host = await hostAsync();
        var id = Guid.NewGuid();

        await sendAsync(host, new ReserveSeats(id));
        storedEarlier(host, id, writtenBeforeTheMessageTypeName);

        var session = await sendAsync(host, new AbandonSeating(id));

        session.Executed.SingleMessage<ReleaseSeats>().SeatingSagaId.ShouldBe(id);
    }

    [Fact]
    public async Task an_entry_written_before_the_message_type_name_still_reads_its_confirming_reply()
    {
        using var host = await hostAsync();
        var id = Guid.NewGuid();

        await sendAsync(host, new ReserveSeats(id));
        storedEarlier(host, id, writtenBeforeTheMessageTypeName);
        saga(host, id).UndoStack.Single().ConfirmedByMessageType.ShouldBeNull();

        var session = await sendAsync(host, new SeatTheGuests(id));

        session.Executed.SingleEnvelope<ReleaseSeats>().ReplyRequested.ShouldBe(typeof(SeatsReleased).ToMessageTypeName());
        saga(host, id).Status.ShouldBe(SagaStatus.Compensated);
    }

    [Fact]
    public void an_entry_whose_names_are_unknown_says_how_to_alias_them()
    {
        var entry = UndoEntry.For(new ReleaseSeats(Guid.NewGuid()), "seats", typeof(SeatsReleased));
        entry.MessageType = OldUndoName;
        entry.DotNetType = OldUndoDotNetType;

        var ex = Should.Throw<InvalidOperationException>(() => entry.ToMessage(new WolverineOptions().HandlerGraph));
        ex.Message.ShouldContain(OldUndoName);
        ex.Message.ShouldContain("RegisterMessageType");
    }
}

public record ReserveSeats(Guid SeatingSagaId);

// The undo message and the reply that confirms it: once Retired.Seating.FreeTheSeats and Retired.Seating.SeatsFreed
public record ReleaseSeats(Guid SeatingSagaId);

public record SeatsReleased(Guid SeatingSagaId);

public record AbandonSeating(Guid SeatingSagaId);

public record SeatTheGuests(Guid SeatingSagaId);

public record SeatGuests(Guid SeatingSagaId);

[TerminalFailure]
public class NoTablesLeftException() : Exception("There are no tables left");

[WolverineIgnore]
public class SeatingDesk
{
    public static SeatsReleased Handle(ReleaseSeats command) => new(command.SeatingSagaId);

    public static void Handle(SeatGuests command) => throw new NoTablesLeftException();
}

[WolverineIgnore]
public class SeatingSaga : CompensatingSaga
{
    public Guid Id { get; set; }

    // Nothing else is sent, so the entry is confirmed at once
    public static SeatingSaga Start(ReserveSeats command)
    {
        var seating = new SeatingSaga { Id = command.SeatingSagaId };
        seating.PushUndo(new ReleaseSeats(command.SeatingSagaId), "seats", confirmedBy: typeof(SeatsReleased));
        return seating;
    }

    public OutgoingMessages Handle(AbandonSeating abandon) => UndoMessages();

    public SeatGuests Handle(SeatTheGuests seat) => new(Id);

    public UndoSequence Compensate(SeatGuests failed, RemoteFailure<NoTablesLeftException> ex) => UndoSequentially();
}
