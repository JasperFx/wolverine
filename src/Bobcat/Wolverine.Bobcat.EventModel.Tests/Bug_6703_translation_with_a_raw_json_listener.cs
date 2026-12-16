#if NET10_0
using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clock6703;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6703, from the Wolverine 7.2 HotelManagement rehearsal (take 2): a declared translation whose command a
/// <c>ReceiveRawJson&lt;T&gt;()</c> listener reads. The listener's derived translation slice used to count as the code behind
/// the declared one, so with the listener wired first nothing was scaffolded for it, and with the scaffold run first there
/// was no listener yet for #6685's raw-JSON contract test. Both orders now end with the handler skeleton, the pending
/// specification and the contract test. Each run here is what <c>wolverine scaffold --pending-specs</c> does over a host
/// built and never started: the merged model, the skeleton plan, then the specifications.
/// </summary>
public class Bug_6703_translation_with_a_raw_json_listener : IDisposable
{
    private const string ModelName = "Hotel6703";
    private const string Translation = "ExtendBookingWindow";
    private static readonly string ContractTest = EmlangSpecWriter.MethodName($"the Weekly clock sends {nameof(WeekElapsed6703)}");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-6703-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Hotel");
    private string specs => Path.Combine(_root, "Hotel.Specs");
    private string contracts => Path.Combine(specs, "Contracts", "RawJsonContracts.cs");

    private static void configure(WolverineOptions opts, bool listener, bool handler)
    {
        opts.ServiceName = ModelName;
        var discovery = opts.Discovery.DisableConventionalDiscovery();
        if (handler) discovery.IncludeType(typeof(WeekElapsed6703Handler));

        // What ReceiveRawJson<T>() does on the Kafka and NATS listeners, as GH-6603's tests have it
        if (listener)
        {
            ((ListenerConfiguration)opts.ListenAtPort(PortFinder.GetAvailablePort()))
                .DefaultIncomingMessage<WeekElapsed6703>()
                .ExternalSystem("Weekly clock");
        }

        opts.Services.AddEventModel(ModelName, m =>
            m.Translation(Translation).InChapter("Availability").Command<WeekElapsed6703>()
                .TriggeredBy("The weekly clock ticks", TriggerKind.External)
                .ExternalSystem("Weekly clock", ExternalSystemDirection.Inbound)
                .StartsStream<BookingWindow6703>().Emits<BookingWindowExtended6703>());
    }

    private sealed record Run(EventModelDescriptor Model, ScaffoldPlan Skeletons, PendingSpecResult Specs, IReadOnlyList<RawJsonListener> Listeners)
    {
        public EventModelSliceDescriptor Slice => Model.Slices.Single(x => x.Name == Translation);
        public IEnumerable<string> Written => Skeletons.Files.Select(x => x.RelativePath).Concat(Specs.Files.Select(x => x.RelativePath));
    }

    // As ScaffoldCommand does it, on a host built and never started: the skeletons as new files under the output, then the
    // pending specifications through the writer --pending-specs finds
    private async Task<Run> scaffold(bool listener, bool handler)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder().UseWolverine(opts => configure(opts, listener, handler)).Build();
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var options = host.Services.GetRequiredService<WolverineOptions>();
            var model = (await WolverineEventModelExport.AssembleSetAsync(host.Services)).Find(ModelName).ShouldNotBeNull();
            var resolve = ScaffoldCommand.TypeResolver.For(options, model);

