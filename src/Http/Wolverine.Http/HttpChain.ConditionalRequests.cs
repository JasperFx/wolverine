using Wolverine.Configuration;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http.CodeGen;
using Wolverine.Persistence;

namespace Wolverine.Http;

public partial class HttpChain
{
    /// <summary>
    ///     GH-6273. The resolved conditional request rules for this endpoint, or null when it does not take part
    /// </summary>
    internal ConditionalRequestRules? ConditionalRequests { get; private set; }

    private bool _conditionalRequestsApplied;

    /// <summary>
    ///     GH-6273. Read <see cref="ConditionalRequestAttribute" /> off the method, then the class, then
    ///     <see cref="WolverineHttpOptions.ConditionalRequestsOnAllEndpoints" />, find the version members, and register
    ///     the OpenAPI metadata. Runs at bootstrapping time, before the endpoint metadata is built.
    /// </summary>
    internal void ResolveConditionalRequests(WolverineHttpOptions options)
    {
        var attribute = Method.Method.GetCustomAttribute<ConditionalRequestAttribute>() ??
                        Method.HandlerType.GetCustomAttribute<ConditionalRequestAttribute>();

        if (attribute == null && !options.ConditionalRequestsOnAllEndpoints) return;

        var explicitlyAsked = attribute != null;
        var memberName = attribute?.VersionMember;
        var isRead = IsReadOnlyEndpoint();

        // GH-6581: a store's streaming result (StreamOne<T>, StreamAggregate<T>, ... from Marten.AspNetCore,
        // Polecat.AspNetCore or Fisher.AspNetCore) writes its own ETag and answers If-None-Match with its own 304, and
        // advertises that 304 itself. Wolverine has no version to read off it, and nothing to add.
        if (isRead && HasResourceType() && ConditionalRequestRules.AnswersConditionalRequestsItself(ResourceType!)) return;

        MemberInfo? resourceMember = null;
        if (HasResourceType() && !ResourceType!.CanBeCastTo<IResult>())
        {
            ConditionalRequestRules.TryFindVersionMember(ResourceType!, memberName, out resourceMember);
        }

        (Type Type, MemberInfo Member)? entity = null;
        if (!isRead)
        {
            foreach (var parameter in Method.Method.GetParameters())
            {
                if (!parameter.GetCustomAttributes().OfType<IDataRequirement>().Any()) continue;
                if (!ConditionalRequestRules.TryFindVersionMember(parameter.ParameterType, memberName, out var member)) continue;

                entity = (parameter.ParameterType, member);
                break;
            }
        }

        if (isRead && resourceMember == null)
        {
            if (explicitlyAsked)
            {
                throw new InvalidHttpEndpointException(
                    $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} is marked [ConditionalRequest], " +
                    $"but its response type {(HasResourceType() ? ResourceType!.FullNameInCode() : "(none)")} has no version member" +
                    (memberName == null
                        ? " -- a property marked [Version], or named Version or Revision. Name the member with [ConditionalRequest(VersionMember = \"...\")]."
                        : $" named '{memberName}'."));
            }

            return;
        }

        if (!isRead && entity == null && resourceMember == null)
        {
            if (explicitlyAsked)
            {
                throw new InvalidHttpEndpointException(
                    $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} is marked [ConditionalRequest], " +
                    "but neither loads an entity or aggregate with a version member ([Entity], [ReadAggregate], [WriteAggregate], ...) " +
                    "nor returns a resource with one.");
            }

            return;
        }

        ConditionalRequests = new ConditionalRequestRules(isRead, resourceMember, entity?.Type, entity?.Member,
            attribute?.RequireIfMatch ?? false);

        if (isRead)
        {
            Metadata.Produces(StatusCodes.Status304NotModified);
        }
        else if (entity != null)
        {
            Metadata.Produces<ProblemDetails>(StatusCodes.Status412PreconditionFailed, "application/problem+json");
            if (ConditionalRequests.RequireIfMatch)
            {
                Metadata.Produces<ProblemDetails>(StatusCodes.Status428PreconditionRequired, "application/problem+json");
            }
        }
    }

    /// <summary>
    ///     GH-6273. Woven in at code generation time, ahead of the response writers
    /// </summary>
    private void applyConditionalRequests()
    {
        if (ConditionalRequests is not { } rules || _conditionalRequestsApplied) return;
        _conditionalRequestsApplied = true;

        if (rules.EntityType != null)
        {
            // Right after the load, so the precondition is checked before any Validate or Before method sees -- and
            // perhaps changes, as a PATCH does -- the loaded entity
            var check = new CheckIfMatchFrame(rules.EntityType, rules.EntityMember!, rules.RequireIfMatch);
            var load = Middleware.FindLastIndex(x => x.Creates.Any(v => v.VariableType == rules.EntityType));
            var firstUse = Middleware.FindIndex(x =>
                x is MethodCall call && call.Arguments.Any(a => a?.VariableType == rules.EntityType));

            if (load >= 0 && (firstUse < 0 || load < firstUse))
            {
                Middleware.Insert(load + 1, check);
            }
            else if (firstUse >= 0)
            {
                Middleware.Insert(firstUse, check);
            }
            else
            {
                Middleware.Add(check);
            }
        }

        if (rules.ResourceMember != null && HasResourceType())
        {
            var resource = ResourceVariable ?? Method.Creates.First();
            Postprocessors.Add(new WriteETagFrame(resource, rules.ResourceMember, rules.IsRead));
        }
    }
}

