using System.Runtime.CompilerServices;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Xunit;

namespace CoreTests.Acceptance;

// GH-7052. A streaming handler that loads something and then returns its stream: when the load failed and a retry
// rule matched, StreamAsync<T>() ended with no items and no error, because the stream path ignored the TryAgain the
// invocation returned. It now retries as InvokeAsync<T>() does, and an exception left after the retries reaches the
// caller, on both executors (InvokeTracingMode.Lightweight and Full)
public record LoadThenStream(Guid Id, int FailuresBeforeLoad);

public record LoadedItem(int Value);

public class StreamLoadAttempts
{
    private readonly Dictionary<Guid, int> _attempts = new();

    public int AttemptOf(Guid id)
    {
        lock (_attempts)
        {
            _attempts[id] = _attempts.GetValueOrDefault(id) + 1;
            return _attempts[id];
        }
    }

    public int AttemptsFor(Guid id)
    {
        lock (_attempts) return _attempts.GetValueOrDefault(id);
    }
}

public static class LoadThenStreamHandler
{
    // Not an iterator itself: the load runs, and fails, before the stream is returned
    public static IAsyncEnumerable<LoadedItem> Handle(LoadThenStream command, StreamLoadAttempts attempts)
    {
        if (attempts.AttemptOf(command.Id) <= command.FailuresBeforeLoad)
        {
            throw new TimeoutException("The load timed out");
        }

        return items();
    }

    private static async IAsyncEnumerable<LoadedItem> items([EnumeratorCancellation] CancellationToken token = default)
    {
        for (var i = 0; i < 3; i++)
        {
            await Task.Yield();
            yield return new LoadedItem(i);
        }
    }
}

public class a_stream_that_fails_before_it_starts_7052
{
    private static async Task<IHost> hostAsync(InvokeTracingMode tracing, StreamLoadAttempts attempts)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LoadThenStreamHandler));
                opts.Services.AddSingleton(attempts);
                opts.InvokeTracing = tracing;
                opts.OnException<TimeoutException>().RetryTimes(3);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(InvokeTracingMode.Lightweight)]
    [InlineData(InvokeTracingMode.Full)]
    public async Task a_load_that_fails_once_is_retried_and_the_stream_answers(InvokeTracingMode tracing)
    {
        var attempts = new StreamLoadAttempts();
        using var host = await hostAsync(tracing, attempts);
        var command = new LoadThenStream(Guid.NewGuid(), 1);

        var items = new List<LoadedItem>();
        await foreach (var item in host.MessageBus().StreamAsync<LoadedItem>(command, TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        items.Select(x => x.Value).ShouldBe([0, 1, 2]);
        attempts.AttemptsFor(command.Id).ShouldBe(2);
    }

    [Theory]
    [InlineData(InvokeTracingMode.Lightweight)]
    [InlineData(InvokeTracingMode.Full)]
    public async Task a_load_that_fails_past_its_retries_reaches_the_caller(InvokeTracingMode tracing)
    {
        var attempts = new StreamLoadAttempts();
        using var host = await hostAsync(tracing, attempts);
        var command = new LoadThenStream(Guid.NewGuid(), 100);

        await Should.ThrowAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in host.MessageBus().StreamAsync<LoadedItem>(command, TestContext.Current.CancellationToken))
            {
            }
        });

        // The first attempt and three retries
        attempts.AttemptsFor(command.Id).ShouldBe(4);
    }
}
