using System.Collections.Concurrent;
using System.Text.Json;
using Alba;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.Http.Tests.OperationStatus;

// GH-6483. A saga that backs a status endpoint keeps its completed instances (GH-5572 saga retention) for
// WolverineHttpOptions.OperationStatusRetention, one day by default, so a polling client sees running, then the result,
// not running, then 404. ImportJob has no [RetainWhenCompleted] of its own.
public abstract class operation_status_retention_6483 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    protected abstract void configureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        _host = await OperationStatusRetentionHost.StartAsync(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            configureStorage(opts);
            opts.Services.AddResourceSetupOnStartup();
        }, typeof(ImportJob), typeof(ImportEndpoint));

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<string> startAsync(Guid id)
    {
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new StartImport(id, "customers.csv")).ToUrl("/imports");
            x.StatusCodeShouldBe(202);
        });

        return result.Context.Response.Headers.Location.ToString();
    }

    private async Task<(JsonElement Body, string RetryAfter)> statusAsync(string location)
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(200);
        });

        using var body = JsonDocument.Parse(await result.ReadAsTextAsync());
        return (body.RootElement.Clone(), result.Context.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public void the_status_endpoint_implies_a_day_of_retention()
    {
        SagaRetention.For(typeof(ImportJob), _host.GetRuntime().Options).ShouldBe(1.Days());
    }

    [Fact]
    public async Task running_then_completed_with_the_result_and_still_readable()
    {
        var id = Guid.NewGuid();
        var location = await startAsync(id);

        var running = await statusAsync(location);
        running.Body.GetProperty("status").GetString().ShouldBe("Running");
        running.RetryAfter.ShouldBe("5");

        await _host.InvokeMessageAndWaitAsync(new ImportFinished(id, 420));

        // Read more than once: the completed saga stays until the retention period is over
        for (var i = 0; i < 2; i++)
        {
            var completed = await statusAsync(location);
            completed.Body.GetProperty("status").GetString().ShouldBe("Completed");
            completed.Body.GetProperty("result").GetProperty("rows").GetInt32().ShouldBe(420);
            completed.Body.GetProperty("result").GetProperty("file").GetString().ShouldBe("customers.csv");
            completed.RetryAfter.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task failed_with_its_problem()
    {
        var id = Guid.NewGuid();
        var location = await startAsync(id);

        await _host.InvokeMessageAndWaitAsync(new ImportFailed(id, "Bad header row"));

        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(422);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = (await result.ReadAsJsonAsync<ProblemDetails>())!;
        problem.Title.ShouldBe("The import failed");
        problem.Detail.ShouldBe("Bad header row");
    }

    [Fact]
    public async Task a_completed_saga_that_still_says_running_is_reported_completed()
    {
        var id = Guid.NewGuid();
        var location = await startAsync(id);

        await _host.InvokeMessageAndWaitAsync(new ImportAbandoned(id));

        var completed = await statusAsync(location);
        completed.Body.GetProperty("status").GetString().ShouldBe("Completed");
        completed.RetryAfter.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_late_message_goes_to_not_found_and_leaves_the_result_alone()
    {
        var id = Guid.NewGuid();
        var location = await startAsync(id);
        await _host.InvokeMessageAndWaitAsync(new ImportFinished(id, 420));

        // The retained saga is completed, so this goes to NotFound, never to Handle
        await _host.InvokeMessageAndWaitAsync(new ImportFinished(id, 999));

        var completed = await statusAsync(location);
        completed.Body.GetProperty("result").GetProperty("rows").GetInt32().ShouldBe(420);
        ImportJobLog.LateFinishes.ShouldContain(id);
    }

    [Fact]
    public async Task the_sweep_deletes_it_after_the_period_and_then_it_is_a_404()
    {
        var token = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        var location = await startAsync(id);
        await _host.InvokeMessageAndWaitAsync(new ImportFinished(id, 420));

        var sweepers = _host.Services.GetServices<ISagaStoreDiagnostics>().OfType<ISagaRetentionSweeper>()
            .Where(x => x.SagaTypesForRetention().Contains(typeof(ImportJob)))
            .ToArray();
        sweepers.ShouldNotBeEmpty();

        // Still inside the period
        foreach (var sweeper in sweepers)
        {
            await sweeper.DeleteCompletedSagasAsync(typeof(ImportJob), DateTimeOffset.UtcNow.AddHours(-1), token);
        }

        (await statusAsync(location)).Body.GetProperty("status").GetString().ShouldBe("Completed");

        // Past it
        foreach (var sweeper in sweepers)
        {
            await sweeper.DeleteCompletedSagasAsync(typeof(ImportJob), DateTimeOffset.UtcNow.AddMinutes(1), token);
        }

        await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task the_retention_agent_runs_for_the_store()
    {
        var runtime = _host.GetRuntime();
        for (var i = 0; i < 100; i++)
        {
            if (runtime.Agents.AllRunningAgentUris().Any(x => x.Scheme == "wolverine-saga-retention")) return;
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        runtime.Agents.AllRunningAgentUris().Select(x => x.Scheme).ShouldContain("wolverine-saga-retention");
    }
}

public class operation_status_retention_with_marten_6483 : operation_status_retention_6483
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "operation_status_retention_marten";
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine();
    }
}

public class operation_status_retention_with_postgresql_6483 : operation_status_retention_6483
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "operation_status_retention_pg");
        opts.AddSagaType<ImportJob>("import_jobs");
    }
}

