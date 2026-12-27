namespace Wolverine.Http.AspVersioning;

/// <summary>
/// Name the API that the Wolverine HTTP endpoints within the decorated class belong to. The versioned routes
/// of an API report all of its versions, and the Asp.Versioning policies keyed by its name apply to them.
/// </summary>
/// <param name="name">The name of the API, compared without regard to case.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ApiNameAttribute(string name) : Attribute
{
    /// <summary>The name of the API.</summary>
    public string Name { get; } =
        string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("An API name cannot be blank.", nameof(name))
            : name;
}
