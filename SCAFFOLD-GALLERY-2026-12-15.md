# What `scaffold --pending-specs` writes today: ShoppingCart

**Input.** CritterStackSamples PR #62 at `ccccdce`, the ShoppingCart sample. I copied it to a "model-only" app: the four
`*Model.cs` definitions, `Program.cs`, and every record, aggregate and view class with its properties kept. I removed
every handler and endpoint, every `Apply`/`Create` method, the four `opts.Projections.*` registrations and the whole
Specs project. All 14 slices then show as `(declared)`, `handled by: nothing yet`.

**Tool.** WolverineFx 7.1.1 (JasperFx 3.24.2, Marten 10.1.0), Bobcat 1.4.0 through the sample's `Directory.Build.props`.
I ran `dotnet run -- scaffold --pending-specs` from the app folder, with no other flags.

**Working copy:** `scratchpad/gallery/model-only/`. It is a git repo: commit `pristine` is the stripped app, and the
working tree holds the scaffold's output. Raw logs sit next to this file: `scaffold-run.txt`, `notices.txt`,
`scaffold-dryrun.json`, `describe-before.txt`, `describe-after.txt` and `codegen-test*.txt`.

## Results

| Step | Result |
|---|---|
| Stripped app builds | yes |
| Scaffold | exit 0; plans 29 files: 4 handlers appended, 4 new files under `Features/`, 5 Apply inserts, 16 spec files |
| App + `ShoppingCart.Specs` build after the scaffold | **yes**, with 0 errors and 2 warnings (CS8625: `default` passed as the route argument in both GET specs) |
| `describe-event-model` after the scaffold | runs. Commands and queries show as `(derived)`; views stay `(declared)` until registered. **3 new hotspots**: 2 `SourceDisagreement` on the automations and 1 `IncompleteInformation` (below) |
| `codegen test` (compiles every chain, no infrastructure needed) | **fails**: `Unable to determine an aggregate id for the parameter 'cart' on ... ArchiveItemHandler ... Handle(PriceChanged, Cart)`. This is #6602. A probe copy with only that `[WriteModel] Cart` removed passes `codegen test` |
| Host start / running the specs | not attempted. The host needs Postgres (5433) and Kafka (9092), and the specs are all `Pending = true`. Because of #6602, the generated code cannot start a host without a hand edit |
| Spec project in `ShoppingCart.slnx` | no. A WARN prints the `dotnet sln add` command to run |

## Notices the scaffold printed (abridged; full text in `notices.txt`)

