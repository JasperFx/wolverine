using Shouldly;
using Xunit;

namespace Wolverine.Http.FSharpTests;

/// <summary>
///     Unit-level checks on the F# code emitted by specific Wolverine.Http frames,
///     complementing the compile gate that proves the full output builds. Each test calls
///     <see cref="HttpFSharpCodegenSample.GenerateCode" /> (cached via a static lazy) and
///     asserts on the presence or absence of specific F# patterns.
/// </summary>
public class HttpFSharpFrameTests
{
    private static readonly Lazy<string> _code =
        new(HttpFSharpCodegenSample.GenerateCode, LazyThreadSafetyMode.ExecutionAndPublication);

    private string Code => _code.Value;

    [Fact]
    public void read_json_body_emits_struct_tuple_destructuring()
    {
        // ReadJsonAsync<T> returns ValueTask<(T?, HandlerContinuation)> — a VALUE (struct) tuple.
        // F# requires `let! struct (a, b) = expr` for struct tuple destructuring; the reference
        // tuple form `let! (a, b) = expr` causes FS0001 at compile time.
        Code.ShouldContain("let! struct (");
        Code.ShouldNotContain("let! (command, jsonContinue)");
    }

    [Fact]
    public void multipart_reader_qualifies_its_static_helper_by_type()
    {
        // GH-4680. ReadMultipartAsync is STATIC, so — unlike the instance ReadJsonAsync, which the F#
        // emitter qualifies with the member's `this` self identifier (jasperfx#393) — it has to be
        // qualified by type. The C# emit can call it bare only because the generated handler derives
        // from HttpHandler; F# resolves no such thing, and a bare call is an FS0039.
        Code.ShouldContain("Wolverine.Http.HttpHandler.ReadMultipartAsync(httpContext)");
        Code.ShouldNotContain("this.ReadMultipartAsync");

        // Same struct-tuple rule as ReadJsonAsync: ValueTask<(MultipartReader?, HandlerContinuation)>.
        Code.ShouldContain("let! struct (reader, multipartContinue)");
    }

    [Fact]
    public void user_name_is_relayed_where_the_message_context_is_created()
    {
        // GH-4741: the relay is the first line after the context (and its tenant id) is created.
        const string creation = "let messageContext = Wolverine.Runtime.MessageContext(_wolverineRuntime)";
        const string tenant = "messageContext.TenantId <- tenantId";
        const string relay = "Wolverine.Http.Runtime.UserNameMiddleware.Apply(httpContext, messageContext)";

        Code.ShouldContain(creation);

        var following = Code[(Code.IndexOf(creation, StringComparison.Ordinal) + creation.Length)..]
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(x => x == tenant)
            .First();

        following.ShouldBe(relay);
    }

    [Fact]
    public void the_endpoint_registry_leaves_the_native_aot_rooting_block_out_of_fsharp()
    {
        // GH-5644. The sample assembles the registry as `codegen write --language fsharp` does, rooting block
        // switched on. The block is C# only: the F# compiler ignores [ModuleInitializer], and the block's
        // fully qualified sibling names do not resolve from inside their own namespace in F# (FS0039).
        Code.ShouldContain("type GeneratedHttpEndpointRegistry()");
        Code.ShouldNotContain("HttpAotRoots");
        Code.ShouldNotContain("ModuleInitializer");
    }

    [Fact]
    public void the_endpoint_registry_is_assembled_with_its_rooting_block_switched_on()
    {
        // GH-5644. Without this, the test above could pass only because the block was never asked for. The same
        // endpoints and registry rendered as C# carry it, sibling registry and generated endpoints included.
        var csharp = HttpFSharpCodegenSample.GenerateCSharpCode();

        csharp.ShouldContain("class HttpAotRoots");
        csharp.ShouldContain("typeof(global::Internal.Generated.WolverineHandlers.GeneratedHttpEndpointRegistry)");
        csharp.ShouldContain("typeof(global::Internal.Generated.WolverineHandlers.GET_fsharp_hello)");
    }