/// <summary>
///     GH-6273. What <see cref="ConditionalRequestAttribute" /> resolved to for one endpoint
/// </summary>
internal sealed record ConditionalRequestRules(
    bool IsRead,
    MemberInfo? ResourceMember,
    Type? EntityType,
    MemberInfo? EntityMember,
    bool RequireIfMatch)
{
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Resource and entity types are rooted by endpoint discovery; this is the dynamic codegen path. AOT consumers pre-generate via TypeLoadMode.Static.")]
    internal static bool TryFindVersionMember(Type type, string? memberName, [NotNullWhen(true)] out MemberInfo? member)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

        if (memberName != null)
        {
            member = (MemberInfo?)type.GetProperty(memberName, flags) ?? type.GetField(memberName, flags);
            return member != null;
        }

        var properties = type.GetProperties(flags).Where(x => x.CanRead && x.GetIndexParameters().Length == 0).ToArray();

        member = properties.FirstOrDefault(x => x.GetCustomAttributes(true).Any(a => a.GetType().Name == "VersionAttribute"))
                 ?? properties.FirstOrDefault(x => x.Name == "Version")
                 ?? properties.FirstOrDefault(x => x.Name == "Revision");

        return member != null;
    }

    /// <summary>
    ///     GH-6581. Is this response type an <see cref="IResult" /> that handles conditional requests on its own? Read off
    ///     the public <c>bool EmitETag</c> property every store's streaming result carries (Marten.AspNetCore,
    ///     Polecat.AspNetCore and Fisher.AspNetCore spell it the same way), found by name like the version members above.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Resource types are rooted by endpoint discovery; this is the dynamic codegen path. AOT consumers pre-generate via TypeLoadMode.Static.")]
    internal static bool AnswersConditionalRequestsItself(Type resourceType)
    {
        return resourceType.CanBeCastTo<IResult>() &&
               resourceType.GetProperty("EmitETag", BindingFlags.Public | BindingFlags.Instance)?.PropertyType == typeof(bool);
    }

    internal static string FSharpAccess(Variable variable, MemberInfo member)
    {
        var nullable = !variable.VariableType.IsValueType || variable.VariableType.IsNullable();
        return nullable
            ? $"(if isNull (box {variable.FSharpUsage}) then null else box {variable.FSharpUsage}.{member.Name})"
            : $"(box {variable.FSharpUsage}.{member.Name})";
    }

    internal static string Access(Variable variable, MemberInfo member)
    {
        // A reference type (or a nullable) may be null; the helpers treat a null version as no ETag
        var nullable = !variable.VariableType.IsValueType || variable.VariableType.IsNullable();
        return nullable ? $"{variable.Usage}?.{member.Name}" : $"{variable.Usage}.{member.Name}";
    }
}

internal class WriteETagFrame : SyncFrame
{
    private readonly Variable _resource;
    private readonly MemberInfo _member;
    private readonly bool _isRead;

    public WriteETagFrame(Variable resource, MemberInfo member, bool isRead)
    {
        _resource = resource;
        _member = member;
        _isRead = isRead;
        uses.Add(resource);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6273: the ETag from the resource's version" + (_isRead ? ", and a 304 for a matching If-None-Match" : ""));
        var call =
            $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.WriteETag)}(httpContext, {ConditionalRequestRules.Access(_resource, _member)}, {(_isRead ? "true" : "false")})";

        if (_isRead)
        {
            writer.Write($"BLOCK:if ({call})");
            writer.Write(method.ToExitStatement());
            writer.FinishBlock();
        }
        else
        {
            writer.Write($"{call};");
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6273: the ETag from the resource's version" + (_isRead ? ", and a 304 for a matching If-None-Match" : ""));
        var call =
            $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.WriteETag)}(httpContext, {ConditionalRequestRules.FSharpAccess(_resource, _member)}, {(_isRead ? "true" : "false")})";

        if (_isRead)
        {
            FSharpEmitHelpers.WriteAbortGuard(writer, method, call, Next);
            return;
        }

        writer.Write($"{call} |> ignore");
        Next?.GenerateFSharpCode(method, writer);
    }
}

internal class CheckIfMatchFrame : AsyncFrame
{
    private readonly Type _entityType;
    private readonly MemberInfo _member;
    private readonly bool _required;
    private Variable? _entity;

    public CheckIfMatchFrame(Type entityType, MemberInfo member, bool required)
    {
        _entityType = entityType;
        _member = member;
        _required = required;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _entity = chain.FindVariable(_entityType);
        yield return _entity;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6273: compare If-Match with the loaded version, 412 on a mismatch");
        writer.Write(
            $"BLOCK:if (!(await {typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.CheckIfMatchAsync)}(httpContext, {ConditionalRequestRules.Access(_entity!, _member)}, {(_required ? "true" : "false")}).ConfigureAwait(false)))");
        writer.Write(method.ToExitStatement());
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6273: compare If-Match with the loaded version, 412 on a mismatch");
        var passed = $"{_entity!.FSharpUsage}_ifMatch";
        writer.Write(
            $"let! {passed} = {typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.CheckIfMatchAsync)}(httpContext, {ConditionalRequestRules.FSharpAccess(_entity!, _member)}, {(_required ? "true" : "false")})");
        FSharpEmitHelpers.WriteAbortGuard(writer, method, $"not {passed}", Next);
    }
}
