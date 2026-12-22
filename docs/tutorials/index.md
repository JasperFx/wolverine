# Wolverine Tutorials

| Tutorial                                                     | Description                                                                                                |
|--------------------------------------------------------------|------------------------------------------------------------------------------------------------------------|
| [Wolverine as Mediator](/tutorials/mediator)                 | Learn how to use Wolverine as a mediator tool within an ASP.Net Core or other application                  |
| [One Handler for HTTP and Messaging](./http-and-messaging) | Use one method as both an HTTP endpoint and a message handler, with middleware that only applies to one or the other |
| [Ping/Pong Messaging](/tutorials/ping-pong)                  | Basic tutorial on asynchronous messaging with the lightweight TCP transport                                |
| [Custom Middleware](./middleware) | Build your own conventional middleware to load data and stop processing early |
| [Vertical Slice Architecture](./vertical-slice-architecture) | How Wolverine can be used for more effective vertical slice architecture style development                 |
| [Modular Monolith Architecture](./modular-monolith)          | Learn how best to use Wolverine inside of "Modular Monolith" architectures                                 |
| [CQRS and Event Sourcing with Marten](./cqrs-with-marten)    | Utilize the full "Critter Stack" for a very productive development experience                              |
| [CQRS and Event Sourcing with Polecat](./cqrs-with-polecat) | The same CQRS with Event Sourcing walkthrough using Polecat and SQL Server |
| [Event Modeling with the Critter Stack](./event-modeling) | The whole Event Modeling workflow, from a board to declared slices, specifications, scaffolded handlers and back |
| [Using Wolverine with F#](./fsharp) | Author handlers in F# and run on pre-generated F# code |
| [Railway Programming](./railway-programming)                 | Wolverine builds in some very light weight Railway Programming inspired abilities                          |
| [Building Sagas](/guide/durability/saga-tutorial) | Build a long-running workflow step by step with Wolverine's stateful sagas |
| [Interoperability with Non-Wolverine Systems](./interop)     | Everything you need to know to make Wolverine play nicely and exchange messages with non-Wolverine systems |
| [Leader Election and Agents](./leader-election)              | Learn about Wolverine's internal leader election and how to write your own "sticky" agent family           |
| [Dealing with Concurrency](./concurrency)                    | Dealing with concurrency can be hard, but Wolverine has plenty of tools to help you manage it              |
| [Actors: One Thing at a Time](./actors) | Build an auction as an actor: many bids at once, handled one at a time, with a reminder that closes it and tests for both |
| [Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries) | On jasperfx.net, because it crosses projects: the HotelManagement sample's rules as DCBs with Wolverine and Marten, the races you lose, projections keyed by tag, automations and timers, and Bobcat specifications |
| [Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/) | On jasperfx.net, because it crosses projects: pure function tests, Alba and its host pool, Marten's helpers for async projections, tracked sessions, and Bobcat specifications |
| [The Critter Stack on .NET Aspire](https://jasperfx.net/tutorials/aspire/) | On jasperfx.net, because it crosses projects: an AppHost for Wolverine, Marten and RabbitMQ, service defaults, startup and schema, the dashboard, CritterWatch, and testing |
| [Wolverine with EF Core, Start to Finish](./efcore) | Build a help desk on EF Core and SQL Server: transactions, the outbox, handlers with no persistence code, HTTP endpoints and tests |
| [Building a Resilient System](./resiliency) | Sort failures into four kinds, give each a policy and a test, then cover outages, lost messages and dead letters |
| [Dead Letter Queues](./dead-letter-queues)| Understand how dead letter queueing works in Wolverine and how to manage message failures                  |
| [Idempotency in Messaging](./idempotency) | Find out how best to use Wolverine's built in support for messaging idempotency                            |
| [Multi-Tenancy](./multi-tenancy) | A holistic guide to multi-tenancy across HTTP, messaging, and persistence in Wolverine                     |
| [Command Line Diagnostics](./command-line-diagnostics) | A guided tour of the command line tools for diagnosing a Wolverine application |
| [Migrating from Minimal APIs](./from-minimal-api) | Side-by-side conversions from ASP.NET Core Minimal API endpoints to Wolverine.HTTP         |
| [Migrating from MVC Controllers](./from-mvc) | Side-by-side conversions from MVC/Web API controllers to Wolverine.HTTP                    |
| [Migrating from MVC/Minimal API Filters](./middleware-migration) | Map MVC filters and Minimal API endpoint filters to Wolverine.HTTP middleware              |