    [Fact]
    public void write_endpoint_types_uses_runtime_type_resolution()
    {
        // typeof<> in F# cannot resolve F# module types (only class/record/DU types).
        // WriteEndpointTypesFrame.GenerateFSharpCode() uses Type.GetType(assemblyQualifiedName)
        // so F# module types defined in application assemblies resolve correctly.
        Code.ShouldContain("Array.choose (fun n -> System.Type.GetType(n)");
    }

    [Fact]
    public void query_string_binding_emits_explicit_type_annotation()
    {
        // Without a type annotation, F# type inference can pick an unintended record type when
        // field names are ambiguous across opened namespaces (e.g. Platform.Core.SqlBroadcast vs
        // an endpoint-local InboxQueryRequest both having Skip/Take fields). QueryStringBindingFrame
        // now emits `let var : FullType = { ... }` to pin the inferred type unambiguously.
        Code.ShouldContain("let thingFilter : Wolverine.Http.FSharpContracts.ThingFilter =");
    }

    [Fact]
    public void deduplicated_with_response_emits_all_six_frames()
    {
        // GH-4742. The compile gate proves this builds; these are the four shapes a plausible-looking
        // but wrong emission would get away with, because F# would still compile every one of them.

        // 1. The integer-to-enum conversion: F# has no `(T)n` cast.
        Code.ShouldContain("enum<Wolverine.Http.DeduplicationScope>(7)");

        // 2. The claim window's ticks are an Int64. An unsuffixed F# literal is Int32, and 600000000
        //    happens to fit one -- a window over ~3.5 minutes would not, so the suffix is load-bearing
        //    even though its absence compiles here.
        Code.ShouldContain("System.TimeSpan.FromTicks(600000000L)");

        // 3. AnswerDeduplicatedRepeatAsync and CompleteDeduplicatedRequest<T> are inherited INSTANCE
        //    methods, so they need the generated member's `this` self identifier (jasperfx#393), and the
        //    lost-claim short-circuit is an if/else because F# has no early `return`.
        Code.ShouldContain("if not (isNull deduplicatedResponseClaim) then");
        Code.ShouldContain("do! this.AnswerDeduplicatedRepeatAsync(httpContext, deduplicatedResponseClaim");
        Code.ShouldContain(
            "this.CompleteDeduplicatedRequest<Wolverine.Http.FSharpContracts.ThingCreated>(httpContext");

        // 4. The release of an unanswered claim is a C# `finally`, which F# cannot express here: `do!` is
        //    illegal in a computation expression's finally. It is split into the end of the `try` and a
        //    rethrowing `with`, so the guard appears TWICE per endpoint and `finally` never does.
        Code.Split("do! _deduplicatedResponses.ReleaseUnansweredAsync").Length.ShouldBe(5);
        Code.ShouldNotContain("finally");
        Code.ShouldContain("System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()");
    }

    [Fact]
    public void deduplicated_with_response_passes_store_body_only_when_it_is_off()
    {
        Code.ShouldContain("(httpContext, scopedDeduplicationId, thingCreated_response, 404), null)");
        Code.ShouldContain("(httpContext, scopedDeduplicationId, thingCreated_response, 404, false), null)");
    }

    private static readonly Lazy<string> _readYourWrites =
        new(HttpFSharpCodegenSample.GenerateReadYourWritesCode, LazyThreadSafetyMode.ExecutionAndPublication);

    [Fact]
    public void wait_for_projection_reads_the_request_token_before_the_endpoint()
    {
        // GH-5401
        var code = _readYourWrites.Value;
        const string wait =
            "do! Wolverine.Http.ConsistencyTokenHeaders.WaitForRequestTokenAsync(httpContext, _documentStore, [| typeof<Wolverine.Http.FSharpContracts.PointsView> |], 5000, messageContext, httpContext.RequestAborted)";

        code.ShouldContain(wait);
        code.IndexOf(wait, StringComparison.Ordinal)
            .ShouldBeLessThan(code.IndexOf("ReadYourWritesEndpoints.Post(", StringComparison.Ordinal));

        // The read's own timeout
        code.ShouldContain("[| typeof<Wolverine.Http.FSharpContracts.PointsView> |], 2000, messageContext");
    }

