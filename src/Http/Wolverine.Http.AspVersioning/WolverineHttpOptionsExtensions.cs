namespace Wolverine.Http.AspVersioning;

public static class WolverineHttpOptionsExtensions
{
    /// <summary>
    /// Enable API versioning support via integration with <c>Asp.Versioning.Http</c>. The first call
    /// registers an <c>AspVersioningPolicy</c> that applies versioning semantics at bootstrap time.
    /// Subsequent calls are no-ops.
    /// </summary>
    /// <remarks>
    /// An exception will be thrown during startup if Asp.Versioning is not configured, or if Wolverine's
    /// native API versioning (<c>UseApiVersioning()</c>) is also enabled. An endpoint that sets one of the
    /// <see cref="HttpChain"/> versioning properties that only native versioning reads gets a warning in
    /// the log at startup, since the bridge ignores them. So does one that declares a version it does not serve
    /// with Asp.Versioning's <c>HasApiVersion()</c> or <c>HasDeprecatedApiVersion()</c>.
    /// </remarks>
    public static void UseAspVersioning(this WolverineHttpOptions httpOptions) =>
        httpOptions.UseAspVersioning(_ => { });

    /// <summary>
    /// Enable API versioning support via integration with <c>Asp.Versioning.Http</c>, and configure it.
    /// Subsequent calls accumulate configuration onto the same options.
    /// </summary>
    /// <inheritdoc cref="UseAspVersioning(WolverineHttpOptions)" path="/remarks"/>
    /// <param name="httpOptions">The Wolverine HTTP options to enable the integration on.</param>
    /// <param name="configure">An action to configure the <see cref="WolverineAspVersioningOptions"/>.</param>
    public static void UseAspVersioning(
        this WolverineHttpOptions httpOptions,
        Action<WolverineAspVersioningOptions> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configure);

        var policy = httpOptions.Policies.OfType<AspVersioningPolicy>().FirstOrDefault();
        if (policy is null)
        {
            policy = new AspVersioningPolicy();
            httpOptions.Policies.Add(policy);
        }

        configure(policy.Options);
    }
}
