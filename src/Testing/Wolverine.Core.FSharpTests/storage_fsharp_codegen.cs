using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Azure.Storage.Blobs;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using StackExchange.Redis;
using Wolverine.AmazonS3;
using Wolverine.AzureBlobStorage;
using Wolverine.Core.FSharpFixture.Storage;
using Wolverine.InMemory;
using Wolverine.Redis;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Core.FSharpTests;

// The code generation sets DynamicCodeBuilder.WithinCodegenCommand, a static, so nothing else may run beside it
[CollectionDefinition("CoreFSharp", DisableParallelization = true)]
public class CoreFSharpCollection;

/// <summary>
///     GH-6893. F# handlers (Wolverine.Core.FSharpFixture/Storage.fs) on the in-memory prototyping store, Redis, Amazon
///     S3 and Azure Blob Storage, rendered to F# and built in the fixture. The in-memory store needs no server, so its
///     handlers also run on that pre-generated F# under <see cref="TypeLoadMode.Static" />. Redis, S3 and Blob Storage
///     are only compile-gated here: running them needs Redis, LocalStack and Azurite, which the F# CI job does not start
/// </summary>
[Collection("CoreFSharp")]
public class storage_fsharp_codegen
{
    private readonly ITestOutputHelper _output;

    public storage_fsharp_codegen(ITestOutputHelper output)
    {
        _output = output;
    }

    private static readonly Type[] InMemoryHandlers =
    [
        typeof(AddMemoryNoteHandler), typeof(RenameMemoryNoteHandler), typeof(CountMemoryNotesHandler), typeof(TripSaga),
        typeof(DepositHandler), typeof(ReadBalanceHandler)
    ];

    private static readonly Type[] InMemoryMessages =
    [
        typeof(AddMemoryNote), typeof(RenameMemoryNote), typeof(CountMemoryNotes), typeof(StartTrip), typeof(FinishTrip),
        typeof(Deposit), typeof(ReadBalance)
    ];

    /// <summary>Shared by the generation and the run on the generated F#, so both build the same chains</summary>
    private static void configureInMemory(WolverineOptions opts)
    {
        opts.UseInMemoryStoreForPrototyping(store =>
            store.ConfigureProjections(x => x.Add(new MemoryAccountProjection(), ProjectionLifecycle.Inline)));

        opts.Policies.AutoApplyTransactions();
        opts.Discovery.DisableConventionalDiscovery();
        foreach (var type in InMemoryHandlers) opts.Discovery.IncludeType(type);
    }

    private static readonly Type[] StoreHandlers =
        [typeof(RedisQuoteHandler), typeof(RedisOrderSaga), typeof(S3InvoiceHandler), typeof(BlobReportHandler)];

    private static readonly Type[] StoreMessages =
    [
        typeof(QuoteRedis), typeof(RepriceRedis), typeof(StartRedisOrder), typeof(ShipRedisOrder),
        typeof(WriteS3Invoice), typeof(DeleteS3Invoice), typeof(WriteBlobReport), typeof(DeleteBlobReport)
    ];

    private static void configureStores(WolverineOptions opts)
    {
        // Never connected to: the generation only needs the clients to be registered
        opts.Services.AddSingleton<IConnectionMultiplexer>(_ => throw new NotSupportedException("Codegen only"));
        opts.Services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(new AnonymousAWSCredentials(),
            new AmazonS3Config { ServiceURL = "http://localhost:4566" }));
        opts.Services.AddSingleton(_ => new BlobServiceClient("UseDevelopmentStorage=true"));

        opts.UseRedisPersistence(redis =>
        {
            redis.Store<RedisQuote>(x => x.KeyFor = ctx => $"quote:{ctx.Id}");
            redis.Saga<RedisOrderSaga>(x => x.KeyFor = ctx => $"saga:order:{ctx.Id}");
        });

        opts.UseAmazonS3Persistence(s3 => s3.Store<S3Invoice>(x =>
        {
            x.BucketName = "fsharp-invoices";
            x.KeyFor = ctx => $"invoices/{ctx.Id}.json";
        }));

