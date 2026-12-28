using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

/// <summary>
/// GH-7033. The ExecutionFinished record of an execution that threw carries its exception. An invoked message gets no
/// MessageFailed record, so that record is the only place a tracked session learns its handler threw. One attempt's
/// exception is not an exception detected: a retry may still recover, and an invoke's caller may have handled it, so
/// <c>AllExceptions()</c> leaves it out as before.
/// </summary>
public class a_failed_execution_records_its_exception_7033
{
    [Fact]
    public async Task an_invoked_message_whose_handler_threw_records_the_exception_on_its_execution()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ExecutionHandler7033));
            }).StartAsync(TestContext.Current.CancellationToken);

        var session = await host.TrackActivity().Timeout(10.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
            {
                try
                {
                    await bus.InvokeAsync(new RefusedCall7033());
                }
                catch (CallRefused7033)
                {
                }
            }));

        var finished = session.AllRecordsInOrder(MessageEventType.ExecutionFinished).ShouldHaveSingleItem();
        finished.Exception.ShouldBeOfType<CallRefused7033>();

        // The caller handled it, so it is not an exception detected
        session.AllExceptions().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_invoked_message_that_worked_records_no_exception_on_its_execution()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ExecutionHandler7033));
            }).StartAsync(TestContext.Current.CancellationToken);

        var session = await host.TrackActivity().Timeout(10.Seconds()).InvokeMessageAndWaitAsync(new WorkingCall7033());

        session.AllRecordsInOrder(MessageEventType.ExecutionFinished).ShouldHaveSingleItem().Exception.ShouldBeNull();
    }

    [Fact]
    public async Task a_queued_message_that_succeeds_on_a_retry_records_the_failed_attempt_and_the_session_still_passes()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ExecutionHandler7033));
                opts.OnException<FlakyFailure7033>().RetryTimes(1);
            }).StartAsync(TestContext.Current.CancellationToken);

        // Asserts on exceptions detected, as by default: the failed first attempt is not one
        var session = await host.TrackActivity().Timeout(10.Seconds())
            .SendMessageAndWaitAsync(new FlakyCall7033(Guid.NewGuid()));

        var finished = session.AllRecordsInOrder(MessageEventType.ExecutionFinished);
        finished.Length.ShouldBe(2);
        finished[0].Exception.ShouldBeOfType<FlakyFailure7033>();
        finished[1].Exception.ShouldBeNull();

        session.AllExceptions().ShouldBeEmpty();
    }
}

public record RefusedCall7033;

public record WorkingCall7033;

public record FlakyCall7033(Guid Id);

public class CallRefused7033() : Exception("The call was refused");

public class FlakyFailure7033() : Exception("Not this time");

public static class ExecutionHandler7033
{
    private static readonly HashSet<Guid> _failedOnce = new();

    public static void Handle(RefusedCall7033 message) => throw new CallRefused7033();

    public static void Handle(WorkingCall7033 message)
    {
    }

    public static void Handle(FlakyCall7033 message)
    {
        lock (_failedOnce)
        {
            if (_failedOnce.Add(message.Id)) throw new FlakyFailure7033();
        }
    }
}
