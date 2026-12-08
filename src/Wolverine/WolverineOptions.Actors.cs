using Wolverine.Actors;

namespace Wolverine;

public sealed partial class WolverineOptions
{
    /// <summary>
    ///     GH-6255. Set by <c>opts.UseActors()</c> from the WolverineFx.Actors package, or null when actors are not
    ///     turned on
    /// </summary>
    internal IActorsFeature? Actors { get; set; }
}
