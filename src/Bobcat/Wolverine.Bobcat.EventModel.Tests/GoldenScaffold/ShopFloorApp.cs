#if NET10_0
using JasperFx.Events.EventModeling;

namespace Wolverine.Bobcat.EventModel.Tests.GoldenScaffold;

/// <summary>
/// GH-6621. The golden scaffold fixture's application, ShopFloor: a meal-kit service the size of the ShoppingCart sample
/// (CritterStackSamples#61), declared in code with every pattern the scaffold writes, and its types written as a
/// developer would before scaffolding -- records, an aggregate and views with no Apply methods, no handlers, no
/// endpoints. <see cref="Write"/> lays it out on disk; <see cref="Model"/> is its Event Model.
/// </summary>
/// <remarks>
/// Each chapter keeps its types in a folder of its own (GH-6611), so the slices' new files go beside them. Every type
/// is declared by name in the model, as an import from a board declares them, and resolved by name, as
/// <c>wolverine scaffold</c> resolves a name-only declaration against the application.
/// </remarks>
public static class ShopFloorApp
{
    public const string Name = "ShopFloor";

    /// <summary>The application's source files, by path relative to the solution root.</summary>
    public static readonly IReadOnlyDictionary<string, string> Sources = new Dictionary<string, string>
    {
        ["ShopFloor.slnx"] = """
            <Solution>
              <Folder Name="/src/">
                <Project Path="ShopFloor/ShopFloor.csproj" />
              </Folder>
            </Solution>
            """,

        ["ShopFloor/ShopFloor.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="WolverineFx.Http.Marten" Version="7.2.0" />
                <PackageReference Include="WolverineFx.RuntimeCompilation" Version="7.2.0" />
              </ItemGroup>
            </Project>
            """,

        // Top-level statements: the checks on the application read it, and the in-memory compile leaves it out
        ["ShopFloor/Program.cs"] = """
            using JasperFx;
            using Wolverine;
            using Wolverine.Http;

            var builder = WebApplication.CreateBuilder(args);
            builder.Host.UseWolverine(ShopFloor.ShopFloorHost.Configure);
            builder.Services.AddWolverineHttp();

            var app = builder.Build();
            app.MapWolverineEndpoints();
            return await app.RunJasperFxCommands(args);

            public partial class Program;
            """,

        // The Kafka-style listener: the kitchen pushes raw JSON, which the listener reads as RecipeStockReported
        ["ShopFloor/ShopFloorHost.cs"] = """
            using Wolverine;
            using Wolverine.Configuration;
            using Wolverine.ErrorHandling;
            using Wolverine.Transports.Tcp;

            namespace ShopFloor;

            public static class ShopFloorHost
            {
                public const int KitchenPort = 5996;
                public const int CourierPort = 5997;

                public static void Configure(WolverineOptions opts)
                {
                    opts.ServiceName = "ShopFloor";

                    // DefaultIncomingMessage<T> is what ReceiveRawJson<T> does on the Kafka and NATS listeners
                    ((ListenerConfiguration)opts.ListenAtPort(KitchenPort))
                        .DefaultIncomingMessage<ShopFloor.Recipes.RecipeStockReported>()
                        .ExternalSystem("Kitchen");

                    // GH-6685: the courier is told of each box shipped; a failed send is retried twice, then given up
                    opts.PublishMessage<ShopFloor.Dispatch.BoxShipped>().ToPort(CourierPort).Named("courier")
                        .ConfigureSending(sending => sending.OnException<Exception>()
                            .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250)));
                }
            }
            """,

        ["ShopFloor/Boxes/Box.cs"] = """
            namespace ShopFloor.Boxes;

            public class Box
            {
                public Guid Id { get; set; }
                public int Meals { get; set; }
            }
            """,

        ["ShopFloor/Boxes/OpenBox.cs"] = """
            namespace ShopFloor.Boxes;

            public record OpenBox(Guid SubscriberId);
            """,

        ["ShopFloor/Boxes/PackMeal.cs"] = """
            namespace ShopFloor.Boxes;

            public record PackMeal(Guid BoxId, Guid RecipeId);
            """,

        ["ShopFloor/Boxes/UnpackMeal.cs"] = """
            namespace ShopFloor.Boxes;

