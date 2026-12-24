# The .NET agent ecosystem outside Microsoft Agent Framework's own runtime (state as of 12 December 2026)

Research date: 2026-12-12. Every version and date below was read on that day from the linked page. "MEAI" = Microsoft.Extensions.AI, "FICC" = `FunctionInvokingChatClient`, "MAF" = Microsoft Agent Framework.

Verification caveats that apply throughout:

- Source files were read from the `main` branch of `dotnet/extensions` and `modelcontextprotocol/csharp-sdk` on 2026-12-12, through a fetch tool that summarizes the page. `FunctionInvokingChatClient.cs` is about 102,000 characters and the last ~2,000 (parts of `FunctionInvocationResult` and anything after) were not read. Quoted signatures were returned as code by the tool; anything described in prose is the tool's reading, not mine line by line.
- The Microsoft Learn API pages state the package version they document; that version is given per finding.
- The assignment used the type names `FunctionApprovalRequestContent`, `FunctionApprovalResponseContent` and "user-input request content". In the current API those are `ToolApprovalRequestContent`, `ToolApprovalResponseContent`, `InputRequestContent` and `InputResponseContent`. See the first section.

---

## 1. Microsoft.Extensions.AI: current state and exact API shape

### Takeaway
MEAI is at 11.1.0 (NuGet, 8 Dec 2026) and its function-calling loop, approval types, background-response/continuation-token types and JSON-polymorphic content model are all present in the stable package. The approval types have been renamed since early 2026: the loop now emits `ToolApprovalRequestContent` and consumes `ToolApprovalResponseContent`, and approval state lives in the message list rather than in the client instance.

### Cited Findings