```
The Event Model 'ShoppingCart' has 14 declared slice(s) the model sees no code behind yet; the scaffold has 29 file(s) to write for them.
WROTE Items/AddItem.cs -- AddItem: 2 guard(s) written for the declared refusals "The cart already holds three items", "The product is out of stock" -- each refuses with its message in place as a ProblemDetails; the rule behind each is a TODO.
⚠ WARN Items/AddItem.cs -- AddItem: nothing the handler receives identifies the Inventories it reads, so [Entity] could not load it and it is not a parameter (Wolverine would refuse the handler with InvalidEntityLoadUsageException). An automation's todo list is a query over the read model: the handler says where to query it.
WROTE Items/AddItem.cs -- AddItem: AddItemEndpoint appended to the file that declares AddItem. Triggered by a person (TriggerKind.Human), so it is scaffolded as the HTTP endpoint a screen posts to, at the route write-specs --acts board posts to; declare .TriggeredBy(TriggerKind.MessageHandler) instead for a message handler the UI sends.
   (same pair for RemoveItem, ClearCart and SubmitCart; SubmitCart also gets the Inventories WARN)
⚠ WARN Features/PriceChange/ArchiveItem.cs -- ArchiveItem: nothing the handler receives identifies the CartsWithProducts it reads ...
WROTE Features/PriceChange/ArchiveItem.cs -- ArchiveItem: scaffolded.
⚠ WARN Features/Submission/PublishCart.cs -- PublishCart: nothing the handler receives identifies the SubmittedCartData it reads ...
WROTE Features/Submission/PublishCart.cs -- PublishCart: scaffolded.
SKIPPED ExternalInventoryChanged: Translation slices are not scaffolded.
SKIPPED ExternalPriceChanged: Translation slices are not scaffolded.
WROTE Features/Items/GETApiCartsCartId.cs -- GET /api/carts/{cartId}: scaffolded. Triggered by a person (TriggerKind.Human), so it is scaffolded as the GET endpoint a screen reads ...
WROTE Features/Inventory/GETApiInventoriesProductId.cs -- (same)
WROTE Items/Cart.cs -- ShoppingCart.Items.Cart (aggregate): added public void Apply(CartCreated e); ... Apply(CartSubmitted e) to the existing aggregate.
WROTE Items/CartItems.cs -- ShoppingCart.Items.CartItems (view): added public void Apply(CartCreated e); ... to the existing view.
EDIT Items/CartItems.cs -- CartItems (view): register the view with the event store as a single-stream projection: opts.Projections.Snapshot<CartItems>(SnapshotLifecycle.Async). Until a projection of it is registered, the model sees no code behind its slice.
   (same EDIT for CartsWithProducts, Inventories, SubmittedCartData: all four say Snapshot ... Async)
SKIPPED ExternalInventoryChanged: Translation slices get no pending specification.
SKIPPED ExternalPriceChanged: Translation slices get no pending specification.
WROTE ../ShoppingCart.Specs/Items/AddItem.cs -- AddItem: pending specification 'AddItem/add item' for the declared slice.
WROTE ../ShoppingCart.Specs/Items/AddItem.cs -- AddItem: pending specification 'AddItem/the cart already holds three items' for the declared refusal ...
   (18 pending specs in all: one per slice plus one per Refuses)
WROTE ../ShoppingCart.Specs/{GlobalUsings.cs, TestSupport.cs, ShoppingCart.Specs.csproj, AssemblyAttributes.cs}
⚠ WARN ../ShoppingCart.slnx -- spec project: The spec project is not in ShoppingCart.slnx ... Fix: dotnet sln ".../ShoppingCart.slnx" add --include-references false ".../ShoppingCart.Specs.csproj"
```

Notice codes in `--json`: refusal-guards 3, read-without-identity 4, handler-appended 4, file-written 4,
nothing-to-scaffold 2, apply-methods-added 5, register-view-projection 4, pending-spec-skipped 2, pending-spec 18,
spec-project-file 4, spec-project-check 1.

- `--json` stdout is not pure JSON in this app. The host's `info:`/`warn:` console logs from HttpGraph and
  HandlerDiscovery come first, so a tool has to find the first `{`.
- The `read-without-identity` WARN gives an automation's reason ("An automation's todo list is a query over the read
  model") on the two **HTTP commands** too.

---

## 1. State change via HTTP (Command, `TriggerKind.Human`): appended to the command's own file

`Items/AddItem.cs`. The two refusals are declared, it `Reads<Inventories>()`, and it emits two events:

```csharp
using Microsoft.AspNetCore.Mvc;
using ShoppingCart.Inventory;
using System;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence.EventSourcing;
// ... the original records stay as they were ...

// Scaffolded by `wolverine scaffold` from the declared Event Model slice 'AddItem'.
// It is yours now: the scaffold never writes to this class again.
public static class AddItemEndpoint
{
    public static ProblemDetails Validate(AddItem command, Cart cart)
    {
        // One guard per refusal the Event Model declares with Refuses("..."). Replace each `false`
        // with the rule; the message is the one the specifications bind to.
        var theCartAlreadyHoldsThreeItems = false;   // TODO: when is "The cart already holds three items" true?
        if (theCartAlreadyHoldsThreeItems) return new ProblemDetails { Detail = "The cart already holds three items", Status = 400 };
        var theProductIsOutOfStock = false;   // TODO: when is "The product is out of stock" true?
        if (theProductIsOutOfStock) return new ProblemDetails { Detail = "The product is out of stock", Status = 400 };
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/add-item")]
    [EmptyResponse]
    public static EventsToAppend Post(AddItem command, [WriteModel] Cart cart)
    {
        // TODO: nothing on AddItem identifies the Inventories to read, and [Entity] loads by a InventoriesId
        // member, so it is not a parameter. Query it in a Load/LoadAsync method on this class and take
        // what it returns here, or give AddItem a InventoriesId and take [Entity] Inventories inventories.
        // Fill this in and delete the throw -- the shape is:
        //     return new EventsToAppend { new CartCreated(...), new ItemAdded(...) };
        throw new NotImplementedException("TODO: AddItem");
    }
}
```