            public record UnpackMeal(Guid BoxId, Guid RecipeId);
            """,

        ["ShopFloor/Boxes/SealBox.cs"] = """
            namespace ShopFloor.Boxes;

            public record SealBox(Guid BoxId);
            """,

        ["ShopFloor/Boxes/RelabelBox.cs"] = """
            namespace ShopFloor.Boxes;

            public record RelabelBox(Guid BoxId, string Label);

            public record BoxRelabelled(Guid BoxId, string Label);

            public record LabelPrinted(Guid BoxId, string Label);
            """,

        ["ShopFloor/Boxes/BoxEvents.cs"] = """
            namespace ShopFloor.Boxes;

            public record BoxOpened(Guid BoxId, Guid SubscriberId);

            public record MealPacked(Guid BoxId, Guid RecipeId);

            public record MealUnpacked(Guid BoxId, Guid RecipeId);

            public record BoxSealed(Guid BoxId);
            """,

        ["ShopFloor/Boxes/BoxContents.cs"] = """
            namespace ShopFloor.Boxes;

            public class BoxContents
            {
                public Guid Id { get; set; }
                public List<Guid> Recipes { get; set; } = new();
            }
            """,

        ["ShopFloor/Recipes/Recipe.cs"] = """
            namespace ShopFloor.Recipes;

            public class Recipe
            {
                public Guid Id { get; set; }
            }
            """,

        ["ShopFloor/Recipes/RecipeStockReported.cs"] = """
            namespace ShopFloor.Recipes;

            // What the kitchen's system sends, as raw JSON
            public record RecipeStockReported(Guid RecipeId, int Portions);
            """,

        ["ShopFloor/Recipes/RecipeEvents.cs"] = """
            namespace ShopFloor.Recipes;

            public record StockCounted(Guid RecipeId, int Portions);

            public record RecipeRetired(Guid RecipeId);
            """,

        ["ShopFloor/Recipes/RecipeStock.cs"] = """
            namespace ShopFloor.Recipes;

            public class RecipeStock
            {
                public Guid Id { get; set; }
                public int Portions { get; set; }
            }
            """,

        ["ShopFloor/Swaps/SwapMeal.cs"] = """
            namespace ShopFloor.Swaps;

            public record SwapMeal(Guid BoxId, Guid RetiredRecipeId);

            public record MealSwapped(Guid BoxId, Guid RetiredRecipeId);
            """,

        ["ShopFloor/Swaps/BoxesWithRecipes.cs"] = """
            namespace ShopFloor.Swaps;

            public class BoxesWithRecipes
            {
                public Guid Id { get; set; }
                public List<Guid> Recipes { get; set; } = new();
            }
            """,

        ["ShopFloor/Dispatch/DispatchBox.cs"] = """
            namespace ShopFloor.Dispatch;

            public record DispatchBox(Guid BoxId);

            public record BoxDispatched(Guid BoxId);

            public record DispatchFailed(Guid BoxId, string Reason);