Versions and cadence
- `Microsoft.Extensions.AI` latest stable is 11.1.0, last updated 12/8/2026. Preceding versions: 11.0.1 (11/21/2026), 11.0.0 (11/10/2026), 10.11.1 (11/20/2026), 10.11.0 (10/14/2026), 10.10.0 (9/9/2026), 10.9.0 (8/11/2026), 10.8.3 (7/27/2026), 10.8.0 (7/14/2026), 10.7.0 (6/9/2026), 10.6.0 (5/12/2026), 10.5.0 (4/15/2026). Supported frameworks: .NET 8.0, .NET Standard 2.0, .NET Framework 4.6.2, with dependency groups for net9.0, net10.0 and net11.0. It depends on `Microsoft.Extensions.AI.Abstractions` (>= 11.1.0). — [NuGet: Microsoft.Extensions.AI](https://www.nuget.org/packages/Microsoft.Extensions.AI)
- Release content, newest first (the releases page shows day and month only): v11.1.0 (09 Dec) added experimental "AI Decisions" APIs under `MEAI001` (`IDecisionClient`, `DecisionRequest`, `DecisionResponse`, `DecisionDefinition<TResult>`, `DelegatingDecisionClient`, `DecisionClientBuilder`, `LoggingDecisionClient`, OpenAI adapter `AsIDecisionClient`). v11.0.0 (11 Nov) "restored the neutral tool approval rejection message (#7913)". v10.11.0 (15 Oct) "honors `FunctionInvocationContext.Terminate` when the function throws", changed the default tool-rejection message, and fixed `ChatResponseUpdate.Clone` dropping `ContinuationToken`. v10.10.0 (14 Sep) removed the experimental OpenAI Assistants APIs. v10.9.0 (12 Aug) added experimental routing/failover (`RoutingChatClient`, `FailoverChatClient`, `SemanticRoutingChatClient`, `OrderedFailoverChatClient`). — [dotnet/extensions releases](https://github.com/dotnet/extensions/releases)
- v10.6.0 (12 May) removed the experimental `MEAI001` marker from `ResponseContinuationToken` and the background-response APIs via PR #7512, "Stabilize ResponseContinuationToken / background-response APIs". — [dotnet/extensions v10.6.0](https://github.com/dotnet/extensions/releases/tag/v10.6.0)

`FunctionInvokingChatClient` (docs page states "Microsoft.Extensions.AI v11.0.0", page updated 2026-11-11)
- Declaration: `public class FunctionInvokingChatClient : Microsoft.Extensions.AI.DelegatingChatClient`. Constructor: `FunctionInvokingChatClient(IChatClient, ILoggerFactory, IServiceProvider)`. — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Loop semantics, quoted: "When this client receives a FunctionCallContent in a chat response from its inner IChatClient, it responds by invoking the corresponding AIFunction defined in Tools (or in AdditionalTools), producing a FunctionResultContent that it sends back to the inner client. This loop is repeated until there are no more function calls to make, or until another stop condition is met, such as hitting MaximumIterationsPerRequest." — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Declaration-only tools, quoted: "If a requested function is an AIFunctionDeclaration but not an AIFunction, the FunctionInvokingChatClient will not attempt to invoke it, and instead allow that FunctionCallContent to pass back out to the caller. It is then that caller's responsibility to create the appropriate FunctionResultContent for that call and send it back as part of a subsequent request." — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Approval, quoted: "if a requested function is an ApprovalRequiredAIFunction, the FunctionInvokingChatClient will not attempt to invoke it directly. Instead, it will replace that FunctionCallContent with a ToolApprovalRequestContent that wraps the FunctionCallContent and indicates that the function requires approval before it can be invoked. The caller is then responsible for responding to that approval request by sending a corresponding ToolApprovalResponseContent in a subsequent request. The FunctionInvokingChatClient will then process that approval response and invoke the function as appropriate." — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Approval is all-or-nothing per response, quoted: "if any FunctionCallContent is received for a function that requires approval, all received FunctionCallContent in that same response will also require approval, even if they were not ApprovalRequiredAIFunction instances. If this is a concern, consider requesting that multiple tool call requests not be made in a single response, by setting AllowMultipleToolCalls to false." — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Thread safety, quoted: the client "is thread-safe for concurrent use so long as the AIFunction instances employed as part of the supplied ChatOptions are also safe"; `AllowConcurrentInvocation` is `false` by default, "but even with that set to false (the default), multiple concurrent requests to this same instance and using the same tools could result in those tools being used concurrently (one per request)." — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Properties: `AdditionalTools`, `AllowConcurrentInvocation`, `CurrentContext` (the `FunctionInvocationContext` for the current invocation), `FunctionInvocationServices`, `FunctionInvoker`, `IncludeDetailedErrors`, `MaximumConsecutiveErrorsPerRequest`, `MaximumIterationsPerRequest`, `TerminateOnUnknownCalls`. Methods: `GetResponseAsync`, `GetStreamingResponseAsync`, `InvokeFunctionAsync(FunctionInvocationContext, CancellationToken)`, `CreateResponseMessages(ReadOnlySpan<FunctionInvokingChatClient.FunctionInvocationResult>)`. — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- Defaults read from source on `main`: `MaximumIterationsPerRequest = 40`, `MaximumConsecutiveErrorsPerRequest = 3`, `AllowConcurrentInvocation = false`, `IncludeDetailedErrors = false`, `TerminateOnUnknownCalls = false`. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- `FunctionInvoker` signature: `public Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>>? FunctionInvoker { get; set; }`. When set, `InvokeFunctionAsync` calls the delegate instead of invoking the function directly. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- Error handling in source: a failed invocation produces the result text "Error: Function failed."; with `IncludeDetailedErrors = true` the exception message is appended; `FunctionResultContent.Exception` is set; when consecutive failing iterations exceed `MaximumConsecutiveErrorsPerRequest` the exception is rethrown (a single exception via `ExceptionDispatchInfo`, several as `AggregateException`). — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- Unknown and non-invocable tools in source: an unknown function name yields `Error: Requested function "{name}" not found.` unless `TerminateOnUnknownCalls` is true; a matching tool that is an `AIFunctionDeclaration` but not an `AIFunction` ends the loop and returns the response to the caller regardless of `TerminateOnUnknownCalls`. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- Termination in source: each invocation result carries a terminate flag; the loop ends after adding the result messages if any result has it set (`results.Exists(static r => r.Terminate)`). — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- Conversation handling in source: if a response carries a `ConversationId` the client sends only new messages on the next iteration, otherwise it resends the rebuilt full history; it clears `ChatOptions.ContinuationToken` before the next iteration; processed function calls are marked `InformationalOnly` so that another FICC in the pipeline does not invoke them again, and a call whose `CallId` already has a `FunctionResultContent` in the same response is treated as server-handled. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)

`AIFunction`, `AIFunctionDeclaration`, `ApprovalRequiredAIFunction`
- `public abstract class AIFunction : AIFunctionDeclaration` with `public ValueTask<object?> InvokeAsync(AIFunctionArguments? arguments = null, CancellationToken cancellationToken = default)`, `protected abstract ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)`, `public virtual MethodInfo? UnderlyingMethod => null;`, `public virtual JsonSerializerOptions JsonSerializerOptions => AIJsonUtilities.DefaultOptions;` and `public AIFunctionDeclaration AsDeclarationOnly()`, which "creates a new object that describes the function but that can't be invoked." — [AIFunction.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI.Abstractions/Functions/AIFunction.cs)
- `public sealed class ApprovalRequiredAIFunction : Microsoft.Extensions.AI.DelegatingAIFunction`, constructor `ApprovalRequiredAIFunction(AIFunction)`. Remarks: "This class simply augments an AIFunction with an indication that approval is required before invocation. It does not enforce the requirement for user approval; it is the responsibility of the invoker to obtain that approval before invoking the function." The page (Microsoft.Extensions.AI.Abstractions v10.11.0) inherits `ReturnJsonSchema`, `JsonSchema`, `InnerFunction` from `DelegatingAIFunction`. — [Learn: ApprovalRequiredAIFunction](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.approvalrequiredaifunction)
- The namespace also contains `AIFunctionFactory` ("factory methods for creating commonly-used implementations of AIFunction"), `AIFunctionFactoryOptions` (with `ParameterBindingOptions` produced by a `ConfigureParameterBinding` delegate), `AIFunctionArguments`, `AIFunctionNameAttribute`, `AIParameterNameAttribute`, `DelegatingAIFunction`, `AITool`, `AIJsonUtilities`. — [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)

`ChatOptions` (page states Microsoft.Extensions.AI.Abstractions v10.11.0)
- Properties: `AdditionalProperties`, `AllowBackgroundResponses`, `AllowMultipleToolCalls`, `ContinuationToken`, `ConversationId`, `FrequencyPenalty`, `Instructions`, `MaxOutputTokens`, `ModelId`, `PresencePenalty`, `RawRepresentationFactory`, `Reasoning`, `ResponseFormat`, `Seed`, `StopSequences`, `Temperature`, `ToolMode`, `Tools`, `TopK`, `TopP`; `Clone()` and a copy constructor. — [Learn: ChatOptions](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.chatoptions)

Content model and the approval types
- `AIContent` carries `[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]` and these derived-type discriminators on `main`: `data`, `error`, `functionCall`, `functionResult`, `hostedFile`, `hostedVectorStore`, `text`, `reasoning`, `uri`, `usage`, `toolCall`, `toolResult`, `inputRequest`, `inputResponse`, `toolApprovalRequest`, `toolApprovalResponse`, `mcpServerToolCall`, `mcpServerToolResult`, `imageGenerationToolCall`, `imageGenerationToolResult`, `codeInterpreterToolCall`, `codeInterpreterToolResult`, `webSearchToolCall`, `webSearchToolResult`. `RawRepresentation` is `[JsonIgnore]`; `Annotations` and `AdditionalProperties` are serialized. — [AIContent.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI.Abstractions/Contents/AIContent.cs)
- `public sealed class ToolApprovalRequestContent : InputRequestContent`, `[JsonConstructor]` constructor `ToolApprovalRequestContent(string requestId, ToolCallContent toolCall)`, property `public ToolCallContent ToolCall { get; }`, method `public ToolApprovalResponseContent CreateResponse(bool approved, string? reason = null)` returning `new ToolApprovalResponseContent(RequestId, approved, ToolCall) { Reason = reason }`. The class has no `[Experimental]` attribute; only the `RequiresConfirmation` property is experimental (`DiagnosticIds.Experiments.AIApprovalsInvocationRequired`) and `[JsonIgnore]`, backed by an internal `[JsonInclude] [JsonPropertyName("requiresConfirmation")]` member. — [ToolApprovalRequestContent.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI.Abstractions/Contents/ToolApprovalRequestContent.cs)
- The namespace lists `InputRequestContent` ("Represents a request for input from the user or application"), `InputResponseContent`, `ToolApprovalRequestContent`, `ToolApprovalResponseContent`, `ToolCallContent`, `ToolResultContent`, `FunctionCallContent`, `FunctionResultContent`. It does not list `FunctionApprovalRequestContent`, `FunctionApprovalResponseContent` or `UserInputRequestContent`. — [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)
- A search snippet of source.dot.net still shows a file `FunctionApprovalRequestContent.cs` described as `[Experimental("MEAI001")] public sealed class FunctionApprovalRequestContent` deriving from `UserInputRequestContent`, alongside `ToolApprovalRequestContent : InputRequestContent`. I did not open that page; it conflicts with the Learn namespace listing and the `main` source, and is probably a stale index of an older build. — [source.dot.net: FunctionApprovalRequestContent.cs](https://source.dot.net/Microsoft.Extensions.AI.Abstractions/Contents/FunctionApprovalRequestContent.cs.html); contradicted by [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)
- A February 2026 issue on the MAF repository still describes the approval flow with the old name `FunctionApprovalRequestContent`, which dates the rename to after 25 Feb 2026. — [microsoft/agent-framework#4265](https://github.com/microsoft/agent-framework/issues/4265)

Pipeline middleware, streaming, structured output, reducers
- Present in the namespace: `ChatClientBuilder`; `DelegatingChatClient` ("optional base class for an IChatClient that passes through calls to another instance"); `FunctionInvokingChatClientBuilderExtensions`; `OpenTelemetryChatClient` ("implements the OpenTelemetry Semantic Conventions for Generative AI systems") with `OpenTelemetryChatClientBuilderExtensions`; `DistributedCachingChatClient` ("caches the results of response calls, storing them as JSON in an IDistributedCache") with `DistributedCachingChatClientBuilderExtensions`; `CachingChatClient`; `LoggingChatClient`; `ConfigureOptionsChatClient`; `ReducingChatClient` with `IChatReducer`, `MessageCountingChatReducer`, `SummarizingChatReducer`; `ChatResponseUpdate` ("a single streaming response chunk") and `ChatResponseExtensions`; `ChatResponse<T>` and `ChatClientStructuredOutputExtensions`; `ChatResponseFormatJson`. — [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)
- Structured-output extension signatures include `GetResponseAsync<T>(IChatClient, IEnumerable<ChatMessage>, ChatOptions, Nullable<Boolean>, CancellationToken)` and an overload taking `JsonSerializerOptions`. — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- The namespace now also has a realtime stack with its own function loop: `IRealtimeClient`, `IRealtimeClientSession`, `FunctionInvokingRealtimeClient`, `OpenAIRealtimeClient`. — [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)

### Inferences
- The stable surface a library author builds on is: `IChatClient` + `ChatOptions.Tools` holding `AIFunction` / `AIFunctionDeclaration` / `ApprovalRequiredAIFunction`, a `ChatClientBuilder` pipeline, and JSON-polymorphic `ChatMessage`/`AIContent`. Nothing in that surface has an "experimental" marker at class level in the pages and files read, apart from `ToolApprovalRequestContent.RequiresConfirmation` and the new Decisions and routing clients.
- A design written against the names `FunctionApprovalRequestContent` / `FunctionApprovalResponseContent` / `UserInputRequestContent` needs updating to `ToolApprovalRequestContent` / `ToolApprovalResponseContent` / `InputRequestContent` / `InputResponseContent`.
- The approval area is still moving in small ways: five approval-related issues were open or recently fixed in the second half of 2026 (see section 2), and the default rejection text changed in 10.11.0 and again in 11.0.0.

### Gaps
- I did not find the release in which the approval types were renamed and stabilized; the 10.6.0 notes cover only continuation tokens, and the notes for 10.5.x, 10.7.0 and 10.8.x were not read. The claim "approval types are stable" rests on the absence of `[Experimental]` on `ToolApprovalRequestContent` in `main` and on the Learn pages showing no preview banner; an API diff would settle it.
- MEAI's original GA date was not re-verified in this session.
- `AIFunctionFactory.Create` overloads and `AIFunctionFactoryOptions` members (for example how a custom `AIFunction` subclass supplies `JsonSchema`) were not read in detail; subclassing `AIFunction` directly and overriding `InvokeCoreAsync` is confirmed possible from the abstract signature.
- `IChatClient`'s own page and `ChatResponseUpdate`'s members were not opened; only their presence and one-line descriptions were confirmed.
- `FunctionInvocationContext` members (`Terminate`, `Iteration`, `CallContent`, etc.) and whether concurrent invocation uses `Task.WhenAll` are in the part of the code not read.

---

## 2. Can the function-calling loop be suspended, serialized and resumed in another process? Is FICC usable for tool calls that take minutes or hours?

### Takeaway
Approval is the only suspend point FICC offers, and it is resumable across processes because pending approvals are reconstructed from the message list, not from instance state. There is no built-in way to suspend on a long-running tool: FICC awaits each `AIFunction` inline, and the feature request for async suspend/resume has sat in the MAF backlog since February 2026, so hours-long tools require either declaration-only tools with a caller-driven loop or a tool that returns immediately with a tracking id.

### Cited Findings
- On a request containing approval content, FICC scans the incoming messages, matches `ToolApprovalRequestContent` to `ToolApprovalResponseContent` by `RequestId`, and throws `InvalidOperationException` for a request with no matching response. Pending approvals are not held in an instance dictionary; request ids take the form `ficc_{callId}`. On rejection the function is not run and a `FunctionResultContent` with "Tool call invocation rejected." plus any reason is produced. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- Temporal's official .NET plugin relies on exactly this: an `ApprovalRequiredAIFunction` makes the run return a `ToolApprovalRequestContent`, the workflow waits with `Workflow.WaitConditionAsync` with no activity open, and the answer is `request.CreateResponse(approved)` on the same session. It notes "Request IDs are `ficc_` plus the function call ID" and that responses bind to the recorded call. — [Temporal docs: Microsoft Agent Framework (.NET)](https://docs.temporal.io/develop/dotnet/integrations/microsoft-agent-framework)
- Declaration-only tools give a second exit: FICC "will not attempt to invoke it, and instead allow that FunctionCallContent to pass back out to the caller. It is then that caller's responsibility to create the appropriate FunctionResultContent for that call and send it back as part of a subsequent request." — [Learn: FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient)
- The gap is documented by users: issue "[Feature]: Native Async Tool/Function Support — Agent Suspend & Resume on Long-Running Tool Calls" (opened 25 Feb 2026, state Open, project status "Backlog") says FICC "immediately invokes it, waits for the result, and feeds it back — all within a single RunAsync call" and that this "doesn't work for real-world async operations where a tool triggers an external process". It proposes `AsyncAIFunction`, `AsyncFunctionRequestContent` and `AsyncFunctionResponseContent`. No maintainer has stated a recommended approach; activity is triage labels only. A commenter (6 Jun 2026) pointed out that dispatch is already a side effect, so resume needs idempotency, reconciliation and dispatch state. — [microsoft/agent-framework#4265](https://github.com/microsoft/agent-framework/issues/4265)
- Open or recent approval defects in `dotnet/extensions`: #7834 (approved function results placed before earlier messages when an empty message follows the last approval response), #7916 (FICC splits an approved tool call from the rest of its message), #7783 (default rejection message causes models to re-request approval), #7974 (API proposal to let callers replace the rejected-call result), #7996 (API proposal `FunctionResultContent.IsError`), #7800 (`Terminate` ignored when the function throws; the 10.11.0 notes list a fix). — [#7834](https://github.com/dotnet/extensions/issues/7834), [#7916](https://github.com/dotnet/extensions/issues/7916), [#7783](https://github.com/dotnet/extensions/issues/7783), [#7974](https://github.com/dotnet/extensions/issues/7974), [#7996](https://github.com/dotnet/extensions/issues/7996), [#7800](https://github.com/dotnet/extensions/issues/7800)
- JSON persistence: `AIContent` is `$type`-polymorphic with discriminators for function call/result and approval request/response content, and `RawRepresentation` is excluded from JSON. `DistributedCachingChatClient` already stores chat responses "as JSON in an IDistributedCache". `ResponseContinuationToken` ships its own `ResponseContinuationToken.Converter`. — [AIContent.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI.Abstractions/Contents/AIContent.cs); [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)
- Serialization of approval content has needed fixes: the 10.8.3 notes describe changing how experimental `ToolApprovalRequestContent.RequiresConfirmation` serializes so it "no longer leaks into consumer source-generated JSON". — [newreleases.io: dotnet/extensions v10.8.3](https://newreleases.io/project/github/dotnet/extensions/release/v10.8.3)
- Durable-execution vendors do not let FICC own the loop. Temporal's official plugin: "`FunctionInvokingChatClient` is rejected in the Worker factory", and the plugin "runs the loop itself" with each model call as the `MicrosoftAgentFramework.InvokeModel` activity. The community Temporal package says "managed sessions own their model/tool loop". Microsoft's Durable Task extension "internally implements entity-based agent loops". — [Temporal docs](https://docs.temporal.io/develop/dotnet/integrations/microsoft-agent-framework); [temporal-community/temporal-dotnet-agents](https://github.com/temporal-community/temporal-dotnet-agents); [Learn: Durable Task extension for MAF](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)

### Inferences
- Soundness of the planned design ("FICC owns the loop, each tool is an `AIFunction` that dispatches a message, conversation is a saga"):
  - It works as written only when each tool message completes within one handler execution (request/reply awaited inside `InvokeCoreAsync`). In that mode the unit of durability is one whole `GetResponseAsync` call, which can span up to 40 model round trips. A crash in iteration N loses the in-memory history of iterations 1..N-1 and, on retry, re-runs the model and re-dispatches every tool message. Tool handlers must therefore be idempotent, and the tool-call id is not stable across a retry because the model generates a new one.
  - FICC gives three seams that reduce that window without abandoning it: `FunctionInvoker` (wrap every invocation, for example to checkpoint the history or to send through the bus), `FunctionInvocationContext.Terminate` (stop the loop after a dispatch), and `MaximumIterationsPerRequest`.
  - For tools that outlive a handler (minutes to hours, human steps other than yes/no approval), the documented route is `AsDeclarationOnly()`: FICC returns the `FunctionCallContent`, the saga persists the message list and publishes the tool message, and a later reply message appends a `FunctionResultContent` and calls the model again. In that mode FICC contributes little beyond approval processing; the saga is the loop. This is what Temporal, the Temporal community package and the Durable Task extension each chose.
  - A hybrid is plausible and uses only documented behaviour: keep FICC, register fast idempotent tools as real `AIFunction`s and slow tools as declarations, and treat "response contains unresolved `FunctionCallContent` or `ToolApprovalRequestContent`" as the saga's suspend condition.
  - Wrapping tools in `ApprovalRequiredAIFunction` yields a durable pause before the tool batch runs, with the caveat that one approval-required call converts every call in that response to approval-required unless `AllowMultipleToolCalls = false`.
- Persisting `List<ChatMessage>` as JSON in saga state is supported by the type model. The risk items are the open ordering defects around approval responses (#7834, #7916), which matter precisely when history is rehydrated and re-sent.

### Gaps
- I did not verify how `FunctionCallContent.Arguments` (a dictionary of `object?`) and `FunctionResultContent.Result` (`object?`) round-trip; after deserialization they are presumably `JsonElement` values, and `FunctionResultContent.Exception` presumably does not survive. Neither was confirmed from source.
- No `dotnet/extensions` issue or design note about durable or resumable function calling was found; the only design discussion located is the MAF issue above.
- Whether FICC tolerates a history in which a `FunctionCallContent` is answered several requests later with unrelated messages in between was not tested.

---

## 3. Hosted/server-side tools and background responses

### Takeaway
Background responses are a stable MEAI feature since 10.6.0 (12 May 2026) and give a provider-side resumable operation identified by a serializable `ResponseContinuationToken`, but only where the provider supports it. Hosted tools run inside the provider and never reach local dispatch, so they bypass any bus-based tool execution.

### Cited Findings
- `ChatOptions.AllowBackgroundResponses` ("whether the background responses are allowed") and `ChatOptions.ContinuationToken` ("the continuation token for resuming and getting the result of the chat response identified by this token"). `ResponseContinuationToken` "Represents a token used to resume, continue, or rehydrate an operation across multiple scenarios/calls, such as resuming a streamed response from a specific point or retrieving the result of a long-running operation", with a `ResponseContinuationToken.Converter` for JSON. — [Learn: ChatOptions](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.chatoptions); [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)
- Stabilized by PR #7512 in v10.6.0. — [dotnet/extensions v10.6.0](https://github.com/dotnet/extensions/releases/tag/v10.6.0)
- Usage contract in the MAF docs: a null continuation token means the operation is finished (completed, failed, or needs input); in streaming each update carries a token and the last one can be stored and passed back to resume after an interruption; the feature depends on the underlying service supporting long-running operations. — [Learn: MAF background responses](https://learn.microsoft.com/en-us/agent-framework/agents/background-responses)
- FICC clears `ContinuationToken` before its next iteration so the inner client handles the function result rather than re-fetching the operation. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)
- Temporal's plugin lists "Background responses (`AllowBackgroundResponses`, `ContinuationToken`) are unsupported." — [Temporal docs](https://docs.temporal.io/develop/dotnet/integrations/microsoft-agent-framework)
- Hosted tool types: `HostedCodeInterpreterTool`, `HostedFileSearchTool`, `HostedImageGenerationTool`, `HostedMcpServerTool`, `HostedWebSearchTool`, `HostedToolSearchTool` ("search for and selectively load tool definitions on demand"), with `HostedMcpServerToolApprovalMode` variants `HostedMcpServerToolAlwaysRequireApprovalMode`, `HostedMcpServerToolNeverRequireApprovalMode`, `HostedMcpServerToolRequireSpecificApprovalMode`. Matching content types: `McpServerToolCallContent`, `McpServerToolResultContent`, `CodeInterpreterToolCallContent`/`ResultContent`, `WebSearchToolCallContent`/`ResultContent`, `ImageGenerationToolCallContent`/`ResultContent`. — [Learn: Microsoft.Extensions.AI namespace](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai)
- FICC treats a function call that already has a result in the same response as server-handled and marks it informational. — [FunctionInvokingChatClient.cs](https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI/ChatCompletion/FunctionInvokingChatClient.cs)

### Inferences
- A continuation token is a natural saga field: start a background response, store the token, schedule a delayed message to poll. That makes the model call itself survive a process restart, which a plain `GetResponseAsync` does not.
- Background responses cover long model work and provider-hosted tools. They do not solve long local tools, because a local function call ends the provider-side operation and returns control to the client.
- Hosted MCP tools with approval use the same `ToolApprovalRequestContent` flow (the request wraps a `ToolCallContent`, of which `McpServerToolCallContent` is one kind), so one approval path in a saga can serve both local and hosted tools.

### Gaps
- Which providers besides the OpenAI Responses API honour `AllowBackgroundResponses` was not confirmed; one localized MAF page says only OpenAI Responses-based agents do, which I saw only as a search snippet.
- The exact inheritance of `McpServerToolCallContent` from `ToolCallContent` was not read from source.

---

## 4. The official MCP C# SDK

### Takeaway
The `ModelContextProtocol` package is GA and at 2.4.1 (4 Dec 2026), implementing the 2026-07-28 spec: stateless HTTP by default, Multi Round-Trip Requests replacing server-initiated elicitation/sampling, and long-running Tasks in an opt-in package with a pluggable `IMcpTaskStore`. An `AIFunction` can be exposed as an MCP server tool directly, and MCP client tools are `AIFunction`s, so one handler-backed function can serve both surfaces.

### Cited Findings
- v1.0 shipped 5 March 2026 with full support for the 2025-11-25 spec; Tasks were then "an experimental feature of the 2025-11-25 MCP specification that provides durable state tracking and deferred result retrieval for MCP requests". — [.NET Blog: Release v1.0 of the official MCP C# SDK](https://devblogs.microsoft.com/dotnet/release-v10-of-the-official-mcp-csharp-sdk/)
- v2.0 was announced 28 July 2026 and implements the 2026-07-28 spec revision. `HttpServerTransportOptions.Stateless` now defaults to `true`; the `initialize`/`initialized` handshake and the `Mcp-Session-Id` header are dropped; stateful options are deprecated under `MCP9004`/`MCP9006`. — [.NET Blog: MCP C# SDK v2.0](https://devblogs.microsoft.com/dotnet/?p=60488)
- Multi Round-Trip Requests (SEP-2322): a tool returns an `InputRequiredResult` with input requests and an opaque `requestState`; the client re-issues the same `tools/call` with `inputResponses`. Server side: throw `InputRequiredException`, build requests with `InputRequest.ForElicitation(...)`, `InputRequest.ForSampling(...)`, `InputRequest.ForRootsList(...)`, check `McpServer.IsMrtrSupported`. Client side: `McpClient` resolves MRTR automatically when handlers are registered. — [.NET Blog: MCP C# SDK v2.0](https://devblogs.microsoft.com/dotnet/?p=60488)
- Elicitation and sampling: `ElicitAsync` works on stateful sessions but throws in stateless mode; `UrlElicitationRequiredException` covers URL-mode consent; `SampleAsync` and `RequestRootsAsync` are deprecated under `MCP9005` and throw in stateless mode. — [.NET Blog: MCP C# SDK v2.0](https://devblogs.microsoft.com/dotnet/?p=60488)
- Tasks (SEP-2663): "long-running tool execution with client polling and pluggable persistence", in the opt-in `ModelContextProtocol.Extensions.Tasks` package; `.WithTasks(store)` on servers, `CallToolWithPollingAsync` / `CallToolAsTaskAsync` on clients; `InMemoryMcpTaskStore` is for development, production needs a durable `IMcpTaskStore`. The 2.0 Tasks are not wire-compatible with the experimental Tasks of v1.3.x/v1.4.x. — [.NET Blog: MCP C# SDK v2.0](https://devblogs.microsoft.com/dotnet/?p=60488)
- Packages: `ModelContextProtocol.Core`, `ModelContextProtocol`, `ModelContextProtocol.AspNetCore`, `ModelContextProtocol.Extensions.Tasks`, `ModelContextProtocol.Extensions.Apps` (experimental). Targets net8.0, net9.0, net10.0, netstandard2.0. — [.NET Blog: MCP C# SDK v2.0](https://devblogs.microsoft.com/dotnet/?p=60488)
- NuGet: 2.4.1 (12/4/2026), 2.4.0 (11/7/2026), 2.3.1 (11/3/2026), 2.3.0 (10/20/2026), 2.2.0 (8/13/2026), 2.1.0 (8/5/2026), 2.0.0 (7/28/2026). — [NuGet: ModelContextProtocol](https://www.nuget.org/packages/ModelContextProtocol)
- Server side accepts an `AIFunction`: `public static McpServerTool Create(AIFunction function, McpServerToolCreateOptions? options = null)`, which "Creates an McpServerTool that wraps the specified AIFunction" and "does not provide all of the special parameter handling for MCP-specific concepts, like McpServer." Other overloads take a `Delegate` or `MethodInfo` and bind `CancellationToken`, `IServiceProvider`, `McpServer` and `IProgress<ProgressNotificationValue>` specially. — [McpServerTool.cs](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/src/ModelContextProtocol.Core/Server/McpServerTool.cs)
- Client side: `public sealed class McpClientTool : AIFunction`, "Provides an AIFunction that calls a tool via an McpClient". — [McpClientTool.cs](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/src/ModelContextProtocol.Core/Client/McpClientTool.cs)

### Inferences
- "Message handlers as MCP tools" needs no second abstraction: build one `AIFunction` per handler, hand it to `ChatOptions.Tools` for the in-process loop and to `McpServerTool.Create(AIFunction, ...)` for the MCP server.
- An `IMcpTaskStore` backed by the same durable store as the saga, with the task completing when the handler's reply message arrives, is the MCP-native answer to tools that take minutes or hours. The SDK ships only an in-memory store, so that is unclaimed ground.
- MRTR's "return input-required plus opaque `requestState`, be re-invoked later" is structurally the same suspend/resume contract as MEAI's approval content, expressed at the protocol level, and it suits stateless servers behind a load balancer.

### Gaps
- `IMcpTaskStore`'s members and whether any third party ships a durable implementation were not checked.
- The `ModelContextProtocol` NuGet page did not list its `Microsoft.Extensions.AI.Abstractions` dependency (it is on `ModelContextProtocol.Core`), so the exact MEAI version the SDK compiles against is unverified.

---

## 5. Semantic Kernel

### Takeaway
Semantic Kernel is in maintenance: Microsoft calls MAF its "enterprise-ready successor", the repository remains public and unarchived, and the Process Framework is still listed as a feature with no stated future. The migration path is the published SK-to-MAF guide.

### Cited Findings
- The repository README banner (read 2026-12-12): "Microsoft Agent Framework (MAF) is the enterprise‑ready successor to Semantic Kernel" and "Microsoft Agent Framework is now available at version 1.0 as a production-ready release". No archive banner is shown; the Process Framework appears only as a feature line: "Process Framework: Model complex business processes with a structured workflow approach." — [microsoft/semantic-kernel](https://github.com/microsoft/semantic-kernel)
- Microsoft's FAQ says it will support Semantic Kernel for at least one year after MAF leaves preview and is generally available. — [Semantic Kernel and Microsoft Agent Framework (Microsoft blog)](https://devblogs.microsoft.com/semantic-kernel/semantic-kernel-and-microsoft-agent-framework/)
- VentureBeat reported that AutoGen and Semantic Kernel "remain in maintenance mode" with no breaking changes planned. — [VentureBeat](https://venturebeat.com/orchestration/microsoft-retires-autogen-and-debuts-agent-framework-to-unify-and-govern)
- MAF reached Release Candidate on 19 Feb 2026 with migration guidance for SK and AutoGen projects. — [Microsoft blog: migrate SK and AutoGen projects to MAF RC](https://devblogs.microsoft.com/agent-framework/migrate-your-semantic-kernel-and-autogen-projects-to-microsoft-agent-framework-release-candidate/)
- Migration guide for .NET: namespace updates, simpler agent creation, `Invoke` renamed to `Run`. — [Learn: migrate from Semantic Kernel](https://learn.microsoft.com/en-us/agent-framework/migration-guide/from-semantic-kernel)
- Third-party frameworks still build on SK: Elsa's `Elsa.Agents.AzureOpenAI` depends on `Microsoft.SemanticKernel.Connectors.AzureOpenAI`. — [NuGet: Elsa.Agents.AzureOpenAI](https://www.nuget.org/packages/Elsa.Agents.AzureOpenAI)

### Inferences
- If MAF 1.0 went GA on 3 April 2026 (a date found only in secondary sources), the stated support floor for SK runs to about April 2027.
- The Process Framework's role is taken by MAF workflows; I found no statement that it will be ported or retired on a date.

### Gaps
- No primary source giving the MAF GA date or an explicit Process Framework end-of-life was read. A February 2025 roadmap had planned to take the Process Framework out of preview by Q2 2025; whether that happened was not confirmed.

---

## 6. AutoGen for .NET and AutoGen Core's actor runtime

### Takeaway
AutoGen is finished: the repository was archived on 20 November 2026 with an explicit no-support notice, and its message-passing Core with an Orleans-backed distributed runtime survives only as reference code.

### Cited Findings
- README notice: "Microsoft is not providing bug fixes, security fixes, new features, or support for this project." Archive note: "This repository was archived by the owner on Nov 20, 2026." The README says the architecture "remains available for historical/reference purposes" and "For new projects, we recommend Microsoft Agent Framework." — [microsoft/autogen](https://github.com/microsoft/autogen)
- The README still describes the Core API as implementing "message passing, event-driven agents, and local and distributed runtime". — [microsoft/autogen](https://github.com/microsoft/autogen)
- The .NET Core docs described a distributed runtime that "uses Microsoft Orleans to provide resilience, persistence, and integration with messaging services". — [AutoGen .NET Core docs](https://microsoft.github.io/autogen/dotnet/dev/core/index.html)

### Inferences
- AutoGen Core was the closest thing Microsoft shipped to "agents as message handlers on a runtime with a distributed backend" in .NET. It was not carried into MAF as a messaging runtime; MAF's durability story is the Durable Task extension instead (section 10).

### Gaps
- The date and version of the last AutoGen .NET release were not shown on the archived page. Secondary sources give 2 October 2025 for the maintenance announcement.

---

## 7. Orleans

### Takeaway
Orleans names AI agent sessions as a target scenario on its site and is building a .NET 11-only "durable" stack (journaling, durable jobs, messaging, durable tasks) that is still alpha. There is no official Orleans agent library or MAF integration; the one packaged option is the community FabrCore.

### Cited Findings
- The Orleans site lists "AI agents and conversational sessions" as a scenario: "Manage conversation state, tool configuration, pending work, and coordination for each agent session." It does not mention MAF or link to agent samples. — [Orleans site](https://dotnet.github.io/orleans/)
- PR #11717, "refactor(durable): consolidate durable libraries into Orleans.Durable packages", covers Journaling, Durable Jobs, Messaging and DurableTasks and targets .NET 11 only. — [dotnet/orleans#11717](https://github.com/dotnet/orleans/pull/11717)
- The v10.4.0 release notes say the Journaling and Durable Jobs packages continue as 10.4.0-alpha.1. — [dotnet/orleans v10.4.0](https://github.com/dotnet/orleans/releases/tag/v10.4.0)
- FabrCore (owner Vulcan365 LLC, Apache-2.0): `FabrCore.Client.Orleans` 2.2.4, updated 11/27/2026, 6.2K total downloads; describes agents that run as distributed Orleans actors; depends on `Microsoft.Orleans.Client` (>= 10.4.2); README says the source targets MAF 1.20.0 and uses MEAI abstractions for model access; state is in memory by default and persistent with a SQL connection through the default SQL Orleans provider. — [NuGet: FabrCore.Client.Orleans](https://www.nuget.org/packages/FabrCore.Client.Orleans)
- Community articles argue grains fit agents because state survives failures and idle grains deactivate. — [DEV: Building stateful AI agents at scale with Microsoft Orleans](https://dev.to/sreeni5018/building-stateful-ai-agents-at-scale-with-microsoft-orleans-4n14)

### Inferences
- In an Orleans-hosted agent the tool call is an inline call inside the grain turn; conversation state is grain state; a long human wait is free because the grain deactivates. Delivery for tool side effects is whatever the grain call gives (at-most-once by default), with no outbox.
- Orleans's durable stack, once out of alpha, is the most likely first-party competitor to "conversation as saga" in the Microsoft ecosystem.

### Gaps
- The Orleans scenarios guide section on AI agents was not opened. FabrCore's tool-invocation and inter-agent messaging mechanics are not documented on the NuGet page, and whether an agent maps one-to-one to a grain is not stated there.

---

## 8. Akka.NET

### Takeaway
There is no Akka.NET agent library. "Akka Agents" is a JVM product from Akka (akka.io) on the Java SDK. Petabridge's own entry is Netclaw (6 July 2026), an open-source autonomous assistant application in which Akka.NET actors are the agents.

### Cited Findings
- Akka's Agent component, MCP exposure and the setting `akka.javasdk.agent.max-tool-call-steps` (default 100) belong to the Java SDK. — [Akka docs: agents](https://doc.akka.io/java/agents.html); [Akka Agents](https://akka.io/akka-agents)
- Petabridge blog posts in 2026 (complete visible list): "Akka.Reminders: a Reliable, High-Speed, Durable, Distributed Scheduler for .NET" (17 Nov), "Improving Messaging Safety with Time-to-Live Values (TTLs) and Expiring Messages" (29 Sep), "Run Local Akka.NET Clusters with Aspire" (23 Sep), "Building a Distributed Job Scheduler with Akka.NET" (31 Jul), "Introducing Netclaw: An Always-On, Autonomous Agent Built on Akka.NET" (6 Jul), "Managing Long-Running Tasks Inside Akka.NET Actors" (13 Apr), "How AI Will Transform Open Source Business Models" (14 Jan). Only the Netclaw post is about an agent runtime. — [Petabridge blog](https://petabridge.com/blog/)
- Netclaw: "we use Akka.NET's actors as the agents themselves"; each agent is a supervised long-lived actor with its own mailbox, sub-agents are child actors; tools are shell commands, MCP servers, web search and Playwright browser automation; shell commands without a saved approval and irreversible MCP actions pause for user approval; reminders and webhooks trigger work; channels are Slack, Discord, Mattermost and a TUI; models via Ollama, Anthropic, OpenAI, Gemini. The post announces no reusable Akka.NET agent library. Repo: github.com/netclaw-dev/netclaw. — [Petabridge: Introducing Netclaw](https://petabridge.com/blog/introducing-netclaw/)
- Petabridge's earlier MCP post is about using MCP for LLM-assisted coding on large codebases, not about actor-based agents. — [Petabridge: MCP without the hype](https://petabridge.com/blog/mcp-without-the-hype/)
- A community discussion on the Akka.NET repository floats the idea of an Akka.NET-based LLM agent framework; it is not a product. — [akkadotnet/akka.net discussion #7086](https://github.com/akkadotnet/akka.net/discussions/7086)

### Inferences
- Petabridge is assembling the pieces an agent host needs (durable reminders, TTLs, long-running task guidance) and demonstrating them in an application, without yet packaging an "Akka.NET agents" module.

### Gaps
- The Netclaw post does not say whether the model loop uses MEAI, how conversation state is persisted (Akka.Persistence is not mentioned), or whether a tool call is a message to another actor. The Netclaw repository was not read.

---

## 9. Dapr

### Takeaway
Dapr Agents is a Python framework. The .NET route is Diagrid's `Diagrid.AI.Microsoft.AgentFramework` (MAF on Dapr Workflows) plus the Dapr .NET SDK's `DaprChatClient`, an `IChatClient` over the still-alpha Conversation API.

### Cited Findings
- "Dapr Agents is a Python framework for building LLM-powered autonomous agentic applications"; its `DurableAgent` is workflow-backed with each reasoning step and tool call persisted. The only .NET item under Agent Integrations is Microsoft Agent Framework via `dotnet add package Diagrid.AI.Microsoft.AgentFramework`, "community-built and maintained by Diagrid", described as "Every agent invocation run as a Dapr Workflow activity". — [Dapr docs: Developing AI](https://docs.dapr.io/developing-ai/_print/)
- `Diagrid.AI.Microsoft.AgentFramework` 1.2.1, updated 10/19/2026, 9.1K total downloads, repo github.com/diagridio/dotnet-ai; depends on `Dapr.Workflow` (>= 1.18.4), `Dapr.AI.Microsoft.Extensions`, `Microsoft.Agents.AI` (>= 1.9.0), `Microsoft.Extensions.AI` (>= 10.6.0). `RunAgentAndDeserializeAsync<T>` "Runs the agent invocation as a Dapr workflow." Approval: implement `IToolApprovalHandler`, registered before `AddDaprAgents()`; the handler "Runs inside a Dapr Workflow *activity*"; without a handler approval-required calls are denied. — [NuGet: Diagrid.AI.Microsoft.AgentFramework](https://www.nuget.org/packages/Diagrid.AI.Microsoft.AgentFramework/)
- `DaprChatClient` is "a Dapr-based implementation of the IChatClient interface", in the `Dapr.AI.Microsoft.Extensions` package; it returns requested calls as `FunctionCallContent`; it "does not support streaming responses in SDK 1.19.0" (`GetStreamingResponseAsync` throws `NotImplementedException`). — [Dapr docs: Microsoft AI extensions with Dapr's .NET Conversation SDK](https://docs.dapr.io/developing-applications/sdks/dotnet/dotnet-ai/dotnet-ai-extensions-howto/)
- The conversation building block "is still in an alpha state"; the Alpha2 HTTP API adds tool calling in OpenAI's function-calling format and Alpha1 is deprecated. — [Dapr docs: Conversation API reference](https://docs.dapr.io/reference/api/conversation_api/)
- Diagrid's quickstart for MAF durable workflows on Dapr was marked "Coming Soon". — [Diagrid docs](https://docs.diagrid.io/develop/dapragents/microsoft/microsoft-durable-workflow)

### Inferences
- In the Dapr/.NET model the durable unit is the agent invocation (a workflow activity), not the individual tool call; tool calls run inline inside that activity, so a retried activity repeats them. Conversation state sits in workflow history and a Dapr state store. A long human wait inside an activity is unusual for a workflow engine and worth checking before treating it as equivalent to an external-event wait.

### Gaps
- Whether individual tool calls can be Dapr activities in the Diagrid package, and its idempotency guidance, are not documented on the NuGet page. Whether `DaprChatClient` uses the Alpha2 endpoint was not confirmed.

---

## 10. MassTransit and NServiceBus

### Takeaway
Neither has shipped or announced an LLM agent feature. MassTransit v9 is now a commercial product from Massient, Inc. whose only AI item is "Coding Agent Skills" in its docs; Particular's 2026 blog has no AI or agent post, and its AI surface is documentation tooling (an MCP docs server and `llms.txt`).

### Cited Findings
- masstransit.io redirects to masstransit.massient.com. The site refers to the "commercial release of MassTransit v9", has "Configure the license key" and "Get a License" links, documents saga state machines, consumer sagas, routing slips, job consumers and the outbox, and its only AI-related item is a Reference navigation entry "Coding Agent Skills" marked "New". No mention of LLMs, MCP or Microsoft.Extensions.AI on the page. — [MassTransit (Massient)](https://masstransit.massient.com/)
- Reporting on the licence change: v9 commercial with a licence key required at runtime; v8 continues to receive patch releases. — [Milan Jovanović: MediatR and MassTransit going commercial](https://milanjovanovic.tech/blog/mediatr-and-masstransit-going-commercial-what-this-means-for-you); [DEV: MassTransit vs Wolverine vs raw RabbitMQ.Client after the license change](https://dev.to/softinbit/masstransit-vs-wolverine-vs-raw-rabbitmqclient-after-the-masstransit-license-change-1b29)
- Particular blog, all posts visible on 2026-12-12: "The Y Files - explain decisions, not just code" (20 Oct 2026), "Modern NServiceBus messaging on IBM MQ" (6 Oct), "Hosting the Particular Platform with Aspire" (18 Aug), "Running multiple NServiceBus endpoints in Azure Functions" (4 Aug), "Convention-based message handlers" (28 Jul), "Multiple endpoint hosting" (21 Jul), "Redesigning the NServiceBus pipeline yet again" (14 Jul), "Preparing NServiceBus for trimming and AOT" (7 Jul). None concerns LLMs, agents or MCP. — [Particular blog](https://particular.net/blog)
- Particular's docs expose an MCP server at `/mcp` serving documentation through `search_docs` and `read_doc` tools (read-only), and publish `llms.txt` indexes. — [Particular docs: ServiceControl](https://docs.particular.net/servicecontrol/); [docs.particular.net/nservicebus/llms.txt](https://docs.particular.net/nservicebus/llms.txt)
- An unofficial MCP server for ServiceControl lets AI agents query and act on failed messages, heartbeats, custom checks, sagas and monitoring. It is a community project, not Particular's. — [cjoergensen/particular-servicecontrol-mcp](https://github.com/cjoergensen/particular-servicecontrol-mcp)
- The "agents need messaging" positioning is being made by Microsoft's Azure messaging team rather than by the .NET bus vendors: a Tech Community post presents message brokers as the cornerstone of next-generation agentic AI backends. — [Microsoft Tech Community: Messaging on Azure blog](https://techcommunity.microsoft.com/blog/messagingonazureblog/-/4478088)

### Inferences
- As of December 2026 the two largest commercial .NET service-bus products treat AI as a developer-experience topic (skills and docs for coding agents), not as a runtime feature. "Handlers as LLM tools" and "conversation as saga" are unclaimed by both.

### Gaps
- Absence was checked on the MassTransit home/docs landing page, the Particular blog index, and three web searches; I did not read MassTransit's release notes, Particular's webinar list, or either vendor's conference talks. The Tech Community post was seen only as a search result.

---

## 11. Other .NET options: Temporal, Durable Task, Elsa, Brighter, Rebus, CAP, BotSharp, LlmTornado, Inngest, Aspire

### Takeaway
The durable-agent work in .NET is concentrated in workflow engines: Temporal (official plugin in Public Preview plus a community MEAI package), Microsoft's Durable Task extension, and a community Inngest SDK. Among message-bus libraries, Brighter's "agent friendly" roadmap is about coding agents, and I found nothing for Rebus or DotNetCore.CAP.

### Cited Findings

Temporal
- Official `Temporalio.Extensions.MicrosoftAgentFramework`, "Public Preview", requires `Temporalio` 1.20.0+ and `Microsoft.Agents.AI` 1.26.0 up to 2.0.0. The loop runs in the workflow through `TemporalAgent` (`RunAsync`, `RunAsync<T>`, `RunStreamingAsync`); each model call is the `MicrosoftAgentFramework.InvokeModel` activity. Plain tools from `AIFunctionFactory.Create` run inline in the workflow and must be deterministic; `ActivityAsTool.Create` wraps an `[Activity]` method as a tool with its own `ActivityOptions`; `AllowConcurrentInvocation = true` uses `Workflow.WhenAllAsync`; `MaximumIterationsPerRun` defaults to 40; MCP calls run as `MicrosoftAgentFramework.McpCallTool` activities. — [Temporal docs: Microsoft Agent Framework (.NET)](https://docs.temporal.io/develop/dotnet/integrations/microsoft-agent-framework)
- State and limits: the transcript is in a `TemporalAgentSession` state bag rebuilt from event history; `SerializeSessionAsync`/`DeserializeSessionAsync` carry it across Continue-As-New; a 2 MiB payload limit applies; a `ConversationId` on `ChatOptions` fails the run. Retries: model activity defaults to 5-minute start-to-close, Temporal's default retry policy has no attempt limit, HTTP 408/409/429/5xx are retried. The page gives no explicit idempotency guarantee for tool side effects and advises keeping plain tools free of side effects. — [Temporal docs: Microsoft Agent Framework (.NET)](https://docs.temporal.io/develop/dotnet/integrations/microsoft-agent-framework)
- Community `TemporalCommunity.Extensions.AI` 0.14.2 (8/29/2026, MIT), "A lightweight integration for Microsoft.Extensions.AI (MEAI)" with no MAF dependency: `IChatClient` middleware, `DurableChatSessionClient` for managed multi-turn sessions, per-tool activity dispatch with `AsDurable()` and `AddDurableTools`, approval gates with `RequireApproval()` and "retry-safe `ResolveApprovalAsync`"; requires MEAI 10.8.3+ and Temporal Service 1.31.0+. Turns arrive as Temporal Updates; "registered durable tool invocations run as separate activities". — [NuGet: TemporalCommunity.Extensions.AI](https://www.nuget.org/packages/TemporalCommunity.Extensions.AI); [temporal-community/temporal-dotnet-agents](https://github.com/temporal-community/temporal-dotnet-agents)
- The community repository shows 2 stars and 3 forks. — [temporal-community/temporal-dotnet-agents](https://github.com/temporal-community/temporal-dotnet-agents)

Azure Durable Task / Durable Functions
- "The extension internally implements entity-based agent loops, where each agent session is a durable entity that automatically manages conversation state and checkpointing." Hosting is Azure Functions (`Microsoft.Agents.AI.Hosting.AzureFunctions`) or bring-your-own compute (`Microsoft.Agents.AI.DurableTask`). Page updated 2026-11-24. — [Learn: Durable Task extension for MAF](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)
- Delivery guarantee, quoted: "Checkpointing doesn't make external tool side effects transactional or exactly-once. Make tool and activity operations idempotent, especially when they publish documents, charge accounts, or update another service. A failure after an external write but before a durable commit can cause the operation to run again." — [Learn: Durable Task extension for MAF](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)
- Long waits: positioned for "human-in-the-loop approvals or timed waits that can last hours, days, or weeks without consuming compute resources"; workflows pause at `RequestPort` nodes and the Functions host generates `POST /api/workflows/{name}/run`, `GET /api/workflows/{name}/status/{id}`, `POST /api/workflows/{name}/respond/{id}`. — [Learn: Durable Task extension for MAF](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)
- Limits: with the Durable Task Scheduler "the maximum entity state size is 1 MB"; streaming is via response callbacks (for example a Redis Stream) because entities are request/response; `ResultRetentionPeriod` defaults to 60 seconds; default TTL 14 days. A listed advanced pattern is "Long-running tools: Agents can start durable orchestrations from tool calls", and another is "Agent as MCP tool". — [Learn: Durable Task extension for MAF](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)
- A May 2026 .NET blog post describes `Microsoft.Agents.AI.DurableTask` adding durability to MAF workflows without changing the workflow definition. — [.NET Blog: Durable workflows in Microsoft Agent Framework](https://devblogs.microsoft.com/dotnet/durable-workflows-in-microsoft-agent-framework/)

Inngest (community)
- `Inngest.Extensions.AI` 1.4.0 (11/23/2026, Apache-2.0, 809 total downloads), part of inngest-dotnet, "a community Inngest SDK for .NET" not affiliated with Inngest Inc. It "Makes the model calls and tool calls of a Microsoft.Extensions.AI IChatClient into steps of a run, so a replay does not call the model or a tool again." Depends on `Microsoft.Extensions.AI` (>= 10.11.0). — [NuGet: Inngest.Extensions.AI](https://www.nuget.org/packages/Inngest.Extensions.AI/)

Elsa Workflows
- Elsa Agents is an optional extension that turns configured AI agents into workflow activities and adds an API and Studio module; a separate "Weaver" assistant helps people build workflows. — [Elsa docs: AI agents](https://docs.elsaworkflows.io/guides/ai-agents)
- `Elsa.Agents` is listed at 3.7.0, with provider packages such as `Elsa.Agents.AzureOpenAI` that depend on Semantic Kernel connectors; `Elsa.AI.Abstractions` is at 3.8.0-rc2. — [NuGet: Elsa.Agents](https://www.nuget.org/packages/elsa.agents); [NuGet: Elsa.AI.Abstractions](https://www.nuget.org/packages/Elsa.AI.Abstractions/)

Brighter
- Ian Cooper's 2026 roadmap (31 Dec 2025) lists "V10 Agent Friendly": "Our initial goal is really to make it easy to create transports and boxes for new middleware or db via an agent", through skill packages rather than an MCP server. This concerns coding agents working on Brighter, not an LLM agent runtime. — [BrighterCommand/Brighter discussion #3958](https://github.com/BrighterCommand/Brighter/discussions/3958)

BotSharp and LlmTornado
- BotSharp describes itself as an open-source AI agent application framework for integrating LLMs into existing business systems; `BotSharp.Core` is listed at 5.1.0. — [SciSharp/BotSharp](https://github.com/scisharp/botsharp); [NuGet: BotSharp.Core](https://www.nuget.org/packages/BotSharp.Core)
- LlmTornado 3.8.66 is a provider-agnostic .NET SDK with its own orchestration model (Orchestrator, Runner, Advancer), `LlmTornado.Mcp` and `LlmTornado.A2A`, and announced interoperability with Microsoft.Extensions.AI. — [NuGet: LlmTornado](https://www.nuget.org/packages/LlmTornado)

Aspire
- Aspire's AI features are tooling: a dashboard MCP server for querying resources, logs and traces, an agent-init CLI command for coding agents, and a GenAI visualizer that shows tool definitions and evaluations (13.1) and renders tool descriptions as Markdown (13.2). — [Aspire 13.1 what's new](https://aspire.dev/whats-new/aspire-13-1/); [Aspire blog: 13.2](https://devblogs.microsoft.com/aspire/aspire-13-2-announcement/)

### Inferences
- Per-framework comparison (my synthesis of the findings above and in sections 7 to 9):

| Framework (status Dec 2026) | How a tool call executes | Conversation state | Long human wait | Guarantee for tool side effects |
| --- | --- | --- | --- | --- |
| MEAI `FunctionInvokingChatClient` alone (11.1.0) | Inline `AIFunction.InvokeAsync` in-process | Caller's message list | Only via approval content or declaration-only tools; caller persists | None; in-memory loop |
| Temporal official plugin (Public Preview) | Inline in workflow (deterministic) or `ActivityAsTool.Create` activity | Workflow event history; 2 MiB payload limit | Yes, `Workflow.WaitConditionAsync` + Update | Activity at-least-once with retries; no stated idempotency guarantee |
| TemporalCommunity.Extensions.AI (0.14.2) | Separate activity per registered durable tool | Temporal history | Yes, workflow-owned approval gates | Activity at-least-once |
| Durable Task extension for MAF (preview packages) | Inside the entity-based agent loop; long tools may start orchestrations | Durable entity state; 1 MB limit on the scheduler | Yes, hours to weeks | Explicitly not exactly-once; "make tool and activity operations idempotent" |
| Diagrid on Dapr Workflows (1.2.1) | Agent invocation as a workflow step; approval handler in an activity | Workflow history plus state store | Via `IToolApprovalHandler` | Not documented on the package page |
| Orleans / FabrCore (2.2.4, community) | Inline in the grain | Grain state (in memory by default, SQL optional) | Grain deactivates while idle | Not documented |
| Netclaw on Akka.NET (application) | Not documented | Not documented | Approval gates for shell and irreversible MCP actions | Not documented |
| Inngest.Extensions.AI (1.4.0, community) | Each model and tool call recorded as a step | Inngest run state | Not documented for this package | Step memoization on replay |
| Elsa Agents (3.7.0) | Agent runs as one workflow activity | Workflow instance | Through the surrounding workflow | Not documented |

- Every durable option above rests on a replay or checkpoint engine with at-least-once activities and asks the developer for idempotent tools. None pairs tool dispatch with a transactional outbox or an inbox with message-level deduplication, which is the guarantee a message bus with durable inbox/outbox can state more precisely: the tool message is sent atomically with the saga state change and handled with deduplication by message id.
- Workflow engines impose payload ceilings on conversation state (2 MiB for Temporal payloads, 1 MB for Durable Task Scheduler entities). A saga stored in a document or relational store has no such built-in ceiling, but history compaction (`IChatReducer`) is still needed for model context.

### Gaps
- No source was found, positive or negative, for Rebus or DotNetCore.CAP agent support; one combined search returned nothing relevant and their repositories were not read.
- RavenDB documents a database-hosted "AI agents" feature with a .NET API (docs.ravendb.net/ai-integration/ai-agents); it surfaced in a search and was not read.
- BotSharp's and LlmTornado's tool execution and state models were not read; neither appears to offer durable execution, but that is unverified. BotSharp's 5.1.0 release date was not shown.
- The Durable Task extension's .NET package versions and preview status were not on the page read; a search snippet gave `Microsoft.Agents.AI.DurableTask` 1.16.0 preview, unverified.

---

## 12. Is anyone in .NET already shipping "message handlers as LLM tools" or "conversation as saga"?

### Takeaway
I found no .NET message bus (NServiceBus, MassTransit, Rebus, Brighter, DotNetCore.CAP) shipping either idea as of 12 December 2026. The nearest equivalents are in workflow and actor runtimes: Temporal's activity-as-tool, the Durable Task extension's session-as-durable-entity, and grain- or actor-per-agent designs.

### Cited Findings
- Activity as tool: `ActivityAsTool.Create` wraps a Temporal `[Activity]` method as an `AIFunction`-style tool with its own retry and timeout options. — [Temporal docs: Microsoft Agent Framework (.NET)](https://docs.temporal.io/develop/dotnet/integrations/microsoft-agent-framework)
- Per-tool durable dispatch on plain MEAI: `AsDurable()` and `AddDurableTools` in the community Temporal package. — [NuGet: TemporalCommunity.Extensions.AI](https://www.nuget.org/packages/TemporalCommunity.Extensions.AI)
- Conversation as a durable stateful object: "each agent session is a durable entity that automatically manages conversation state and checkpointing." — [Learn: Durable Task extension for MAF](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)
- Conversation as a long-lived workflow: in the community Temporal agents package, "Each `AIAgent` session maps to a long-lived Temporal workflow". — [temporal-community/temporal-dotnet-agents](https://github.com/temporal-community/temporal-dotnet-agents)
- Agent as actor or grain: Netclaw ("we use Akka.NET's actors as the agents themselves") and FabrCore (agents as distributed Orleans actors). — [Petabridge: Introducing Netclaw](https://petabridge.com/blog/introducing-netclaw/); [NuGet: FabrCore.Client.Orleans](https://www.nuget.org/packages/FabrCore.Client.Orleans)
- Message-passing agents in .NET existed in AutoGen Core, now archived. — [microsoft/autogen](https://github.com/microsoft/autogen)
- Model and tool calls as memoized steps: `Inngest.Extensions.AI`. — [NuGet: Inngest.Extensions.AI](https://www.nuget.org/packages/Inngest.Extensions.AI/)
- The bus vendors' AI items are for coding agents and documentation: MassTransit "Coding Agent Skills", Particular's docs MCP server, Brighter's "V10 Agent Friendly" roadmap. — [MassTransit (Massient)](https://masstransit.massient.com/); [Particular docs](https://docs.particular.net/servicecontrol/); [Brighter discussion #3958](https://github.com/BrighterCommand/Brighter/discussions/3958)
- A general search for .NET durable agents combining outbox, saga or message bus with MEAI tool calls returned only the Temporal and Durable Task options. — [temporal-community/temporal-dotnet-agents](https://github.com/temporal-community/temporal-dotnet-agents); [Azure-Samples/Durable-Task-Scheduler MAF sample](https://github.com/Azure-Samples/Durable-Task-Scheduler/blob/main/samples/durable-extension-for-agent-framework/README.md)

### Inferences
- The position "tool call = durable message with inbox/outbox guarantees, conversation = saga" is open in .NET. The competition a reader should expect to be compared against is Temporal's plugin and Microsoft's Durable Task extension, both of which are tied to MAF's agent abstraction rather than to bare MEAI. The only bare-MEAI durable options are two small community packages (Temporal community, 2 GitHub stars; Inngest community, 809 downloads).
- All three serious durable implementations drive the model loop themselves rather than through FICC. That is the strongest external signal on the reader's design: FICC is fine as the loop for short tools inside one handler, and the saga should be able to act as the loop when a tool or approval outlives the handler.
- The pieces specific to a bus that nobody else offers together: transactional send of the tool message with the saga update, scheduled messages for timeouts and polling of `ResponseContinuationToken`, a SignalR or HTTP surface for streaming and for delivering `ToolApprovalResponseContent`, and an MCP server built from the same handler-backed `AIFunction`s.

### Gaps
- Absence is based on vendor landing pages, the Particular blog index, package searches and five web searches on 2026-12-12. Conference sessions (.NET Conf 2026, Ignite 2026) and smaller GitHub projects were not surveyed, so a small or unpublished project doing this could exist.
- Practitioner blog posts were largely not read; one Towards AI article on Temporal with typed tool outcomes and duplicate model calls surfaced but was not opened.