    [Fact]
    public void wait_for_projection_waits_after_the_commit_and_writes_the_headers()
    {
        // GH-5401
        var code = _readYourWrites.Value;
        const string wait =
            "let! projectionWait = Wolverine.Persistence.EventSourcing.ReadYourWrites.WaitForAppendedEventsAsync(_documentStore, documentSession, ";
        const string headers = "Wolverine.Http.ConsistencyTokenHeaders.Write(httpContext, projectionWait)";

        var commit = code.IndexOf("do! documentSession.SaveChangesAsync(", StringComparison.Ordinal);
        commit.ShouldBeGreaterThan(0);
        code.IndexOf(wait, StringComparison.Ordinal).ShouldBeGreaterThan(commit);
        code.IndexOf(headers, StringComparison.Ordinal).ShouldBeGreaterThan(code.IndexOf(wait, StringComparison.Ordinal));
    }

    [Fact]
    public void a_required_load_answers_404_in_fsharp_before_the_endpoint_runs()
    {
        // GH-6438: [Entity] and [ReadAggregate], each with an empty 404 and the endpoint in the else branch
        var code = _readYourWrites.Value;

        foreach (var endpoint in new[] { "RequiredEntityEndpoints.Show(view)", "RequiredEntityEndpoints.Total(view)" })
        {
            var call = code.IndexOf(endpoint, StringComparison.Ordinal);
            call.ShouldBeGreaterThan(0);

            var guard = code.LastIndexOf("if isNull (box view) then", call, StringComparison.Ordinal);
            guard.ShouldBeGreaterThan(0);
            code[guard..call].ShouldContain("httpContext.Response.StatusCode <- 404");
            code[guard..call].ShouldContain("else");
        }
    }

    [Fact]
    public void a_required_load_writes_problem_details_in_fsharp_under_problem_details_if_missing()
    {
        // GH-6438
        _readYourWrites.Value.ShouldContain(
            "do! this.WriteMissingResourceProblem(httpContext, 404, \"Unknown PointsView with identity {Id}\", ");
        _readYourWrites.Value.ShouldContain("typeof<Wolverine.Http.FSharpContracts.PointsView>)");
    }

    [Fact]
    public void a_query_session_from_the_document_session_is_an_fsharp_upcast()
    {
        // GH-5401: the read endpoint's IQuerySession is the chain's document session, which C# casts
        _readYourWrites.Value.ShouldContain(
            "ReadYourWritesEndpoints.Get(id, (documentSession :> Marten.IQuerySession))");
        _readYourWrites.Value.ShouldNotContain("((Marten.IQuerySession)");
    }

    [Fact]
    public void a_closed_generic_tryparse_type_is_named_in_fsharp_syntax()
    {
        // Type.FullName would carry the arity and the assembly-qualified type argument (Labeled`1[[...]])
        Code.ShouldContain(
            "Wolverine.Http.FSharpContracts.Labeled<Wolverine.Http.FSharpContracts.ThingColor>.TryParse(");
        Code.ShouldContain("Wolverine.Http.FSharpContracts.Labeled<int>.TryParse(");
        Code.ShouldNotContain("Labeled`1");
    }

    // GH-6753. F# has no early return: a `return ()` inside task { } does not leave it, and everything after it --
    // the endpoint itself included -- still runs. Every frame that stops a request has to put the rest of the chain
    // in an else branch instead.
    [Fact]
    public void no_frame_stops_a_request_with_a_return_inside_the_task()
    {
        Code.ShouldNotContain("return ()");
        HttpFSharpCodegenSample.GenerateReadYourWritesCode().ShouldNotContain("return ()");
    }