A slice with no `Refuses` (`ClearCart`) still gets a `Validate` method, and gets a nullable single-event return:

```csharp
public static class ClearCartEndpoint
{
    public static ProblemDetails Validate(ClearCart command, Cart cart)
    {
        // TODO: the guards your specifications describe. Return a ProblemDetails to refuse the request.
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/clear-cart")]
    [EmptyResponse]
    public static CartCleared? Post(ClearCart command, [WriteModel] Cart cart)
    {
        // Fill this in and delete the throw -- the shape is:
        //     return new CartCleared(...);   // or null when there is nothing to record
        // If the stream may not exist yet, make the parameter Cart?
        // -- [WriteModel] then does not require it
        throw new NotImplementedException("TODO: ClearCart");
    }
}
```

`RemoveItem` and `SubmitCart` have the same shape. SubmitCart gets 3 guards and the same Inventories TODO.

**Matches house style**
- Sync, pure-function signatures: no `async`, no `Task`, no `IDocumentSession`.
- Refusals are `ProblemDetails` from `Validate`, and the refusal text is in place for the specs to bind to.
- Events come back as the return value (`EventsToAppend`, or the single event); the handler never touches the stream.
- `[WriteModel]` is on the aggregate; the aggregate in `Validate` is the same instance.

**Questionable**
- **AddItem starts the cart**: it emits `CartCreated`, and "A cart session starts with its first item". But both
  `Validate` and `Post` take a non-nullable `Cart`, so the first add 404s. The "make the parameter `Cart?`" hint is
  missing from exactly this slice, the one that needs it; ClearCart and RemoveItem get it. The scaffold only reacts to
  `.StartsStream<T>()`, and this model doesn't declare it.
- **`Reads<Inventories>()` is dropped** and replaced by a three-line TODO, because the scaffold only matches an
  `{Type}Id` member. `AddItem.ProductId` *is* the Inventories key; the hand-written sample uses
  `[Entity(nameof(AddItem.ProductId), Required = false)]`. Should it offer the `[Entity(nameof(...))]` form, or a
  `Load` method, rather than prose?
- **Guards are `var x = false;` placeholders.** They compile and never refuse. That fits "a hole in the behaviour, never
  in the syntax", but each guard is two lines of ceremony, and `Status = 400` is hard-coded.
- **Two ways of leaving a hole**: handlers `throw new NotImplementedException("TODO: ...")`, while `Apply` bodies
  (section 4) are empty `// TODO` comments that silently do nothing.
- **Noise**: a two-line banner ("It is yours now..."), `using System;` and `using Wolverine;` although ImplicitUsings
  is on, and an empty `Validate` when nothing is refused. Comment density is about 1 line of comment per line of
  code.

---

## 2. Automation (event-triggered, declares a separate command): `Features/<Chapter>/` file

`Features/PriceChange/ArchiveItem.cs`. The model says
`Automation("ArchiveItem").On<PriceChanged>().Reads<CartsWithProducts>().Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>()`:

```csharp
using ShoppingCart.Items;
using System;
using Wolverine;
using Wolverine.Persistence.EventSourcing;

namespace ShoppingCart.PriceChange;

// Scaffolded by `wolverine scaffold` from the declared Event Model slice 'ArchiveItem'.
// It is yours now: the scaffold never writes to this class again.
public static class ArchiveItemHandler
{
    public static (EventsToAppend, OutgoingMessages) Handle(PriceChanged priceChanged, [WriteModel] Cart cart)
    {
        // TODO: nothing on PriceChanged identifies the CartsWithProducts to read, and [Entity] loads by a CartsWithProductsId
        // member, so it is not a parameter. Query it in a Load/LoadAsync method on this class and take
        // what it returns here, or give PriceChanged a CartsWithProductsId and take [Entity] CartsWithProducts cartsWithProducts.
        // Fill this in and delete the throw -- the shape is:
        //     return new EventsToAppend { new ItemArchived(...) };
        //     return new OutgoingMessages { new ArchiveItem(...) };
        throw new NotImplementedException("TODO: ArchiveItem");
    }
}
```