// GH-6483. Which retention wins, and sagas kept in memory
public class operation_status_retention_settings_6483
{
    [Fact]
    public async Task the_option_overrides_the_default()
    {
        await using var host = await OperationStatusRetentionHost.StartAsync(_ => { },
            [typeof(ImportJob), typeof(ImportEndpoint)],
            http => http.OperationStatusRetention = 3.Days());

        SagaRetention.For(typeof(ImportJob), host.GetRuntime().Options).ShouldBe(3.Days());
    }

    [Fact]
    public async Task null_turns_the_implied_retention_off()
    {
        await using var host = await OperationStatusRetentionHost.StartAsync(_ => { },
            [typeof(ImportJob), typeof(ImportEndpoint)],
            http => http.OperationStatusRetention = null);

        SagaRetention.For(typeof(ImportJob), host.GetRuntime().Options).ShouldBeNull();
    }

    [Fact]
    public async Task the_saga_types_own_retain_when_completed_wins()
    {
        await using var host = await OperationStatusRetentionHost.StartAsync(_ => { },
            [typeof(ExplicitlyRetainedImportJob), typeof(ExplicitlyRetainedImportEndpoint)],
            http => http.OperationStatusRetention = 3.Days());

        SagaRetention.For(typeof(ExplicitlyRetainedImportJob), host.GetRuntime().Options).ShouldBe(6.Hours());
    }

    [Fact]
    public async Task the_global_retain_completed_sagas_policy_wins()
    {
        await using var host = await OperationStatusRetentionHost.StartAsync(
            opts => opts.Policies.RetainCompletedSagas(2.Hours()),
            [typeof(ImportJob), typeof(ImportEndpoint)]);

        SagaRetention.For(typeof(ImportJob), host.GetRuntime().Options).ShouldBe(2.Hours());
    }

    [Fact]
    public async Task a_saga_kept_in_memory_logs_a_warning_and_is_a_404_once_it_completes()
    {
        var logs = new CapturingLoggerProvider();

        // No message store: the saga is kept in memory, which cannot retain it
        await using var host = await OperationStatusRetentionHost.StartAsync(_ => { },
            [typeof(ImportJob), typeof(ImportEndpoint)], logs: logs);

        var warning = logs.Messages.Where(x => x.Level == LogLevel.Warning)
            .Select(x => x.Message)
            .SingleOrDefault(x => x.Contains(typeof(ImportJob).FullName!));
        warning.ShouldNotBeNull();
        warning.ShouldContain("/imports/{id}/status");
        warning.ShouldContain("404");

        var id = Guid.NewGuid();
        var started = await host.Scenario(x =>
        {
            x.Post.Json(new StartImport(id, "customers.csv")).ToUrl("/imports");
            x.StatusCodeShouldBe(202);
        });
        var location = started.Context.Response.Headers.Location.ToString();

        await host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(200);
        });

        await host.InvokeMessageAndWaitAsync(new ImportFinished(id, 420));

        await host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task no_warning_for_a_durable_saga()
    {
        var logs = new CapturingLoggerProvider();

        await using var host = await OperationStatusRetentionHost.StartAsync(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "operation_status_retention_pg2");
                opts.AddSagaType<ImportJob>("import_jobs");
                opts.Services.AddResourceSetupOnStartup();
            },
            [typeof(ImportJob), typeof(ImportEndpoint)], logs: logs);

        logs.Messages.Where(x => x.Level == LogLevel.Warning)
            .ShouldNotContain(x => x.Message.Contains(typeof(ImportJob).FullName!));
    }
}

