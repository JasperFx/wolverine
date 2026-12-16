using System.Diagnostics;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Runtime;

namespace Wolverine.Attributes;

/// <summary>
/// Base class for any attributes on parameters to Wolverine message handler or HTTP endpoint
/// methods that modifies the codegen for that handler
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = true, AllowMultiple = false)]
public abstract class WolverineParameterAttribute : Attribute
{
    protected WolverineParameterAttribute()
    {
    }

    protected WolverineParameterAttribute(string argumentName)
    {
        ArgumentName = argumentName;
    }

    public string ArgumentName { get; set; } = null!;

    /// <summary>
    /// Where should the identity value for resolving this parameter come from?
    /// Default is a named member on the message type or HTTP request type (if one exists)
    /// </summary>
    public ValueSource ValueSource { get; set; } = ValueSource.InputMember;

    /// <summary>
    /// Resolve the value from an HTTP request header or an Envelope header in message handlers.
    /// Sets ValueSource to Header and ArgumentName to the specified header name.
    /// </summary>
    public string? FromHeader
    {
        get => ValueSource == ValueSource.Header ? ArgumentName : null;
        set
        {
            ValueSource = ValueSource.Header;
            ArgumentName = value!;
        }
    }

    /// <summary>
    /// Resolve the value from an HTTP route argument.
    /// Sets ValueSource to RouteValue and ArgumentName to the specified route parameter name.
    /// </summary>
    public string? FromRoute
    {
        get => ValueSource == ValueSource.RouteValue ? ArgumentName : null;
        set
        {
            ValueSource = ValueSource.RouteValue;
            ArgumentName = value!;
        }
    }

    /// <summary>
    /// Resolve the value from a claim on the ClaimsPrincipal. Only supported in HTTP endpoints.
    /// Sets ValueSource to Claim and ArgumentName to the specified claim type.
    /// </summary>
    public string? FromClaim
    {
        get => ValueSource == ValueSource.Claim ? ArgumentName : null;
        set
        {
            ValueSource = ValueSource.Claim;
            ArgumentName = value!;
        }
    }

    /// <summary>
    /// Resolve the value from the return value of a named static method on the handler or endpoint class.
    /// Sets ValueSource to Method and ArgumentName to the specified method name.
    /// </summary>
    public string? FromMethod
    {
        get => ValueSource == ValueSource.Method ? ArgumentName : null;
        set
        {
            ValueSource = ValueSource.Method;
            ArgumentName = value!;
        }
    }

    /// <summary>
    ///     Called by Wolverine during bootstrapping to modify the code generation
    /// for an HTTP endpoint with the decorated parameter
    /// </summary>
    /// <param name="chain"></param>
    /// <param name="parameter"></param>
    /// <param name="container"></param>
    /// <param name="rules"></param>
    public abstract Variable Modify(IChain chain, ParameterInfo parameter,
        IServiceContainer container, GenerationRules rules);

    /// <summary>
    ///     The method a decorated parameter is declared on, as <c>Namespace.DeclaringType.MethodName()</c>.
    /// </summary>
    /// <remarks>
    ///     GH-3937: these attributes validate at <b>codegen</b>, so a failure can surface on a chain the
    ///     developer did not know was being compiled — an assembly carrying <c>[WolverineModule]</c> puts every
    ///     endpoint in it into discovery. A message naming only the parameter and its element type leaves no
    ///     thread back to a recognisable type; the declaring method is that thread.
    /// </remarks>
    internal static string DescribeMember(ParameterInfo parameter)
    {
        var member = parameter.Member;
        return $"{member.DeclaringType?.FullNameInCode()}.{member.Name}()";
    }

    internal static void TryApply(MethodCall call, IServiceContainer container, GenerationRules rules, IChain chain)
    {
        var parameters = call.Method.GetParameters();
        for (int i = 0; i < parameters.Length; i++)
        {
            if (parameters[i].TryGetAttribute<WolverineParameterAttribute>(out var att))
            {
                var variable = att.Modify(chain, parameters[i], container, rules);
                call.Arguments[i] = variable;
            }
        }
    }

    protected bool tryFindIdentityVariable(IChain chain, ParameterInfo parameter, Type idType, out Variable variable)
        => tryFindIdentityVariable(chain, parameter, idType, null, out variable);

    /// <summary>
    ///     Find the value to load an entity by: the attribute's argument name, then <c>{Type}Id</c>, then <c>Id</c>, and
    ///     last (GH-6552) <paramref name="identityMemberName" />, the member the store maps as the entity's identity.
    ///     Every name counts only for a value of <paramref name="idType" />.
    /// </summary>
    protected bool tryFindIdentityVariable(IChain chain, ParameterInfo parameter, Type idType,
        string? identityMemberName, out Variable variable)
    {
        if (ArgumentName.IsNotEmpty())
        {
            if (chain.TryFindVariable(ArgumentName, ValueSource, idType, out variable))
            {
                return true;
            }
        }
        
        if (chain.TryFindVariable(parameter.ParameterType.Name + "Id", ValueSource, idType, out variable))
        {
            return true;
        }
        
        if (chain.TryFindVariable("Id", ValueSource, idType, out variable))
        {
            return true;
        }

        // GH-6552: the store's own name for the identity, such as [Identity] public Guid BookingId on BookingLookup,
        // so a message or route carrying bookingId loads it with no name spelled out. Type-checked like every step
        // above: a bookingId of another type is passed over. Last, so nothing that resolved before resolves differently.
        if (identityMemberName.IsNotEmpty() && chain.TryFindVariable(identityMemberName, ValueSource, idType, out variable))
        {
            return true;
        }

        variable = default!;
        return false;
    }