`Features/Submission/PublishCart.cs` (`On<CartSubmitted>().Reads<SubmittedCartData>().Command<PublishCart>().Against<Cart>()
.Emits<CartPublished>().Emits<CartPublicationFailed>().Publishes<ExternalCartPublished>()`):

```csharp
public static class PublishCartHandler
{
    public static (EventsToAppend, OutgoingMessages) Handle(CartSubmitted cartSubmitted, [WriteModel] Cart cart)
    {
        // TODO: nothing on CartSubmitted identifies the SubmittedCartData to read, ...
        // Fill this in and delete the throw -- the shape is:
        //     return new EventsToAppend { new CartPublished(...), new CartPublicationFailed(...) };
        //     return new OutgoingMessages { new PublishCart(...), new ExternalCartPublished(...) };
        throw new NotImplementedException("TODO: PublishCart");
    }
}
```

**Questionable**
- **#6602, and it breaks the build gate**: `[WriteModel] Cart` sits on a trigger, `PriceChanged`, that carries no cart
  id. `codegen test` fails, so the host would not warm up and *every* spec fails, not only this slice's. PublishCart
  compiles only because `CartSubmitted` happens to carry `CartId`.
- **The declared command is never issued or handled.** Trigger and decision are collapsed into one method that both
  appends events to the Cart and "sends" `ArchiveItem`/`PublishCart`, the very command it should be handling. The house
  shape (CritterCrush, and the hand-written sample) is a trigger handler (`Load` + `Handle` → command) plus
  `ArchiveItemHandler.Handle(ArchiveItem, [WriteModel] Cart)`.
- **The shape comment unions alternatives**: `CartPublished` and `CartPublicationFailed` are listed as both emitted,
  and the command and the external message as both sent.
- **`Reads<>` becomes a TODO again**, where the house answer for "query the read model" is a
  `Load(PriceChanged, IQuerySession)` A-frame method. For a fan-out, that `Load` is legitimately async (`ToListAsync`).
- **Layout**: these two land in `Features/PriceChange/` and `Features/Submission/`, while the HTTP command handlers are appended
  to their records' own files (`Items/AddItem.cs`, `Submission/SubmitCart.cs`). One model, two layouts (#6611). Same namespace in both,
  though.