            var plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = "Hotel",
                ResolveType = resolve,
                FileExists = path => File.Exists(Path.Combine(output, path)),
                WolverineHttp = true
            });

            foreach (var file in plan.Files.Where(x => x.InsertInto is null && x.AppendClass is null))
            {
                var path = Path.Combine(output, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path)) await File.WriteAllTextAsync(path, file.Code);
            }

            var listeners = ScaffoldCommand.RawJsonListenersOf(options);
            var result = new PendingSpecScaffolder().Scaffold(new PendingSpecRequest
            {
                Model = model,
                Plan = plan,
                RootNamespace = "Hotel",
                OutputDirectory = output,
                SpecsDirectory = specs,
                ResolveType = resolve,
                Store = "marten",
                ExternalTransports = ScaffoldCommand.ExternalTransportsOf(options),
                RawJsonListeners = listeners
            });

            return new Run(model, plan, result, listeners);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private IReadOnlyDictionary<string, string> filesOnDisk()
        => Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .ToDictionary(x => Path.GetRelativePath(_root, x).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);

    private static void shouldHaveTheSkeletonAndThePendingSpecification(Run run)
    {
        run.Skeletons.Files.ShouldContain(x => x.Code.Contains("WeekElapsed6703 command", StringComparison.Ordinal) ||
                                               x.Code.Contains("Handle(WeekElapsed6703", StringComparison.Ordinal),
            "the translation's handler skeleton");
        run.Specs.Notices.ShouldContain(x => x.Subject == Translation && x.Code == ScaffoldNoticeCodes.PendingSpec &&
                                             x.Message.StartsWith("pending specification", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- what counts as code behind the slice

    [Fact]
    public async Task a_wired_listener_is_not_code_behind_the_declared_translation()
    {
        var run = await scaffold(listener: true, handler: false);

        // The listener's derived translation folded into the declared one: its external system is on it, and there is no
        // second slice named for the listener
        run.Listeners.ShouldHaveSingleItem().MessageType.ShouldBe(typeof(WeekElapsed6703).FullName);
        run.Slice.ExternalSystems.ShouldContain(x => x.Name == "Weekly clock" && x.EndpointUri != null);
        run.Model.Slices.Count(x => x.CommandType?.Name == nameof(WeekElapsed6703)).ShouldBe(1);

        SliceScaffolder.IsDeclaredOnly(run.Slice).ShouldBeTrue();
    }

    [Fact]
    public async Task its_handler_is_code_behind_the_declared_translation()
    {
        var run = await scaffold(listener: true, handler: true);

        SliceScaffolder.IsDeclaredOnly(run.Slice).ShouldBeFalse();
        run.Skeletons.Files.ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- the two orders

    [Fact]
    public async Task listener_wired_first_with_no_handler_writes_the_skeleton_the_pending_specification_and_the_contract_test()
    {
        var run = await scaffold(listener: true, handler: false);

        shouldHaveTheSkeletonAndThePendingSpecification(run);

        File.Exists(contracts).ShouldBeTrue();
        File.ReadAllText(contracts).ShouldContain($"public void {ContractTest}()");
        run.Specs.Notices.ShouldContain(x => x.Subject == Translation &&
                                             x.Message.StartsWith($"pending raw-JSON contract test {ContractTest}", StringComparison.Ordinal));

        // The spec project's global usings bring the message's namespace in, so the test names it as the specifications do
        File.ReadAllText(contracts).ShouldContain("Assert.IsType<WeekElapsed6703>(");

        // A second run writes nothing more
        var before = filesOnDisk();
        var again = await scaffold(listener: true, handler: false);
        again.Specs.Files.ShouldBeEmpty();
        filesOnDisk().ShouldBe(before);
    }

    [Fact]
    public async Task scaffolded_first_then_the_listener_wired_adds_only_the_contract_test()
    {
        // 1. No listener yet: the skeleton and the pending specification, and no contract test
        var first = await scaffold(listener: false, handler: false);
        shouldHaveTheSkeletonAndThePendingSpecification(first);
        File.Exists(contracts).ShouldBeFalse();

        var afterFirst = filesOnDisk();

        // 2. The handler is written and the listener wired: the slice has code behind it now, and its contract test is added
        var second = await scaffold(listener: true, handler: true);
        SliceScaffolder.IsDeclaredOnly(second.Slice).ShouldBeFalse();
        second.Skeletons.Files.ShouldBeEmpty();
        second.Specs.Files.Select(x => x.RelativePath).ShouldBe(["../Hotel.Specs/Contracts/RawJsonContracts.cs"]);
        second.Specs.Notices.ShouldContain(x => x.Subject == Translation &&
                                                x.Message.StartsWith($"pending raw-JSON contract test {ContractTest}", StringComparison.Ordinal));

        var afterSecond = filesOnDisk();
        afterSecond.Keys.Except(afterFirst.Keys).ShouldBe(["Hotel.Specs/Contracts/RawJsonContracts.cs"]);
        foreach (var (path, content) in afterFirst) afterSecond[path].ShouldBe(content, path);

        var test = afterSecond["Hotel.Specs/Contracts/RawJsonContracts.cs"];
        test.ShouldContain($"public void {ContractTest}()");
        test.ShouldContain("Assert.IsType<WeekElapsed6703>(");

        // 3. And again: nothing duplicated, nothing rewritten
        var third = await scaffold(listener: true, handler: true);
        third.Specs.Files.ShouldBeEmpty();
        filesOnDisk().ShouldBe(afterSecond);
    }

    [Fact]
    public async Task the_contract_test_goes_into_the_existing_contracts_file_on_a_rerun()
    {
        await scaffold(listener: false, handler: false);

        Directory.CreateDirectory(Path.GetDirectoryName(contracts)!);
        File.WriteAllText(contracts,
            """
            using Wolverine.Configuration;

            namespace Hotel.Specs.Contracts;

            [Collection("Hotel6703")]
            public class raw_json_contracts(AppFixture app)
            {
                [Fact]
                public void the_payment_system_sends_a_refund()
                {
                }

                private Endpoint Listener(string uri) => throw new NotImplementedException();
            }

            """);

        var run = await scaffold(listener: true, handler: true);

        run.Specs.Files.ShouldHaveSingleItem().Mode.ShouldBe("merge");
        var merged = File.ReadAllText(contracts);
        merged.ShouldContain("public void the_payment_system_sends_a_refund()");
        merged.ShouldContain($"public void {ContractTest}()");
        merged.Split("Endpoint Listener(string").Length.ShouldBe(2);
        merged.Split($"void {ContractTest}()").Length.ShouldBe(2);
    }

    [Fact]
    public async Task with_no_spec_project_yet_the_contract_test_of_an_implemented_translation_is_reported_not_written()
    {
        var run = await scaffold(listener: true, handler: true);

        run.Specs.Files.ShouldBeEmpty();
        File.Exists(contracts).ShouldBeFalse();
        run.Specs.Notices.ShouldContain(x => x.Subject == Translation && x.Kind == ScaffoldNoticeKind.Skipped &&
                                             x.Message.StartsWith($"pending raw-JSON contract test {ContractTest} not written", StringComparison.Ordinal));
    }

    [Fact]
    public async Task nothing_generated_turns_on_the_durable_outbox()
    {
        await scaffold(listener: false, handler: false);
        await scaffold(listener: true, handler: true);

        foreach (var (path, content) in filesOnDisk()) content.ShouldNotContain("Durable", customMessage: path);
    }
}
#endif