internal static class OperationStatusRetentionHost
{
    public static Task<IAlbaHost> StartAsync(Action<WolverineOptions> configure, params Type[] types)
        => StartAsync(configure, types, null);

    public static async Task<IAlbaHost> StartAsync(Action<WolverineOptions> configure, Type[] types,
        Action<WolverineHttpOptions>? configureHttp = null, CapturingLoggerProvider? logs = null)
    {
        var builder = WebApplication.CreateBuilder([]);
        if (logs != null) builder.Logging.AddProvider(logs);

        var sagaType = types.Single(x => x.CanBeCastTo<Saga>());
        var endpointType = types.Single(x => !x.CanBeCastTo<Saga>());

        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(ImportJob).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(sagaType);
            configure(opts);
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                q.Includes.WithCondition("The endpoint under test", t => t == endpointType);
            });

            configureHttp?.Invoke(opts);
        }));
    }
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider parent) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => parent.Messages.Enqueue((logLevel, formatter(state, exception)));
    }
}

public record StartImport(Guid ImportId, string File);

public record ImportFinished(Guid Id, int Rows);

public record ImportFailed(Guid Id, string Reason);

public record ImportAbandoned(Guid Id);

public record ImportResult(string File, int Rows);

#region sample_operation_status_with_implied_retention
// No [RetainWhenCompleted]: because ImportEndpoint returns AcceptedOperation<ImportJob>, a completed ImportJob is kept
// for WolverineHttpOptions.OperationStatusRetention (one day by default) so its status endpoint can report the result
public class ImportJob : Saga, IOperationStatus<ImportResult>
{
    public Guid Id { get; set; }
    public string File { get; set; } = null!;

    public OperationState Status { get; set; } = OperationState.Running;
    public ImportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(ImportFinished message)
    {
        Status = OperationState.Completed;
        Result = new ImportResult(File, message.Rows);
        MarkCompleted();
    }

    public void Handle(ImportFailed message)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails { Title = "The import failed", Detail = message.Reason, Status = 422 };
        MarkCompleted();
    }

    public void Handle(ImportAbandoned message)
    {
        // Status is left as it was: the status endpoint still reports a completed saga as completed
        MarkCompleted();
    }

    // A message for an import that already completed comes here, never to Handle()
    public static void NotFound(ImportFinished message)
    {
        ImportJobLog.LateFinishes.Enqueue(message.Id);
    }
}
#endregion

public static class ImportJobLog
{
    public static readonly ConcurrentQueue<Guid> LateFinishes = new();
}

public static class ImportEndpoint
{
    [WolverinePost("/imports")]
    public static (AcceptedOperation<ImportJob>, ImportJob) Post(StartImport command)
    {
        var job = new ImportJob { Id = command.ImportId, File = command.File };
        return (new AcceptedOperation<ImportJob>(job.Id), job);
    }
}

[RetainWhenCompleted(Hours = 6)]
public class ExplicitlyRetainedImportJob : Saga, IOperationStatus<ImportResult>
{
    public Guid Id { get; set; }
    public OperationState Status { get; set; } = OperationState.Running;
    public ImportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(ImportAbandoned message) => MarkCompleted();
}

public static class ExplicitlyRetainedImportEndpoint
{
    [WolverinePost("/explicit-imports")]
    public static (AcceptedOperation<ExplicitlyRetainedImportJob>, ExplicitlyRetainedImportJob) Post(StartImport command)
    {
        var job = new ExplicitlyRetainedImportJob { Id = command.ImportId };
        return (new AcceptedOperation<ExplicitlyRetainedImportJob>(job.Id), job);
    }
}
