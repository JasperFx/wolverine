using System.Text.Json;
using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace Wolverine.Http.Tests.OperationStatus;

// GH-6284. The generated status endpoint reads the saga through the saga's own storage
public abstract class operation_status_saga_storage_6284 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    protected abstract void configureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(ExportJob).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<ExportJob>();

            configureStorage(opts);

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the export endpoint", t => t != typeof(ExportEndpoint));
                q.Includes.WithCondition("The export endpoint", t => t == typeof(ExportEndpoint));
            })));

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<string> startAsync(Guid id)
    {
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new StartExport(id, "orders.csv")).ToUrl("/exports");
            x.StatusCodeShouldBe(202);
        });

        return result.Context.Response.Headers.Location.ToString();
    }

    private async Task<JsonElement> statusAsync(string location, int statusCode = 200)
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(statusCode);
        });

        using var body = JsonDocument.Parse(await result.ReadAsTextAsync());
        return body.RootElement.Clone();
    }

    [Fact]
    public async Task a_saga_goes_from_running_to_completed()
    {
        var id = Guid.NewGuid();
        var location = await startAsync(id);
        location.ShouldBe($"/exports/{id}/status");

        (await statusAsync(location)).GetProperty("status").GetString().ShouldBe("Running");

        await _host.InvokeMessageAndWaitAsync(new ExportWritten(id, 1200));

        var completed = await statusAsync(location);
        completed.GetProperty("status").GetString().ShouldBe("Completed");
        completed.GetProperty("result").GetProperty("rows").GetInt32().ShouldBe(1200);
        completed.GetProperty("result").GetProperty("file").GetString().ShouldBe("orders.csv");
    }

    [Fact]
    public async Task a_failed_saga_is_its_problem_details()
    {
        var id = Guid.NewGuid();
        var location = await startAsync(id);

        await _host.InvokeMessageAndWaitAsync(new ExportFailed(id, "Disk full"));

        var result = await _host.Scenario(x =>
        {
            x.Get.Url(location);
            x.StatusCodeShouldBe(500);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await result.ReadAsJsonAsync<ProblemDetails>())!.Detail.ShouldBe("Disk full");
    }

    [Fact]
    public async Task an_unknown_id_is_a_404()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url($"/exports/{Guid.NewGuid()}/status");
            x.StatusCodeShouldBe(404);
        });
    }
}

public class operation_status_with_marten_sagas_6284 : operation_status_saga_storage_6284
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "operation_status_marten";
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine();
    }
}

public class operation_status_with_postgresql_sagas_6284 : operation_status_saga_storage_6284
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "operation_status_pg");
        opts.AddSagaType<ExportJob>("export_jobs");
    }
}

public record StartExport(Guid ExportId, string File);

public record ExportWritten(Guid Id, int Rows);

public record ExportFailed(Guid Id, string Reason);

public record ExportResult(string File, int Rows);

#region sample_operation_status_with_retained_saga
// Retained for a day after it completes, so its status endpoint can still report the result
[RetainWhenCompleted(Days = 1)]
public class ExportJob : Saga, IOperationStatus<ExportResult>
{
    public Guid Id { get; set; }
    public string File { get; set; } = null!;

    public OperationState Status { get; set; } = OperationState.Running;
    public ExportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(ExportWritten message)
    {
        Status = OperationState.Completed;
        Result = new ExportResult(File, message.Rows);
        MarkCompleted();
    }

    public void Handle(ExportFailed message)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails { Title = "The export failed", Detail = message.Reason };
        MarkCompleted();
    }
}
#endregion

public static class ExportEndpoint
{
    [WolverinePost("/exports")]
    public static (AcceptedOperation<ExportJob>, ExportJob) Post(StartExport command)
    {
        var job = new ExportJob { Id = command.ExportId, File = command.File };
        return (new AcceptedOperation<ExportJob>(job.Id), job);
    }
}
