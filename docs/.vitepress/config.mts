import { withMermaid } from "vitepress-plugin-mermaid"
import { defineConfig, type DefaultTheme, type UserConfig } from 'vitepress'
import llmstxt from 'vitepress-plugin-llms'
import blockEmbedPlugin from 'markdown-it-block-embed'

const config: UserConfig<DefaultTheme.Config> = {
    base: '/',
    lang: 'en-US',
    title: 'Wolverine',
    description: 'Next Generation Command and Message Bus for .NET',
    head: [
        ['link', {rel: 'apple-touch-icon', type: 'image/png', size: "180x180", href: '/apple-icon-180x180.png'}],
        ['link', {rel: 'icon', type: 'image/png', size: "32x32", href: '/favicon-32x32.png'}],
        ['link', {rel: 'icon', type: 'image/png', size: "16x16", href: '/favicon-16x16.png'}],
        ['link', {rel: 'icon', type: 'image/x-icon', href: '/favicon.ico'}],
        ['link', {rel: 'manifest', href: '/manifest.json'}],
        ['meta', {name: 'viewport', content: 'width=device-width, initial-scale=1.0'}],
        ['meta', {property: 'og:type', content: 'website'}],
        ['meta', {property: 'og:title', content: 'Wolverine'}],
        ['meta', {property: 'og:description', content: 'Next Generation Command and Message Bus for .NET'}],
        ['meta', {property: 'og:image', content: 'https://wolverinefx.io/logo.png'}],
        ['meta', {property: 'og:url', content: 'https://wolverinefx.io'}],
        ['meta', {property: 'og:site_name', content: 'Wolverine'}],
        ['meta', {name: 'twitter:card', content: 'summary'}],
        ['meta', {name: 'twitter:title', content: 'Wolverine'}],
        ['meta', {name: 'twitter:description', content: 'Next Generation Command and Message Bus for .NET'}],
        ['meta', {name: 'twitter:image', content: 'https://wolverinefx.io/logo.png'}],
        ['script', {type: 'application/ld+json'}, JSON.stringify({
            '@context': 'https://schema.org',
            '@type': 'SoftwareSourceCode',
            'name': 'Wolverine',
            'description': 'Next Generation Command and Message Bus for .NET',
            'url': 'https://wolverinefx.io',
            'codeRepository': 'https://github.com/JasperFx/wolverine',
            'programmingLanguage': 'C#',
            'license': 'https://opensource.org/licenses/MIT',
            'author': {
                '@type': 'Person',
                'name': 'Jeremy D. Miller'
            }
        })],
    ],
    sitemap: {
        hostname: 'https://wolverinefx.io'
    },
    lastUpdated: true,
    themeConfig: {
        logo: '/logo.png',

        nav: [
            {text: 'Guide', link: '/guide/basics'},
            {text: 'Migration', link: '/guide/migration'},
            {text: 'Tutorials', link: '/tutorials/'},
            {
                text: 'Discord | Join Chat',
                link: 'https://discord.gg/WMxrvegf8H'
            },
            {text: 'Support Plans', link: 'https://www.jasperfx.net/support-plans/'},
            {text: 'LLM Friendly Docs', link: 'https://www.wolverinefx.io/llms-full.txt'}
        ],

        // algolia: {
        //     appId: 'IS2ZRHIXW9',
        //     apiKey: 'c8a9f5cb4e0f80733d0dadb4ae8d06ad',
        //     indexName: 'wolverine_index'
        // },

        search: {
      	    provider: 'local'
        },

        editLink: {
            pattern: 'https://github.com/JasperFx/wolverine/edit/main/docs/:path',
            text: 'Suggest changes to this page'
        },

        socialLinks: [
            { 
                icon: 'github', 
                link: 'https://github.com/JasperFx/wolverine' 
            },
        ],

        footer: {
            message: 'Released under the MIT License.',
            copyright: 'Copyright © Jeremy D. Miller and contributors.',
        },

        sidebar: {
            '/': [
                {
                    text: 'Introduction',
                    collapsed: false,
                    items: [
                        {text: 'What is Wolverine?', link: '/introduction/what-is-wolverine'},
                        {text: 'Getting Started', link: '/introduction/getting-started'},
                        {text: 'Support Policy', link: '/introduction/support-policy'},
                        {text: 'Wolverine for MediatR Users', link: '/introduction/from-mediatr'},
                        {text: 'Wolverine for Orleans and Akka.NET Users', link: '/introduction/from-orleans-and-akka'},
                        {text: 'Best Practices', link: '/introduction/best-practices'},
                        {text: 'Migrating to Wolverine', link: '/guide/migrating-to-wolverine'},
                    ]
                },
                {
                    text: 'Tutorials',
                    collapsed: true,
                    items: [                    
                        {text: 'Wolverine as Mediator', link: '/tutorials/mediator'},
                        {text: 'One Handler for HTTP and Messaging', link: '/tutorials/http-and-messaging'},
                        {text: 'Ping/Pong Messaging', link: '/tutorials/ping-pong'},
                        {text: 'Custom Middleware', link: '/tutorials/middleware'},                                  
                        {text: 'Vertical Slice Architecture', link: '/tutorials/vertical-slice-architecture'},
                        {text: 'Modular Monoliths', link: '/tutorials/modular-monolith'},
                        {text: 'Event Sourcing and CQRS with Marten', link: '/tutorials/cqrs-with-marten'},
                        {text: 'Event Sourcing and CQRS with Polecat', link: '/tutorials/cqrs-with-polecat'},
                        {text: 'Event Modeling with the Critter Stack', link: '/tutorials/event-modeling'},
                        {text: 'Using Wolverine with F#', link: '/tutorials/fsharp'},
                        {text: 'Railway Programming with Wolverine', link: '/tutorials/railway-programming'},
                        {text: 'Interoperability with Non-Wolverine Systems', link: '/tutorials/interop'},
                        {text: 'Leader Election and Agents', link: '/tutorials/leader-election'},
						{text: 'Clustering on Kubernetes', link: '/tutorials/clustering-kubernetes'},
                        {text: 'Dealing with Concurrency', link:'/tutorials/concurrency'},
                        {text: 'Actors: One Thing at a Time', link: '/tutorials/actors'},
                        {text: 'Event Sourcing with Dynamic Consistency Boundaries', link: 'https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries'},
                        {text: 'Testing a Critter Stack Application', link: 'https://jasperfx.net/tutorials/testing/'},
                        {text: 'The Critter Stack on .NET Aspire', link: 'https://jasperfx.net/tutorials/aspire/'},
                        {text: 'Wolverine with EF Core, Start to Finish', link: '/tutorials/efcore'},
                        {text: 'Building a Resilient System', link: '/tutorials/resiliency'},
                        {text: 'Dead Letter Queues', link: '/tutorials/dead-letter-queues'},
                        {text: 'Idempotency in Messaging', link: '/tutorials/idempotency'},
                        {text: 'Multi-Tenancy', link: '/tutorials/multi-tenancy'},
                        {text: 'Command Line Diagnostics', link: '/tutorials/command-line-diagnostics'},
                        {text: 'Migrating from Minimal APIs', link: '/tutorials/from-minimal-api'},
                        {text: 'Migrating from MVC Controllers', link: '/tutorials/from-mvc'},
                        {text: 'Migrating from MVC/Minimal API Filters', link: '/tutorials/middleware-migration'}
                    ]
                },
                {
                    text: 'General',
                    collapsed: true,
                    items: [
                        {text: 'Basic Concepts', link: '/guide/basics'},
                        {text: 'Configuration', link: '/guide/configuration'},
                        {text: 'Runtime Architecture', link: '/guide/runtime'},
                        {text: 'Message Encryption', link: '/guide/runtime/encryption'},
                        {text: 'Heartbeats', link: '/guide/runtime/heartbeats'},
                        {text: 'Instrumentation and Metrics', link: '/guide/logging'},
                        {text: 'Diagnostics', link: '/guide/diagnostics'},
                        {
                            text: 'Analyzers', link: '/guide/analyzers/',
                            collapsed: true,
                            items: [
                                {text: 'WOLV0001: Handler is not public', link: '/guide/analyzers/wolv0001'},
                                {text: 'WOLV0002: Saga identity member not found', link: '/guide/analyzers/wolv0002'},
                                {text: 'WOLV0003: Task in a cascading tuple', link: '/guide/analyzers/wolv0003'},
                                {text: 'WOLV0004: IMessageBus from IHost.Services', link: '/guide/analyzers/wolv0004'},
                            ]
                        },
                        {
                            text: 'Error Reference', link: '/errors/',
                            collapsed: true,
                            items: [
                                {text: 'AmbiguousHandlerChainException', link: '/errors/ambiguous-handler-chain-exception'},
                                {text: 'AncillaryStoreBrakedException', link: '/errors/ancillary-store-braked-exception'},
                                {text: 'ApplyItemException', link: '/errors/apply-item-exception'},
                                {text: 'CrossTenantWriteException', link: '/errors/cross-tenant-write-exception'},
                                {text: 'DatabaseBatchCommandException', link: '/errors/database-batch-command-exception'},
                                {text: 'EndpointNameCollisionException', link: '/errors/endpoint-name-collision-exception'},
                                {text: 'HandlerInvocationException', link: '/errors/handler-invocation-exception'},
                                {text: 'IndeterminateRoutesException', link: '/errors/indeterminate-routes-exception'},
                                {text: 'IndeterminateSagaStateIdException', link: '/errors/indeterminate-saga-state-id-exception'},
                                {text: 'InvalidActorException', link: '/errors/invalid-actor-exception'},
                                {text: 'InvalidApiVersioningException', link: '/errors/invalid-api-versioning-exception'},
                                {text: 'InvalidEntityLoadUsageException', link: '/errors/invalid-entity-load-usage-exception'},
                                {text: 'InvalidHandlerException', link: '/errors/invalid-handler-exception'},
                                {text: 'InvalidHttpBindingException', link: '/errors/invalid-http-binding-exception'},
                                {text: 'InvalidHttpDeduplicationException', link: '/errors/invalid-http-deduplication-exception'},
                                {text: 'InvalidHttpEndpointException', link: '/errors/invalid-http-endpoint-exception'},
                                {text: 'InvalidHttpErrorPolicyException', link: '/errors/invalid-http-error-policy-exception'},
                                {text: 'InvalidListenerConfigurationException', link: '/errors/invalid-listener-configuration-exception'},
                                {text: 'InvalidOperationStatusEndpointException', link: '/errors/invalid-operation-status-endpoint-exception'},
                                {text: 'InvalidPulsarUriException', link: '/errors/invalid-pulsar-uri-exception'},
                                {text: 'InvalidSagaException', link: '/errors/invalid-saga-exception'},
                                {text: 'InvalidServiceLocationException', link: '/errors/invalid-service-location-exception'},
                                {text: 'InvalidUnionResponseException', link: '/errors/invalid-union-response-exception'},
                                {text: 'InvalidWolverineHttpConfigurationException', link: '/errors/invalid-wolverine-http-configuration-exception'},
                                {text: 'InvalidWolverineSignalROperationException', link: '/errors/invalid-wolverine-signalr-operation-exception'},
                                {text: 'LightweightSagaStorageException', link: '/errors/lightweight-saga-storage-exception'},
                                {text: 'MessageTooLargeException', link: '/errors/message-too-large-exception'},
                                {text: 'MissingDeduplicationIdException', link: '/errors/missing-deduplication-id-exception'},
                                {text: 'MissingNamedConnectionStringsException', link: '/errors/missing-named-connection-strings-exception'},
                                {text: 'MissingPreBuiltTypesException', link: '/errors/missing-pre-built-types-exception'},
                                {text: 'ProjectionCatchUpTimeoutException', link: '/errors/projection-catch-up-timeout-exception'},
                                {text: 'RecurringSchedulePausedException', link: '/errors/recurring-schedule-paused-exception'},
                                {text: 'RequiredDataMissingException', link: '/errors/required-data-missing-exception'},
                                {text: 'SagaConcurrencyException', link: '/errors/saga-concurrency-exception'},
                                {text: 'SendRejectedException', link: '/errors/send-rejected-exception'},
                                {text: 'SqsMessageTooLargeException', link: '/errors/sqs-message-too-large-exception'},
                                {text: 'TenantDatabaseBrakedException', link: '/errors/tenant-database-braked-exception'},
                                {text: 'TenantPartitionException', link: '/errors/tenant-partition-exception'},
                                {text: 'TenantedInboxWriteException', link: '/errors/tenanted-inbox-write-exception'},
                                {text: 'UnknownAggregateException', link: '/errors/unknown-aggregate-exception'},
                                {text: 'UnknownBrokerTenantException', link: '/errors/unknown-broker-tenant-exception'},
                                {text: 'UnknownPartitionedHandlerTypeException', link: '/errors/unknown-partitioned-handler-type-exception'},
                                {text: 'UnknownSagaException', link: '/errors/unknown-saga-exception'},
                                {text: 'UnpartitionedTenantTableException', link: '/errors/unpartitioned-tenant-table-exception'},
                                {text: 'WolverineRequestReplyException', link: '/errors/wolverine-request-reply-exception'},
                                {text: 'WolverineRequiredException', link: '/errors/wolverine-required-exception'},
                                {text: 'WolverineSchemaException', link: '/errors/wolverine-schema-exception'},
                                {text: 'WolverineSnsTransportException', link: '/errors/wolverine-sns-transport-exception'},
                                {text: 'WolverineSqsTransportException', link: '/errors/wolverine-sqs-transport-exception'},
                            ]
                        },
                        {text: 'Health Checks', link: '/guide/health-checks'},
                        {text: 'Serverless Hosting', link: '/guide/serverless'},          
                        {text: 'Test Automation Support', link: '/guide/testing'},
                        {text: 'Specifications with Bobcat', link: '/guide/testing-with-bobcat'},
                        {text: 'Command Line Integration', link: '/guide/command-line'},
                        {text: 'Aspire Integration', link: '/guide/aspire'},
                        {text: 'Code Generation', link: '/guide/codegen'},
                        {text: 'AOT Publishing', link: '/guide/aot'},
                        {text: 'LLM Callouts', link: '/guide/ai'},
                        {text: 'Durable AI Agents', link: '/guide/ai-agents'},
                        {text: 'Extensions', link: '/guide/extensions'},
                        {
                            text: 'Wolverine Internals', link: '/guide/extending/',
                            collapsed: true,
                            items: [
                                {text: 'Building a Transport', link: '/guide/extending/transports'},
                                {text: 'Building a Message Store', link: '/guide/extending/message-stores'},
                            ]
                        },
                        {text: 'Sample Projects', link: '/guide/samples'}
                    ]
                },
                {
                    text: 'Messages and Handlers',
                    collapsed: true,
                    items: [
                        {text: 'Messages and Serialization', link: '/guide/messages'},
                        {
                            text: 'Message Handlers', link: '/guide/handlers/', items: [
                                {text: 'Discovery', link: '/guide/handlers/discovery'},
                                {text: 'Error Handling', link: '/guide/handlers/error-handling'},
                                {text: 'Rate Limiting', link: '/guide/handlers/rate-limiting'},
                                {text: 'Return Values', link: '/guide/handlers/return-values'},
                                {text: 'Cascading Messages', link: '/guide/handlers/cascading'},
                                {text: 'Side Effects', link: '/guide/handlers/side-effects'},
                                {text: 'Middleware', link: '/guide/handlers/middleware'},
                                {text: 'Multi-Tenancy', link: '/guide/handlers/multi-tenancy'},
                                {text: 'Execution Timeouts', link: '/guide/handlers/timeout'},
                                {text: 'Fluent Validation Middleware', link: '/guide/handlers/fluent-validation'},
                                {text: 'DataAnnotations Validation Middleware', link: '/guide/handlers/dataannotations-validation'},
                                {text: 'Sticky Handler to Endpoint Assignments', link: '/guide/handlers/sticky'},
                                {text: 'Message Batching', link: '/guide/handlers/batching'},
                                {text: 'Persistence Helpers', link: '/guide/handlers/persistence'}
                            ]
                        },
                    ]
                },
                {
                    text: 'Messaging',
                    collapsed: true,
                    items: [
                        {text: 'Introduction to Messaging', link: '/guide/messaging/introduction'},
                        {text: 'Sending Messages', link: '/guide/messaging/message-bus'},
                        {text: 'Cancelling and Rescheduling Scheduled Messages', link: '/guide/messaging/scheduled-cancellation'},
                        {text: 'Recurring Messages', link: '/guide/messaging/recurring'},
                        {text: 'Message Routing', link: '/guide/messaging/subscriptions'},
                        {text: 'Listening Endpoints', link: '/guide/messaging/listeners'},
                        {
                            text: 'Transports',
                            link: '/guide/messaging/transports/',
                            collapsed: true,
                            items: [
                                {text: 'Local Queues', link: '/guide/messaging/transports/local'},
                                {text: 'Rabbit MQ', link: '/guide/messaging/transports/rabbitmq/', items:[
                                        {text: 'Publishing', link:'/guide/messaging/transports/rabbitmq/publishing'},
                                        {text: 'Listening', link:'/guide/messaging/transports/rabbitmq/listening'},
                                        {text: 'Dead Letter Queues', link:'/guide/messaging/transports/rabbitmq/deadletterqueues'},
                                        {text: 'Conventional Routing', link:'/guide/messaging/transports/rabbitmq/conventional-routing'},
                                        {text: 'Queue, Topic, and Binding Management', link:'/guide/messaging/transports/rabbitmq/object-management'},
                                        {text: 'Topics', link:'/guide/messaging/transports/rabbitmq/topics'},
                                        {text: 'Interoperability', link:'/guide/messaging/transports/rabbitmq/interoperability'},
                                        {text: 'Connecting to Multiple Brokers', link: '/guide/messaging/transports/rabbitmq/multiple-brokers'},
                                        {text: 'Multi-Tenancy', link: '/guide/messaging/transports/rabbitmq/multi-tenancy'},
                                        {text: 'Performance Tuning', link: '/guide/messaging/transports/rabbitmq/performance'}
                                    ]},
                                {text: 'Azure Service Bus', link: '/guide/messaging/transports/azureservicebus/', items:[
                                        {text: 'Publishing', link:'/guide/messaging/transports/azureservicebus/publishing'},
                                        {text: 'Listening', link:'/guide/messaging/transports/azureservicebus/listening'},
                                        {text: 'Dead Letter Queues', link:'/guide/messaging/transports/azureservicebus/deadletterqueues'},
                                        {text: 'Conventional Routing', link:'/guide/messaging/transports/azureservicebus/conventional-routing'},
                                        {text: 'Queues', link:'/guide/messaging/transports/azureservicebus/object-management'},
                                        {text: 'Topics and Subscriptions', link:'/guide/messaging/transports/azureservicebus/topics'},
                                        {text: 'Interoperability', link:'/guide/messaging/transports/azureservicebus/interoperability'},
                                        {text: 'Session Identifiers and FIFO Queues', link: '/guide/messaging/transports/azureservicebus/session-identifiers'},
                                        {text: 'Scheduled Delivery', link: '/guide/messaging/transports/azureservicebus/scheduled'},
                                        {text: 'Multi-Tenancy', link: '/guide/messaging/transports/azureservicebus/multi-tenancy'},
                                        {text: 'Using the Emulator', link: '/guide/messaging/transports/azureservicebus/emulator'},
                                        {text: 'Performance Tuning', link: '/guide/messaging/transports/azureservicebus/performance'}
                                    ]},
                                {text: 'Azure Event Hubs', link: '/guide/messaging/transports/azureeventhubs/', items:[
                                        {text: 'Moving from Kafka', link:'/guide/messaging/transports/azureeventhubs/migrating-from-kafka'}
                                    ]},
                                {text: 'Amazon SQS', link: '/guide/messaging/transports/sqs/', items:[
                                        {text: 'Publishing', link:'/guide/messaging/transports/sqs/publishing'},
                                        {text: 'Scheduled Delivery', link:'/guide/messaging/transports/sqs/scheduled'},
                                        {text: 'Listening', link:'/guide/messaging/transports/sqs/listening'},
                                        {text: 'Dead Letter Queues', link:'/guide/messaging/transports/sqs/deadletterqueues'},
                                        {text: 'Configuring Queues', link:'/guide/messaging/transports/sqs/queues'},
                                        {text: 'Conventional Routing', link:'/guide/messaging/transports/sqs/conventional-routing'},
                                        {text: 'Interoperability', link:'/guide/messaging/transports/sqs/interoperability'},
                                        {text: 'MessageAttributes', link:'/guide/messaging/transports/sqs/message-attributes'},
                                        {text: 'FIFO Queues', link:'/guide/messaging/transports/sqs/fifo-queues'},
                                        {text: 'Fair Queues', link:'/guide/messaging/transports/sqs/fair-queues'},
                                        {text: 'Large Messages', link:'/guide/messaging/transports/sqs/large-messages'},
                                        {text: 'Performance Tuning', link:'/guide/messaging/transports/sqs/performance'}
                                    ]},
                                {text: 'Amazon SNS', link: '/guide/messaging/transports/sns'},
                                {text: 'TCP', link: '/guide/messaging/transports/tcp'},
                                {text: 'gRPC', link: '/guide/messaging/transports/grpc'},
                                {text: 'Google PubSub', link: '/guide/messaging/transports/gcp-pubsub/', items: [
                                        {text: 'Publishing', link:'/guide/messaging/transports/gcp-pubsub/publishing'},
                                        {text: 'Listening', link:'/guide/messaging/transports/gcp-pubsub/listening'},
                                        {text: 'Dead Letter Queues', link:'/guide/messaging/transports/gcp-pubsub/deadlettering'},
                                        {text: 'Conventional Routing', link:'/guide/messaging/transports/gcp-pubsub/conventional-routing'},
                                        {text: 'Interoperability', link:'/guide/messaging/transports/gcp-pubsub/interoperability'},
                                        {text: 'Customisation', link:'/guide/messaging/transports/gcp-pubsub/customisation'}
                                    ]},
                                {text: 'Apache Pulsar', link: '/guide/messaging/transports/pulsar'},
                                {text: 'Sql Server', link: '/guide/messaging/transports/sqlserver'},
                                {text: 'PostgreSQL', link: '/guide/messaging/transports/postgresql'},
                                {text: 'MySQL', link: '/guide/messaging/transports/mysql'},
                                {text: 'SQLite', link: '/guide/messaging/transports/sqlite'},
                                {text: 'MQTT', link: '/guide/messaging/transports/mqtt'},
                                {text: 'NATS', link: '/guide/messaging/transports/nats'},
                                {text: 'Kafka', link: '/guide/messaging/transports/kafka'},
                                {text: 'SignalR', link: '/guide/messaging/transports/signalr'},
                                {text: 'Redis', link: '/guide/messaging/transports/redis'},
                                {text: 'External Database Tables', link: '/guide/messaging/transports/external-tables'},
                                {text: 'Broker Health Probes', link: '/guide/messaging/transports/broker-health-probes'},
                                {text: 'Salesforce Pub/Sub (community)', link: 'https://github.com/meyc-v1/wolverinefxcontrib-salesforcepubsub'}
                            ]
                        },
                        {text: 'Partitioned Sequential Messaging', link: '/guide/messaging/partitioning'},
                        {text: 'Exclusive Node Processing', link: '/guide/messaging/exclusive-node-processing'},
                        {text: 'Unknown Messages', link: '/guide/messaging/unknown'},
                        {text: 'Endpoint Specific Operations', link: '/guide/messaging/endpoint-operations'},
                        {text: 'Broadcast to a Specific Topic', link: '/guide/messaging/broadcast-to-topic'},
                        {text: 'Broadcast to Every Node', link: '/guide/messaging/broadcast-to-all-nodes'},
                        {text: 'Message Expiration', link: '/guide/messaging/expiration'},
                        {text: 'Header Propagation', link: '/guide/messaging/header-propagation'},
                        {text: 'Endpoint Policies', link: '/guide/messaging/policies'},
                        {text: 'Sending Error Handling', link: '/guide/messaging/sending-error-handling'}
                    ]
                },
                {
                    text: 'ASP.Net Core Integration',
                    collapsed: true,
                    items: [
                        {text: 'Http Services with Wolverine', link: '/guide/http/'},
                        {text: 'Integration with ASP.Net Core', link: '/guide/http/integration'},
                        {text: 'Endpoints', link: '/guide/http/endpoints'},
                        {text: 'Json', link: '/guide/http/json'},
                        {text: 'Content Negotiation', link: '/guide/http/conneg'},
                        {text: 'Routing', link: '/guide/http/routing'},
                        {text: 'Authentication and Authorization', link: '/guide/http/security'},
                        {text: 'Antiforgery / CSRF Protection', link: '/guide/http/antiforgery'},
                        {text: 'Working with Querystring', link: '/guide/http/querystring'},
                        {text: 'Headers', link: '/guide/http/headers'},
                        {text: 'Claims, Cookies and BindAsync', link: '/guide/http/parameter-binding'},
                        {text: 'HTTP Form Data', link: '/guide/http/forms'},
                        {text: 'Raw Request Body', link: '/guide/http/raw-body'},
                        {text: `AsParameters Binding`, link: '/guide/http/as-parameters'},
                        {text: 'Middleware', link: '/guide/http/middleware.md'},
                        {text: 'Exception Handling', link: '/guide/http/exception-handling'},
                        {text: 'Policies', link: '/guide/http/policies.md'},
                        {text: 'OpenAPI Metadata', link: '/guide/http/metadata'},
                        {text: 'Generated Clients', link: '/guide/http/generated-clients'},
                        {text: 'API Versioning', link: '/guide/http/versioning'},
                        {text: 'Using as Mediator', link: '/guide/http/mediator'},
                        {text: 'Multi-Tenancy and ASP.Net Core', link: '/guide/http/multi-tenancy'},
                        {text: 'Publishing Messages', link: '/guide/http/messaging'},
                        {text: 'Uploading Files', link: '/guide/http/files'},
                        {text: 'Integration with Sagas', link: '/guide/http/sagas'},
                        {text: 'Long-Running Operations', link: '/guide/http/operation-status'},
                        {text: 'Integration with Marten', link: '/guide/http/marten'},
                        {text: 'Integration with Polecat', link: '/guide/http/polecat'},
                        {text: 'Integration with Fisher', link: '/guide/http/fisher'},
                        {text: 'Validation', link: '/guide/http/validation'},
                        {text: 'Fluent Validation', link: '/guide/http/validation#fluent-validation-middleware'},
                        {text: 'Problem Details', link: '/guide/http/problemdetails'},
                        {text: 'Idempotency Keys', link: '/guide/http/deduplication'},
                        {text: 'Caching', link: '/guide/http/caching'},
                        {text: 'Conditional Requests', link: '/guide/http/conditional-requests'},
                        {text: 'Validate-Only Requests', link: '/guide/http/validate-only'},
                        {text: 'Paging', link: '/guide/http/paging'},
                        {text: 'PATCH and Partial Updates', link: '/guide/http/patch'},
                        {text: 'Output Caching', link: '/guide/http/output-caching'},
                        {text: 'Rate Limiting', link: '/guide/http/rate-limiting'},
                        {text: 'Streaming and SSE', link: '/guide/http/streaming'},
                        {text: 'HTTP Messaging Transport', link: '/guide/http/transport'},
                        {text: 'Integration Testing with Alba', link: '/guide/http/integration-testing'},
                        {text: 'gRPC Services', link: '/guide/grpc/', collapsed: true, items: [
                                {text: 'How gRPC Handlers Work', link: '/guide/grpc/handlers'},
                                {text: 'Code-First and Proto-First Contracts', link: '/guide/grpc/contracts'},
                                {text: 'Error Handling', link: '/guide/grpc/errors'},
                        {text: 'Idempotency Keys', link: '/guide/grpc/deduplication'},
                                {text: 'Streaming', link: '/guide/grpc/streaming'},
                                {text: 'Typed gRPC Clients', link: '/guide/grpc/client'},
                                {text: 'Multi-Tenancy', link: '/guide/grpc/multi-tenancy'},
                                {text: 'Integration with Sagas', link: '/guide/grpc/sagas'},
                                {text: 'Hosting and Testing', link: '/guide/grpc/hosting-and-testing'},
                                {text: 'Samples', link: '/guide/grpc/samples'}
                            ]
                        }
                    ]
                },
                {
                    text: 'Durability and Persistence',
                    collapsed: true,
                    items: [
                        {text: 'Durable Inbox and Outbox Messaging', link: '/guide/durability/'},
                        {text: 'The Application Clock (TimeProvider)', link: '/guide/durability/time-provider'},
                        {text: 'Troubleshooting and Leadership Election', link: '/guide/durability/leadership-and-troubleshooting'},
                        {text: 'Connection Budgets', link: '/guide/durability/connection-budgets'},
                        {text: 'Node Roles: HTTP, Messaging and Durability Nodes', link: '/guide/durability/node-roles'},
                        {text: 'Sagas', link: '/guide/durability/sagas', collapsed: true, items: [
                                {text: 'Building Sagas: A Tutorial', link: '/guide/durability/saga-tutorial'},
                                {text: 'Sagas for Temporal and Durable Functions Users', link: '/guide/durability/sagas-for-workflow-users'},
                                {text: 'Saga Patterns', link: '/guide/durability/saga-patterns'},
                                {text: 'Compensation in Practice', link: '/guide/durability/saga-compensation'},
                                {text: 'Fan-Out, Fan-In and Sizing', link: '/guide/durability/saga-fan-in'},
                                {text: 'Parent and Child Sagas', link: '/guide/durability/saga-children'},
                                {text: 'Changing Sagas That Are Still Running', link: '/guide/durability/changing-running-sagas'},
                            ]},
                        {text: 'Event-Sourced Sagas', link: '/guide/durability/event-sourced-sagas'},
                        {text: 'Actors', link: '/guide/durability/actors'},
                        {text: 'Actor Recipes', link: '/guide/durability/actor-recipes'},
                        {text: 'Actors and an Unreachable Database', link: '/guide/durability/actor-error-handling'},
                        {text: 'Unit Testing Aggregate Handlers', link: '/guide/durability/unit-testing-aggregate-handlers'},
                        {text: 'Marten Integration', link: '/guide/durability/marten/',  collapsed: false, items: [
                                {text: 'Transactional Middleware', link: '/guide/durability/marten/transactional-middleware'},
                                {text: 'Transactional Outbox Support', link: '/guide/durability/marten/outbox'},
                                {text: 'Transactional Inbox Support', link: '/guide/durability/marten/inbox'},
                                {text: 'Operation Side Effects', link: '/guide/durability/marten/operations'},
                                {text: 'Fetching Query Specifications', link: '/guide/durability/marten/fetch-specifications'},
                                {text: 'Aggregate Handlers and Event Sourcing', link: '/guide/durability/marten/event-sourcing'},
                                {text: 'Event Forwarding to Wolverine', link: '/guide/durability/marten/event-forwarding'},
                                {text: 'Event Subscriptions', link: '/guide/durability/marten/subscriptions'},
                                {text: 'Subscription/Projection Distribution', link: '/guide/durability/marten/distribution'},
                                {text: 'Read Your Writes', link: '/guide/durability/marten/read-your-writes'},
                                {text: 'Sagas', link: '/guide/durability/marten/sagas'},
                                {text: 'Process Manager via Handlers', link: '/guide/durability/marten/process-manager-via-handlers'},
                                {text: 'Multi-Tenancy and Marten', link: '/guide/durability/marten/multi-tenancy'},
                                {text: 'Ancillary Marten Stores', link: '/guide/durability/marten/ancillary-stores'},
                            ]},
                        {text: 'Fisher Integration', link: '/guide/durability/fisher/', collapsed: true, items: [
                                {text: 'Transactional Outbox Support', link: '/guide/durability/fisher/outbox'},
                            ]},
                        {text: 'Polecat Integration', link: '/guide/durability/polecat/', collapsed: true, items: [
                                {text: 'Transactional Middleware', link: '/guide/durability/polecat/transactional-middleware'},
                                {text: 'Transactional Outbox Support', link: '/guide/durability/polecat/outbox'},
                                {text: 'Transactional Inbox Support', link: '/guide/durability/polecat/inbox'},
                                {text: 'Operation Side Effects', link: '/guide/durability/polecat/operations'},
                                {text: 'Aggregate Handlers and Event Sourcing', link: '/guide/durability/polecat/event-sourcing'},
                                {text: 'Event Forwarding to Wolverine', link: '/guide/durability/polecat/event-forwarding'},
                                {text: 'Event Subscriptions', link: '/guide/durability/polecat/subscriptions'},
                                {text: 'Subscription/Projection Distribution', link: '/guide/durability/polecat/distribution'},
                                {text: 'Sagas', link: '/guide/durability/polecat/sagas'},
                                {text: 'Multi-Tenancy and Polecat', link: '/guide/durability/polecat/multi-tenancy'},
                                {text: 'Ancillary Polecat Stores', link: '/guide/durability/polecat/ancillary-stores'},
                            ]},
                        {text: 'Sql Server Integration', link: '/guide/durability/sqlserver'},
                        {text: 'PostgreSQL Integration', link: '/guide/durability/postgresql'},
                        {text: 'MySQL Integration', link: '/guide/durability/mysql'},
                        {text: 'SQLite Integration', link: '/guide/durability/sqlite'},
                        {text: 'Oracle Integration', link: '/guide/durability/oracle'},
                        {text: 'RavenDb Integration', link: '/guide/durability/ravendb'},
                        {text: 'CosmosDB Integration', link: '/guide/durability/cosmosdb'},
                        {text: 'Amazon S3 Integration', link: '/guide/durability/amazon-s3'},
                        {text: 'Azure Blob Storage Integration', link: '/guide/durability/azure-blob-storage'},
                        {text: 'Redis Persistence', link: '/guide/durability/redis'},
                        {text: 'Entity Framework Core Integration', collapsed: false, link: '/guide/durability/efcore', items: [
                                {text: 'Transactional Middleware', link: '/guide/durability/efcore/transactional-middleware'},
                                {text: 'Transactional Inbox and Outbox', link: '/guide/durability/efcore/outbox-and-inbox'},
                                {text: 'Operation Side Effects', link: '/guide/durability/efcore/operations'},
                                {text: 'Saga Storage', link: '/guide/durability/efcore/sagas'},
                                {text: 'Multi-Tenancy', link: '/guide/durability/efcore/multi-tenancy'},
                                {text: 'Domain Events', link: '/guide/durability/efcore/domain-events'},
                                {text: 'Database Migrations', link: '/guide/durability/efcore/migrations'},
                                {text: 'Query Plans', link: '/guide/durability/efcore/query-plans'},
                                {text: 'Batch Queries', link: '/guide/durability/efcore/batch-queries'},
                                {text: 'Initial Data', link: '/guide/durability/efcore/initial-data'}

                            ]},
                        {text: 'Managing Message Storage', link: '/guide/durability/managing'},
                        {text: 'Dead Letter Storage', link: '/guide/durability/dead-letter-storage'},
                        {text: 'Claim Checks', link: '/guide/durability/claim-checks'},
                        {text: 'Idempotent Message Delivery', link:'/guide/durability/idempotency'}
                    ]
                },

            ]
        }
    },
    markdown: {
        linkify: false,
        config: (md) => {
            md.use(blockEmbedPlugin)
        }
    },
    ignoreDeadLinks: [/^https?:\/\/localhost/, /^https?:\/\//],
    vite: {
        plugins: [llmstxt()],
        // mermaid 11.17 imports fastdom, which is CommonJS. The mermaid plugin's own list of
        // dependencies to pre-bundle predates it, so the dev server would serve it raw and the
        // browser would fail on its missing default export, leaving every page blank
        optimizeDeps: {
            include: ['mermaid > fastdom', 'mermaid > fastdom/extensions/fastdom-promised.js']
        }
    }
}

export default defineConfig(withMermaid(config));
