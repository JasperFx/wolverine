using System.Reflection;
using IntegrationTests;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using JasperFx.Resources;
using Marten;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Http.Tests.Marten.ScaffoldedOutput6369;
using Wolverine.Marten;
using Xunit;

namespace Wolverine.Http.Tests.Marten.ScaffoldedOutput6602;

/// <summary>
///     GH-6602 (the ShoppingCart sample, CritterStackSamples#61). An automation reacting to an event that identifies no
///     cart, and issuing a command against the cart, was scaffolded as one handler taking the event and
///     <c>[WriteModel]</c> cart. It compiled, and then Wolverine refused it ("Unable to determine an aggregate id") and the
///     host stopped. So this compiles what the scaffold writes now, starts a host on it with Marten and runs both handlers.
/// </summary>
public static class ScaffoldedShop
{
    public static EventModelDescriptor Model()
    {
        var model = new EventModelBuilder();

        // The cart is declared by name, so the scaffold writes it with the Apply method the command's handler needs
        model.Automation("Scaffold Archive Item").On<ScaffoldPriceChanged6602>().Reads<ScaffoldCartsWithProducts6602>()
            .Command<ScaffoldArchiveItem6602>().Against("ScaffoldCart6602").Emits<ScaffoldItemArchived6602>();

        return model.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    public static ScaffoldPlan Plan()
        => SliceScaffolder.Plan(Model(), new SliceScaffoldOptions
        {
            RootNamespace = "ScaffoldedShop",
            ResolveType = descriptor => typeof(ScaffoldedShop).Assembly.GetTypes()
                .FirstOrDefault(x => x.Namespace == typeof(ScaffoldedShop).Namespace && x.Name == descriptor.Name),
            WolverineHttp = false
        });

    private static readonly Lazy<Assembly> _assembly = new(compile);

    /// <summary>The scaffolded files, compiled into an assembly on disk so Wolverine's runtime code generation can reference it.</summary>
    public static Assembly Assembly => _assembly.Value;

    private static Assembly compile()
    {
        var plan = Plan();
        plan.Files.ShouldAllBe(x => x.InsertInto == null && x.AppendClass == null);

        // What the scaffolded code names, loaded before the references are gathered
        Type[] named = [typeof(OutgoingMessages), typeof(Wolverine.Persistence.EventSourcing.WriteModelAttribute)];
        named.ShouldNotBeEmpty();

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location))
            .Select(x => MetadataReference.CreateFromFile(x.Location));

        var compilation = ScaffoldedHotel.WithEventSourceGenerator(CSharpCompilation.Create($"ScaffoldedShop{Guid.NewGuid():N}",
            plan.Files.Select(x => CSharpSyntaxTree.ParseText(x.Code, path: x.RelativePath)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)));

        var path = Path.Combine(Path.GetTempPath(), compilation.AssemblyName + ".dll");
        var emitted = compilation.Emit(path);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine,
            emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        return Assembly.LoadFrom(path);
    }
}

public class scaffolded_automation_issuing_a_command_6602 : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var scaffolded = ScaffoldedShop.Assembly;

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();

                // Only what the scaffold wrote
                opts.Discovery.DisableConventionalDiscovery();
                opts.Discovery.IncludeAssembly(scaffolded);
                opts.Discovery.IncludeType(scaffolded.GetType("ScaffoldedShop.ScaffoldPriceChanged6602Handler", true)!);
                opts.Discovery.IncludeType(scaffolded.GetType("ScaffoldedShop.ScaffoldArchiveItem6602Handler", true)!);

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "scaffolded_output_6602";
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine().UseLightweightSessions();

                // Set up, never reset: a reset clears resources other hosts in this test run share
                opts.Services.AddResourceSetupOnStartup();
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task the_events_handler_takes_the_event_alone_and_runs()
    {
        // Was InvalidOperationException, "Unable to determine an aggregate id for the parameter 'scaffoldCart6602'",
        // when Wolverine compiled the handler; now it reaches the skeleton's own throw
        var exception = await Should.ThrowAsync<NotImplementedException>(() =>
            theHost.MessageBus().InvokeAsync(new ScaffoldPriceChanged6602(Guid.NewGuid(), 9.99m), TestContext.Current.CancellationToken));

        exception.Message.ShouldStartWith("TODO: Scaffold Archive Item -- ");
        exception.StackTrace!.ShouldContain("ScaffoldPriceChanged6602Handler.Handle");
    }

    [Fact]
    public async Task the_commands_handler_loads_the_cart_by_the_id_the_command_carries_and_runs()
    {
        var cartId = Guid.CreateVersion7();
        await using (var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Events.StartStream(cartId, new ScaffoldItemArchived6602(Guid.NewGuid()));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var exception = await Should.ThrowAsync<Exception>(() =>
            theHost.MessageBus().InvokeAsync(new ScaffoldArchiveItem6602(cartId, Guid.NewGuid()), TestContext.Current.CancellationToken));

        // GH-6621: the cart the scaffold wrote is loaded by that id and folded, and its placeholder Apply throws: loudly,
        // rather than handing the handler a cart of defaults
        exception.ToString().ShouldContain("TODO: ScaffoldCart6602.Apply(ScaffoldItemArchived6602)");
        exception.ToString().ShouldContain("ScaffoldCart6602.Apply");
    }
}

// The model's types, which the scaffolded code is compiled against. A price change fans out to every cart holding the
// product, so it carries no cart id; the command does

public record ScaffoldPriceChanged6602(Guid ProductId, decimal Price);

public record ScaffoldArchiveItem6602(Guid ScaffoldCart6602Id, Guid ProductId);

public record ScaffoldItemArchived6602(Guid ProductId);

public class ScaffoldCartsWithProducts6602
{
    public Guid Id { get; set; }
}