    [Fact]
    public void an_iresult_from_before_runs_the_endpoint_only_in_the_else_branch()
    {
        var gated = chainCode("IResultMiddlewareEndpoints");
        gated.ShouldMatch(@"do! result\d*\.ExecuteAsync\(httpContext\)");
        gated.IndexOf("else", StringComparison.Ordinal)
            .ShouldBeLessThan(gated.IndexOf("IResultMiddlewareEndpoints.Post(", StringComparison.Ordinal));
    }

    [Fact]
    public void problem_details_from_validate_writes_the_problems_and_stops()
    {
        var problems = chainCode("ProblemDetailsEndpoints");
        problems.ShouldMatch(@"not \(obj\.ReferenceEquals\(problemDetails\d*, Wolverine\.Http\.WolverineContinue\.NoProblems\)\)");
        problems.ShouldMatch(@"do! Wolverine\.Http\.HttpHandler\.WriteProblems\(problemDetails\d*, httpContext, 400\)");
        problems.IndexOf("else", StringComparison.Ordinal)
            .ShouldBeLessThan(problems.IndexOf("ProblemDetailsEndpoints.Post(", StringComparison.Ordinal));
    }

    [Fact]
    public void simple_validation_messages_write_problems_and_stop()
    {
        var validated = chainCode("SimpleValidationEndpoints");
        validated.ShouldContain("Wolverine.Http.CodeGen.SimpleValidationHttpFrameHelpers.HasErrors(");
        validated.ShouldContain("do! Wolverine.Http.HttpHandler.WriteProblems(problemDetails0, httpContext)");
    }

    [Fact]
    public void a_requirement_result_writes_problems_and_stops()
    {
        var required = chainCode("RequirementResultEndpoints");
        required.ShouldContain(".Branch = Wolverine.HandlerContinuation.Stop then");
        required.ShouldContain("do! Wolverine.Http.HttpHandler.WriteProblems(problemDetails0, httpContext)");
    }

    [Fact]
    public void an_int_return_is_the_status_code()
    {
        chainCode("StatusCodeEndpoints").ShouldContain("httpContext.Response.StatusCode <- ");
    }

    [Fact]
    public void problem_details_from_validate_on_a_message_handler_logs_and_stops()
    {
        var code = HttpFSharpCodegenSample.GenerateMessageHandlerCode();
        code.ShouldContain("Wolverine.Http.CodeGen.ProblemDetailsContinuationPolicy.WriteProblems(");
        code.ShouldNotContain("return ()");
        code.IndexOf("else", StringComparison.Ordinal)
            .ShouldBeLessThan(code.IndexOf("CheckedMessageHandler.Handle(", StringComparison.Ordinal));
    }

    // GH-6861. Under WolverineHttpOptions.ParseDateOnlyAsIsoOnly every DateOnly -- route, query string, header, form,
    // collection element, [FromQuery] member and wrapped value -- parses exactly as yyyy-MM-dd
    [Fact]
    public void date_only_values_read_as_iso_only_parse_exactly()
    {
        Code.ShouldContain(
            "System.DateOnly.TryParseExact(day_rawValue, \"yyyy-MM-dd\", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None)");
        Code.ShouldContain(
            "Wolverine.Http.HttpHandler.TryParseIsoDateOnlySingleValue<Wolverine.Http.FSharpContracts.ThingDay>(");

        // The only DateOnly endpoints in the sample are the ISO ones
        Code.ShouldNotContain("System.DateOnly.TryParse(");
    }

    // The generated type for one endpoint class, up to the next generated type
    private string chainCode(string endpointType)
    {
        var start = Code.IndexOf($"FSharpContracts.{endpointType}.", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, $"No generated code calls {endpointType}");
        var typeStart = Code.LastIndexOf("\ntype ", start, StringComparison.Ordinal);
        var typeEnd = Code.IndexOf("\ntype ", start, StringComparison.Ordinal);
        return typeEnd < 0 ? Code[typeStart..] : Code[typeStart..typeEnd];
    }
}
