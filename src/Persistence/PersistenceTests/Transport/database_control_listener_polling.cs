using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Transports;
using Xunit;

namespace PersistenceTests.Transport;

public class database_control_listener_polling
{
    /// <summary>
    /// GH-6925. A poll only hands its work to the receiver, so by the time the first control message after a quiet
    /// spell is found the listener is already in its five second idle wait. The message that follows it, the agents to
    /// start for instance, waited for the rest of that.
    /// </summary>
    [Fact]
    public async Task the_first_message_after_a_quiet_spell_ends_the_idle_wait()
    {
        var database = Substitute.For<IMessageDatabase>();
        database.SchemaName.Returns("control");
        var transport = new DatabaseControlTransport(database, new WolverineOptions());
        var endpoint = (DatabaseControlEndpoint)transport.ControlEndpoint;

        var quietFor = Stopwatch.StartNew();
        var sinceTheMessage = new Stopwatch();
        var polledWhileIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polledAgain = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);

        var receiver = Substitute.For<IReceiver>();
        receiver.ReceivedAsync(Arg.Any<IListener>(), Arg.Any<Envelope>()).Returns(_ =>
        {
            if (sinceTheMessage.IsRunning)
            {
                polledAgain.TrySetResult(sinceTheMessage.Elapsed);
            }
            else if (quietFor.Elapsed > 10250.Milliseconds())
            {
                polledWhileIdle.TrySetResult();
            }

            return ValueTask.CompletedTask;
        });

        var listener = new DatabaseControlListener(transport, endpoint, receiver,
            NullLogger<DatabaseControlListener>.Instance, CancellationToken.None);

        await polledWhileIdle.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // What the poll does when it turns out to have found a message, once the loop is in its idle wait
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        sinceTheMessage.Start();
        listener.MarkActivity();

        var next = await polledAgain.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        await listener.StopAsync();

        next.ShouldBeLessThan(3.Seconds());

        // But not at once: the rows that were just found are still there until they have been delivered
        next.ShouldBeGreaterThan(500.Milliseconds());
    }
}