            // What the courier's system is told, outside the event store
            public record BoxShipped(Guid BoxId);
            """
    };

    /// <summary>The solution root the application is laid out under, and the application's directory in it.</summary>
    public static (string Root, string App) Write(string root)
    {
        foreach (var (path, content) in Sources)
        {
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content.ReplaceLineEndings("\n") + "\n");
        }

        return (root, Path.Combine(root, Name));
    }

    /// <summary>
    /// ShopFloor's Event Model: HTTP commands with refusals (one with an example), a slice that starts the box stream, a
    /// translation from the kitchen's system, an event-triggered automation that fans out reading an inline view, one
    /// issuing a command with a success and a failure event, live, async and inline views, a keyed read, a GET query, and a
    /// command whose example records nothing (GH-6649). GH-6684: the automation's command refuses by recording nothing, the
    /// kitchen's translation leaves Recipe naming its stream only, and the view read only through the GET is advised live.
    /// </summary>
    public static EventModelDescriptor Model()
    {
        var m = new EventModelBuilder();

        // ---- Boxes
        m.Slice("OpenBox").InChapter("Boxes").TriggeredBy(TriggerKind.Http)
            .Command("OpenBox").StartsStream("Box").Emits("BoxOpened");

        m.Slice("PackMeal").InChapter("Boxes").TriggeredBy("The subscriber picks a meal", TriggerKind.Human)
            .Command("PackMeal").Against("Box").Reads("RecipeStock", "RecipeId").Emits("MealPacked")
            .Refuses("The box already holds four meals")
            .Refuses("The recipe is sold out")
            // The model's example of the first refusal: a box with four meals in it already
            .LinksToSpecification("PackMeal/a fifth meal is refused", new SpecificationBody
            {
                GivenEvents =
                [
                    new GivenEventDescriptor("BoxOpened"), new GivenEventDescriptor("MealPacked"), new GivenEventDescriptor("MealPacked"),
                    new GivenEventDescriptor("MealPacked"), new GivenEventDescriptor("MealPacked")
                ],
                Outcomes = [SpecificationOutcomeDescriptor.Refusal("The box already holds four meals")]
            });

        // GH-6649: the model's example of unpacking a meal the box does not hold records nothing, so the endpoint's one event
        // is conditional: MealUnpacked?
        m.Slice("UnpackMeal").InChapter("Boxes").TriggeredBy(TriggerKind.Http)
            .Command("UnpackMeal").Against("Box").Emits("MealUnpacked")
            .LinksToSpecification("UnpackMeal/a meal the box does not hold changes nothing", new SpecificationBody
            {
                GivenEvents = [new GivenEventDescriptor("BoxOpened")],
                Outcomes = [SpecificationOutcomeDescriptor.NothingEmitted()]
            });

        // GH-6649 (GH-6647): two events, so an EventsToAppend first, which Wolverine.HTTP answers 204 without [EmptyResponse]
        m.Slice("RelabelBox").InChapter("Boxes").TriggeredBy(TriggerKind.Http)
            .Command("RelabelBox").Against("Box").Emits("BoxRelabelled").Emits("LabelPrinted");

        m.Slice("SealBox").InChapter("Boxes").TriggeredBy(TriggerKind.Http)
            .Command("SealBox").Against("Box").Emits("BoxSealed")
            .Refuses("The box is empty");

        // GH-6684: no lifecycle declared, and read only through the GET below, which streams it with StreamAggregate<T>: the
        // scaffold advises a live aggregation, as a snapshot buys that endpoint nothing
        m.View("BoxContents").InChapter("Boxes").From("BoxOpened").From("MealPacked").From("MealUnpacked").From("MealSwapped");

        m.Query("GET /api/boxes/{boxId}").InChapter("Boxes").TriggeredBy(TriggerKind.Http).Reads("BoxContents");

        // ---- Recipes: the kitchen's system reports stock, which the model records as its own event
        m.Translation("Recipe Stock Reported").InChapter("Recipes")
            .Command("RecipeStockReported").TriggeredBy("The kitchen reports its stock", TriggerKind.External)
            .ExternalSystem("Kitchen", ExternalSystemDirection.Inbound)
            .Against("Recipe").Emits("StockCounted");

        m.View("RecipeStock").InChapter("Recipes").From("StockCounted").Async();

        // ---- Swaps: a retired recipe is swapped out of every box holding it, found through an inline view
        m.View("BoxesWithRecipes").InChapter("Swaps").From("MealPacked").From("MealUnpacked");

        // GH-6684: only the automation issues SwapMeal, so its refusal records nothing rather than throwing
        m.Automation("Swap Retired Meal").InChapter("Swaps").On("RecipeRetired").Reads("BoxesWithRecipes")
            .Command("SwapMeal").Against("Box").Emits("MealSwapped")
            .Refuses("The box has been sealed");

        // ---- Dispatch: a sealed box is dispatched, or the dispatch fails, and the courier is told
        m.Automation("Dispatch Box").InChapter("Dispatch").On("BoxSealed")
            .Command("DispatchBox").Against("Box").Emits("BoxDispatched").Emits("DispatchFailed").Publishes("BoxShipped")
            // GH-6684: and records nothing -- an empty EventsToAppend and OutgoingMessages -- when it refuses
            .Refuses("The box has been dispatched already");

        return m.Build(Name).WithProvenance(EventModelProvenance.Declared);
    }
}
#endif