- **Side effect on `describe-event-model`**: the scaffolded code itself creates hotspots,
  `SourceDisagreement: CommandType: event-model://wolverine claims PriceChanged; event-model://PriceChangeModel claims
  ArchiveItem` (and the same for CartSubmitted/PublishCart, #6608). It also creates
  `IncompleteInformation: ItemArchived.CartId comes from neither the command, the aggregate nor a generated value
  (PriceChanged, Cart)`, because the trigger rather than the command is now treated as "the command".

---

## 3. Translation (inbound external message → event): **nothing is generated**

```
SKIPPED ExternalInventoryChanged: Translation slices are not scaffolded.
SKIPPED ExternalPriceChanged: Translation slices are not scaffolded.
SKIPPED ExternalInventoryChanged: Translation slices get no pending specification.
```

- The slices declare `.Command<ExternalInventoryChanged>().Against<Product>().Emits<InventoryChanged>()`, which is
  everything a command skeleton needs. #6610 (item 1) routes these to the message-handler command path and adds a
  `WhenPublished` spec.
- No `Apply` methods are added to `Product` either, because nothing scaffolds against it.
- In the hand-written sample, the translation is a one-liner:
  `public static InventoryChanged Handle(ExternalInventoryChanged message, [WriteModel] Product? product) => new(...)`.

There is no other "state change via message" in this model. Every Command slice here is `TriggerKind.Human`, so HTTP;
the message-handler form only shows up in the automations above.

---

## 4. State views: `Apply` methods inserted into existing classes, registration left to you

The aggregate (`Items/Cart.cs`) gets one `Apply` for every event any slice emits `Against<Cart>()`:

```csharp
using ShoppingCart.PriceChange;
using ShoppingCart.Submission;
...
    public void Apply(CartCreated e)
    {
        // TODO: fold CartCreated into the aggregate
    }

    public void Apply(ItemAdded e)
    {
        // TODO: fold ItemAdded into the aggregate
    }
    // ... ItemArchived, CartCleared, CartPublished, CartPublicationFailed, ItemRemoved, CartSubmitted: same shape
```

Live view `CartItems` (and async `CartsWithProducts`, `Inventories`, inline `SubmittedCartData`): identical shape,
"into the view":

```csharp
    public void Apply(CartCreated e)
    {
        // TODO: fold CartCreated into the view
    }
    // ... ItemAdded, ItemRemoved, CartCleared, ItemArchived
```

The registration is not written. It is one EDIT notice per view, **all four Async**:

```
EDIT Items/CartItems.cs -- CartItems (view): register the view with the event store as a single-stream projection:
     opts.Projections.Snapshot<CartItems>(SnapshotLifecycle.Async). ...
```

**Questionable**
- **Live, async and inline views can't be told apart.** The model has no lifecycle, so the advice is always
  `Snapshot<T>(Async)`. In the sample, CartItems is `LiveStreamAggregation` (the book's "live report"), and
  SubmittedCartData *must* be Inline so that the PublishCart automation can read it in the same transaction. Following
  the advice for SubmittedCartData gives a race. Should the model carry `.Live()/.Inline()/.Async()` on `View<T>()`?
- **Empty `Apply` bodies are silent no-ops**, so views come back all-defaults instead of failing loudly. Handlers
  throw; Apply methods don't.
- **`Apply(CartCreated)` instead of `static Cart Create(CartCreated)`**, for the event that starts the stream; the
  hand-written aggregate uses `Create`.
- **One Apply per emitted event, needed or not.** The aggregate gets `Apply(CartPublished)` and
  `Apply(CartPublicationFailed)` that no decision reads. That conflicts with the sample's "keeps only what those
  decisions need" rule for the write model.
- Each Apply is 4 lines with one comment. A one-line expression-bodied `=> throw` or a `// TODO` would halve it.

---

## 5. State view read (Query, `GET ...`): `Features/<Chapter>/GET....cs`

`Features/Items/GETApiCartsCartId.cs`:

```csharp
using System;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace ShoppingCart.Items;

// Scaffolded by `wolverine scaffold` from the declared Event Model slice 'GET /api/carts/{cartId}'.
// It is yours now: the scaffold never writes to this class again.
public static class GETApiCartsCartIdEndpoint
{
    [WolverineGet("/api/carts/{cartId}")]
    public static CartItems Get([Entity("cartId")] CartItems cartItems)
    {
        // A query changes no state. Shape the response here if it is not what was read
        return cartItems;
    }
}
```

**Questionable**
- `[Entity]` loads a **stored document**. That is right for Inventories, but for a live single-stream view
  `[ReadModel("cartId")]` (FetchLatest) is the house answer, and it is what the sample hand-wrote. Today this only
  works because the EDIT notice says to make CartItems an Async snapshot, which makes the screen eventually
  consistent.
- **Naming**: `GETApiCartsCartIdEndpoint` and `GETApiCartsCartId.cs` are derived from the route. The sample author
  chose `GetCartItemsEndpoint`. Should a query be named for the view it reads?
- A block body for an identity function. `=> cartItems;` is the sample's style.

---

## 6. Spec project support files

`ShoppingCart.Specs.csproj` (abridged):

```xml
  <!--
    Written by the pending-specs scaffold (WolverineFx.Bobcat.EventModel) because the spec directory held no project.
    Nothing regenerates it. An xUnit v3 test host on Microsoft.Testing.Platform 2: ...
  -->
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    ...
    <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>
    <TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport>
    <InterceptorsNamespaces>$(InterceptorsNamespaces);Bobcat.Generated</InterceptorsNamespaces>
  </PropertyGroup>

  <!-- Override either with -p:Name=Version or in a Directory.Build.props. -->
  <PropertyGroup>
    <BobcatVersion Condition="'$(BobcatVersion)' == ''">1.3.5</BobcatVersion>
    <WolverineFxBobcatVersion Condition="'$(WolverineFxBobcatVersion)' == ''">7.1.1</WolverineFxBobcatVersion>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="xunit.v3" Version="4.0.2" />
    <PackageReference Include="Bobcat" Version="$(BobcatVersion)" />
    <PackageReference Include="Bobcat.Xunit" Version="$(BobcatVersion)" />
    <PackageReference Include="Bobcat.Generators" Version="$(BobcatVersion)"> ... </PackageReference>
    <PackageReference Include="WolverineFx.Bobcat" Version="$(WolverineFxBobcatVersion)" />
    <PackageReference Include="WolverineFx.Bobcat.Http" Version="$(WolverineFxBobcatVersion)" />
    <PackageReference Include="Alba" Version="9.0.0" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit.runner.visualstudio" Version="4.0.1"> ... </PackageReference>
  </ItemGroup>
```

- The conditional `BobcatVersion` correctly picks up the sample's `Directory.Build.props` (1.4.0). But `xunit.v3`,
  Alba, Test.Sdk and the runner are literals, so the sample's own `XunitVersion` (4.0.4) and `AlbaVersion` properties
  are ignored. That is #6610 item 2.
- The defaults (Bobcat 1.3.5, WolverineFx.Bobcat 7.1.1) are whatever the tool shipped with, not what the app
  references.
- The project is not added to the `.slnx`; it only gets a WARN.

`GlobalUsings.cs`:

```csharp
// Generated by `scaffold --pending-specs` (WolverineFx.Bobcat.EventModel). Nothing regenerates this file.
// ... (3 more lines on pending skeletons)
global using System;
global using System.Threading.Tasks;
global using Bobcat;
global using Bobcat.Xunit;
global using Wolverine.Bobcat;
global using Wolverine.Bobcat.Http;
global using Xunit;
global using Microsoft.AspNetCore.Mvc;
global using ShoppingCart;
global using ShoppingCart.Inventory;
global using ShoppingCart.Items;
global using ShoppingCart.PriceChange;
global using ShoppingCart.Submission;
```

`AssemblyAttributes.cs`:

```csharp
[assembly: EventModelName("ShoppingCart")]
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
[assembly: WebApplicationFactoryContentRoot("ShoppingCart", "../../../../ShoppingCart", "ShoppingCart.csproj", "1")]
```

`TestSupport.cs` (abridged: the XML doc comments on each class are cut):

```csharp
public class AppFixture : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
        => Host = await AlbaHost.For<Program>(x => x.ConfigureServices(services =>
        {
            services.DisableAllExternalWolverineTransports();
            services.RunWolverineInSoloMode();

            // Marten's async daemon, in solo mode so projections run in this process
            services.MartenDaemonModeIsSolo();

            // Under xUnit v3 the test project is the entry assembly, which Wolverine would otherwise
            // adopt as the application assembly, and then find no handlers or endpoints in
            services.ConfigureWolverine(opts => opts.ApplicationAssembly = typeof(Program).Assembly);
        }));

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

[CollectionDefinition("ShoppingCart")]
public class ShoppingCartCollection : ICollectionFixture<AppFixture>;

[Collection("ShoppingCart")]
public abstract class ShoppingCartSpec(AppFixture app) : WolverineSpec(app.Host), IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

[Collection("ShoppingCart")]
public abstract class ShoppingCartHttpSpec(AppFixture app) : WolverineHttpSpec(app.Host), IAsyncLifetime
{ /* same */ }
```

- `DisableAllExternalWolverineTransports()` is unconditional and has no comment. This app's Kafka listeners and the
  `published_carts` publisher quietly become stubs, and nothing says when to remove the call (#6610 item 4).
- `MartenDaemonModeIsSolo()` is always written. Here it is redundant, because the app already has
  `AddAsyncDaemon(DaemonMode.Solo)`. Under `UseWolverineManagedEventSubscriptionDistribution` it shadows Wolverine's
  coordinator and wedges async projections between specs (#6605).
- Two base classes (`...Spec` and `...HttpSpec`) that differ only in their parent. The `ApplicationAssembly` fix-up
  has a good "why" comment.

---

## 7. Pending specs, one per pattern

All 18 share the file header, `[BobcatSpec(Pending = true)]`, and the comment "Declared in the event model with no
example behind it yet: give the steps their values, then make it a [Fact]".

**HTTP command + a declared refusal** (`ShoppingCart.Specs/Items/AddItem.cs`):

```csharp
// Scaffolded by `scaffold --pending-specs` (WolverineFx.Bobcat.EventModel) from the declared Event Model. It is yours now: nothing regenerates it.

namespace ShoppingCart.Specs.Items;

[BobcatFeature("AddItem")]
[BobcatSlice(SliceType = typeof(AddItem))]
public class add_item_feature(AppFixture app) : ShoppingCartHttpSpec(app)
{
    // Declared in the event model with no example behind it yet: give the steps their values, then make it a [Fact]
    [BobcatSpec(Pending = true)]
    public async Task add_item()
    {
        // TODO: the model declares no slice that starts a Cart stream, so the events it has already recorded are not arranged here

        await WhenPosted(Specify<AddItem>(), "/api/add-item");

        ThenEvents(typeof(CartCreated), typeof(ItemAdded));
    }

    // Declared in the event model with no example behind it yet: give the steps their values, then make it a [Fact]
    [BobcatSpec(Pending = true)]
    public async Task the_cart_already_holds_three_items()
    {
        // TODO: the model declares no slice that starts a Cart stream, so the events it has already recorded are not arranged here

        await WhenPosted(Specify<AddItem>(), "/api/add-item");

        await ThenRefusedWithProblem(Specify<ProblemDetails>().With(x => x.Detail, "The cart already holds three items"));
        ThenNoEvents();
    }
    // ... the_product_is_out_of_stock: same shape
}
```

**Automation** (`PriceChange/ArchiveItem.cs` and `Submission/PublishCart.cs`):

```csharp
    [BobcatSpec(Pending = true)]
    public async Task archive_item()
    {
        await WhenReceived(Specify<PriceChanged>());

        ThenEvents(typeof(ItemArchived));
    }

    [BobcatSpec(Pending = true)]
    public async Task publish_cart()
    {
        await WhenReceived(Specify<CartSubmitted>());

        ThenEvents(typeof(CartPublished), typeof(CartPublicationFailed));
        ThenMessageSent<ExternalCartPublished>();
    }
```

**View** (`Items/CartItems.cs`, the live view):

```csharp
public class cart_items_feature(AppFixture app) : ShoppingCartSpec(app)
{
    [BobcatSpec(Pending = true)]
    public async Task cart_items()
    {
        var theCart = Guid.CreateVersion7();

        await GivenEvents<Cart>(theCart,
            Specify<CartCreated>(),
            Specify<ItemAdded>(),
            Specify<ItemRemoved>(),
            Specify<CartCleared>(),
            Specify<ItemArchived>());

        await ThenReadModel<CartItems>(theCart);
    }
}
```

**Query** (`Items/GETapicartscartId.cs`):

```csharp
[BobcatFeature("GET /api/carts/{cartId}")]
[BobcatSlice(SliceName = "GET /api/carts/{cartId}")]
public class get_api_carts_cart_id_feature(AppFixture app) : ShoppingCartHttpSpec(app)
{
    [BobcatSpec(Pending = true)]
    public async Task get_api_carts_cart_id()
    {
        // TODO: what the response holds

        var response = await WhenReading<CartItems>("/api/carts/{cartId}", default /* TODO: cartId */);

        ThenNoEvents();
    }
}
```

**Questionable**
- **The "nothing arranged" TODO is wrong for this model.** AddItem *is* the slice that starts a Cart (it emits
  `CartCreated`), and the refusal specs need a Given to ever refuse. As written, the happy path and both refusals have
  an identical act and no arrange.
- **The automation specs assert the trigger's outcome, with no `ThenCaused<ArchiveItem>()`** (#6602). PublishCart
  expects the success *and* the failure event together, plus the external message, which can never pass as written.
- **The view spec folds every event into one stream**, so Created, Added, Removed, Cleared and Archived all go to the
  same cart; it has no example of the actual rule. It uses `ThenReadModel<T>(id)`, which loads a stored document and
  fails for the live CartItems. #6610 item 3 switches to `ThenSingleReadModel`.
- **Query spec**: `default /* TODO */` gives CS8625 warnings in the spec build, `response` is unused, and
  `ThenNoEvents()` on a GET is filler.
- **Naming**: `add_item_feature`, `get_api_carts_cart_id_feature`, but `inventories_slice` (only that one). File names
  `GETapicartscartId.cs` here versus `GETApiCartsCartId.cs` in the app. Spec ids `AddItem/add item`.
- Comment density: the same 1-line comment repeats above all 18 specs. `Pending = true` plus "then make it a [Fact]"
  is two ways of saying the same thing.

---

## 8. Which open issue changes which generated file

| Generated file / output | Issues that change it |
|---|---|
| `Items/AddItem.cs`, `RemoveItem.cs`, `ClearCart.cs`, `Submission/SubmitCart.cs` (HTTP endpoints appended) | none of the listed issues (#6611 keeps "next to the chapter's types") |
| `Features/PriceChange/ArchiveItem.cs` | **#6602**: split into trigger handler → `ArchiveItem`, plus `ArchiveItemHandler(ArchiveItem, [WriteModel] Cart)`, and no `[WriteModel]` on an id-less trigger. **#6608**: the trigger handler's stray slice and SourceDisagreement go away in `describe-event-model`. **#6611**: moves to `PriceChange/` |
| `Features/Submission/PublishCart.cs` | **#6602**, **#6608** (the both-chains-on-one-class case is called out), **#6611** |
| `Features/Items/GETApiCartsCartId.cs`, `Features/Inventory/GETApiInventoriesProductId.cs` | **#6611** (folder only) |
| `Apply` inserts in `Cart`, `CartItems`, `CartsWithProducts`, `Inventories`, `SubmittedCartData` | none |
| Translations `ExternalInventoryChanged` / `ExternalPriceChanged` (SKIPPED today) | **#6610 item 1**: new message-handler skeleton plus a `WhenPublished` pending spec. **#6603/#6604**: on the CLI path, `describe`/`scaffold` don't see `.ExternalSystem()`/`ReceiveRawJson`, and once a handler exists a declared translation gets a `SourceDisagreement` |
| `ShoppingCart.Specs.csproj` | **#6610 item 2**: `XunitV3Version`/`AlbaVersion`/runner/Test.Sdk properties |
| `TestSupport.cs` | **#6610 item 4**: a comment and notice above `DisableAllExternalWolverineTransports()`. **#6605**: omit `MartenDaemonModeIsSolo()` under managed distribution. No change for this Solo app, but it is the same line |
| Spec `PriceChange/ArchiveItem.cs`, `Submission/PublishCart.cs` | **#6602**: `ThenCaused<TCommand>()` |
| Spec `Items/CartItems.cs`, `PriceChange/CartsWithProducts.cs`, `Inventory/Inventories.cs`, `Submission/SubmittedCartData.cs` | **#6610 item 3**: `ThenSingleReadModel` (all four are single-stream, keyed by the stream id) |
| `GlobalUsings.cs`, `AssemblyAttributes.cs`, query specs, HTTP command specs | none |

Not covered by any listed issue (candidates for the interview):
- The live/inline/async lifecycle advice.
- Empty `Apply` bodies versus `throw`.
- `Apply(Created)` instead of `Create`.
- AddItem's missing `Cart?`, and the missing Given for a stream-starting command.
- `Reads<>` by a non-`{Type}Id` key (ProductId).
- Route-derived class names.
- The `default` route argument (CS8625).
- `--json` stdout mixed with host logs.
- The automation reason text on the command WARN.
