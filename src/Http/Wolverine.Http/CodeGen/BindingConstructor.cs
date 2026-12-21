using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;

namespace Wolverine.Http.CodeGen;

/// <summary>
///     Picks the constructor Wolverine.HTTP builds a <c>[FromQuery]</c> or <c>[AsParameters]</c> type with, and writes
///     that construction as F#
/// </summary>
internal static class BindingConstructor
{
    /// <summary>
    ///     The type's only public constructor. GH-6843: an F# record marked <c>[&lt;CLIMutable&gt;]</c> also has a
    ///     parameterless constructor beside its own record constructor, and it binds through the record constructor.
    /// </summary>
    public static ConstructorInfo For(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type type)
    {
        var constructor = TryFor(type);
        if (constructor != null) return constructor;

        var constructors = type.GetConstructors();
        if (constructors.Length > 1)
        {
            throw new InvalidHttpBindingException(
                $"Wolverine can only bind a query string to a type with only one public constructor. {type.FullNameInCode()} has multiple constructors");
        }

        // No public constructor at all fails as it always has
        return constructors.Single();
    }

    /// <summary>
    ///     <see cref="For" />, or null when there is no single constructor to bind through
    /// </summary>
    public static ConstructorInfo? TryFor(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type type)
    {
        var constructors = type.GetConstructors();
        if (constructors.Length == 1) return constructors[0];

        if (constructors.Length > 1 && type.IsFSharpRecord())
        {
            var recordConstructors = constructors.Where(x => x.GetParameters().Length > 0).ToArray();
            if (recordConstructors.Length == 1) return recordConstructors[0];
        }

        return null;
    }

    /// <summary>
    ///     F# puts an attribute written on a record field onto the field's property rather than onto the record
    ///     constructor's parameter, so a constructor parameter with no attribute of its own reads the property's
    /// </summary>
    public static ICustomAttributeProvider AttributeSourceFor(ParameterInfo parameter)
    {
        if (parameter.GetCustomAttributes(true).Length > 0) return parameter;

        return propertyFor(parameter) ?? (ICustomAttributeProvider)parameter;
    }

    /// <summary>
    ///     Is this settable property one of the fields the record constructor already binds?
    /// </summary>
    public static bool IsBoundByConstructor(ConstructorInfo constructor, PropertyInfo property)
    {
        return constructor.GetParameters()
            .Any(x => string.Equals(x.Name, property.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     The F# construction of the bound type: a record expression for an F# record, since F# code cannot call a
    ///     record's constructor positionally, or a constructor call. The type annotation picks the right record when
    ///     field names are ambiguous across opened namespaces.
    /// </summary>
    public static string FSharpConstruction(Variable variable, ConstructorInfo constructor,
        IReadOnlyList<Variable> arguments)
    {
        var type = variable.VariableType;
        string construction;
        if (type.IsFSharpRecord() && constructor.GetParameters().Length > 0)
        {
            var fields = constructor.GetParameters()
                .Zip(arguments, (p, v) => $"{fieldNameFor(p)} = {v.FSharpUsage}")
                .Join("; ");
            construction = $"{{ {fields} }}";
        }
        else
        {
            construction = $"{type.FSharpName()}({arguments.Select(x => x.FSharpUsage).Join(", ")})";
        }

        return $"let {variable.Usage} : {type.FSharpName()} = {construction}";
    }

    private static string fieldNameFor(ParameterInfo parameter)
    {
        return propertyFor(parameter)?.Name
               ?? $"{char.ToUpperInvariant(parameter.Name![0])}{parameter.Name[1..]}";
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "The declaring type is a [FromQuery] or [AsParameters] type, statically rooted via endpoint discovery and already annotated for its public properties where it is bound.")]
    private static PropertyInfo? propertyFor(ParameterInfo parameter)
    {
        return parameter.Member.DeclaringType?.GetProperties()
            .FirstOrDefault(x => string.Equals(x.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
    }
}