    /// <summary>
    ///     GH-6729. The fallback for an entity whose store identity is a primitive (a <c>Guid</c>, <c>string</c>,
    ///     <c>int</c> or <c>long</c>) when the message or request body carries that value as a strong-typed id under
    ///     one of the names <see cref="tryFindIdentityVariable(IChain, ParameterInfo, Type, string?, out Variable)" />
    ///     tries: the value the strong-typed id wraps, <c>command.BookingId.Value</c>, is what the entity is loaded by.
    ///     Only a strong-typed id whose wrapped value is exactly <paramref name="idType" /> qualifies, so nothing that
    ///     found a value before finds a different one now.
    /// </summary>
    protected bool tryFindWrappedIdentityVariable(IChain chain, ParameterInfo parameter, Type idType,
        string? identityMemberName, out Variable variable)
    {
        variable = default!;
        if (ValueSource is not (ValueSource.Anything or ValueSource.InputMember)) return false;
        if (chain.InputType() is not { } inputType) return false;

        foreach (var name in identityNames(parameter, identityMemberName))
        {
            var memberType = findMemberType(inputType, name);
            if (memberType == null || memberType == idType) continue;
            if (!tryUnwrap(memberType, idType, out var valueProperty)) continue;

            if (chain.TryFindVariable(name, ValueSource, memberType, out var wrapped))
            {
                variable = new MemberAccessVariable(wrapped, valueProperty);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     GH-6729. When the value was not found, but the message or request body has a member under one of the names
    ///     tried with a type other than <paramref name="idType" />: a sentence naming the mismatch and what to do about it.
    /// </summary>
    internal string? DescribeIdentityTypeMismatch(IChain chain, ParameterInfo parameter, Type idType,
        string? identityMemberName)
    {
        if (chain.InputType() is not { } inputType) return null;

        foreach (var name in identityNames(parameter, identityMemberName))
        {
            var memberType = findMemberType(inputType, name);
            if (memberType == null || memberType == idType) continue;

            var entityName = parameter.ParameterType.NameInCode();
            var inner = Nullable.GetUnderlyingType(memberType);
            var advice = inner != null && tryUnwrap(inner, idType, out _)
                ? $" A nullable strong-typed id is not unwrapped: make {inputType.NameInCode()}.{name} a non-nullable {inner.NameInCode()}, or load the {entityName} in a Load or Before method."
                : $" Wolverine unwraps a strong-typed id only when the value it wraps is a {idType.NameInCode()}. Make the two types agree, or load the {entityName} in a Load or Before method.";

            return $" {inputType.NameInCode()} has a member '{name}', but it is a {memberType.NameInCode()}, and {entityName} is identified by a {idType.NameInCode()}.{advice}";
        }

        return null;
    }

    private IEnumerable<string> identityNames(ParameterInfo parameter, string? identityMemberName)
    {
        if (ArgumentName.IsNotEmpty()) yield return ArgumentName;
        yield return parameter.ParameterType.Name + "Id";
        yield return "Id";
        if (identityMemberName.IsNotEmpty()) yield return identityMemberName;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Reads the members of a message or request type at codegen time; those types are rooted by handler and endpoint discovery. See AOT guide.")]
    private static Type? findMemberType(Type inputType, string name)
    {
        var property = inputType.GetProperties().FirstOrDefault(x => x.Name.EqualsIgnoreCase(name));
        if (property != null) return property.PropertyType;

        return inputType.GetFields().FirstOrDefault(x => x.Name.EqualsIgnoreCase(name))?.FieldType;
    }

    // A strong-typed id (JasperFx's ValueTypeInfo shape: one public value property, built by a constructor or a static
    // factory) whose wrapped value is exactly idType
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reads a strong-typed id's shape at codegen time; the id type is rooted by the message or request type.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Reads a strong-typed id's shape at codegen time; the id type is rooted by the message or request type.")]
    private static bool tryUnwrap(Type memberType, Type idType, out PropertyInfo valueProperty)
    {
        valueProperty = default!;
        if (memberType.IsPrimitive || memberType == typeof(string) || memberType == typeof(Guid)) return false;
        if (Nullable.GetUnderlyingType(memberType) != null) return false;
        if (idType != typeof(Guid) && idType != typeof(string) && idType != typeof(int) && idType != typeof(long)) return false;

        try
        {
            var info = ValueTypeInfo.ForType(memberType);
            if (info.SimpleType != idType) return false;

            valueProperty = info.ValueProperty;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