        opts.UseAzureBlobStoragePersistence(blobs => blobs.Store<BlobReport>(x =>
        {
            x.ContainerName = "fsharp-reports";
            x.BlobNameFor = ctx => $"reports/{ctx.Id}.json";
        }));

        opts.Discovery.DisableConventionalDiscovery();
        foreach (var type in StoreHandlers) opts.Discovery.IncludeType(type);
    }

    private static string generate(Action<WolverineOptions> configure, Type[] messageTypes)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseEnvironment(Environments.Development)
                .UseWolverine(configure)
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            foreach (var messageType in messageTypes)
            {
                var chain = handlerGraph.ChainFor(messageType)
                            ?? throw new InvalidOperationException($"No handler chain was built for {messageType.Name}.");
                ((ICodeFile)chain).AssembleTypes(generatedAssembly);
            }

            return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    [Fact]
    public async Task storage_handlers_render_fsharp_that_compiles()
    {
        var inMemory = generate(configureInMemory, InMemoryMessages);
        File.WriteAllText(fixtureFile("InMemoryGenerated.fs"), inMemory);
        _output.WriteLine(inMemory);

        var stores = generate(configureStores, StoreMessages);
        File.WriteAllText(fixtureFile("StoresGenerated.fs"), stores);
        _output.WriteLine(stores);

        var (exitCode, output) = await runDotnetAsync($"build \"{fixtureFile("Wolverine.Core.FSharpFixture.fsproj")}\" -c Debug --nologo");
        if (exitCode != 0 && (output.Contains("FS0193") || output.Contains("internal error")
                                                        || output.Contains("being used by another process")
                                                        || output.Contains("MSB3883")))
        {
            (exitCode, output) = await runDotnetAsync($"build \"{fixtureFile("Wolverine.Core.FSharpFixture.fsproj")}\" -c Debug --nologo");
        }

        _output.WriteLine(output);
        exitCode.ShouldBe(0);
    }

    [Fact]
    public async Task in_memory_store_handlers_run_on_pre_generated_fsharp()
    {
        // The prototyping store refuses to start in Production, the generic host's default
        using var host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Development)
            .UseWolverine(opts =>
            {
                configureInMemory(opts);

                // The F# the storage compile gate generates, compiled into the fixture assembly
                opts.ApplicationAssembly = Assembly.Load("Wolverine.Core.FSharpFixture");
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
            })
            .StartAsync(TestContext.Current.CancellationToken);

        StorageSink.reset();

        var noteId = Guid.NewGuid();
        await host.InvokeMessageAndWaitAsync(new AddMemoryNote(noteId, "draft"));
        await host.InvokeMessageAndWaitAsync(new RenameMemoryNote(noteId, "final"));
        await host.InvokeMessageAndWaitAsync(new CountMemoryNotes("final"));

        var tripId = Guid.NewGuid();
        await host.InvokeMessageAndWaitAsync(new StartTrip(tripId));
        await host.InvokeMessageAndWaitAsync(new FinishTrip(tripId));

        var accountId = Guid.NewGuid();
        await using (var session = host.Services.GetRequiredService<JasperFx.Events.Documents.IDocumentSessionFactory>()
                         .LightweightSession())
        {
            session.Events.StartStream<MemoryAccount>(accountId, new AccountOpened(10m));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await host.InvokeMessageAndWaitAsync(new Deposit(accountId, 5m));
        await host.InvokeMessageAndWaitAsync(new ReadBalance(accountId));

        StorageSink.all().ShouldBe([
            "count 1 True 1",
            "trip started",
            "trip finished after 1 leg(s)",
            "balance 15"
        ]);
    }

    private static string fixtureFile(string fileName, [CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Core.FSharpFixture", fileName);
    }

    private static async Task<(int ExitCode, string Output)> runDotnetAsync(string arguments)
    {
        var info = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = Process.Start(info)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, stdout + stderr);
    }
}
