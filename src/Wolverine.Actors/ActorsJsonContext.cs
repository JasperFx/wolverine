using System.Text.Json.Serialization;
using Wolverine.Runtime.Serialization;

namespace Wolverine.Actors;

/// <summary>
///     GH-7106. The JSON metadata of the messages this package sends, so an application with a source generated context of
///     its own does not have to list them. An actor's slot can receive any of the first group, and Wolverine's nodes send
///     the second to each other
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(StopActor))]
[JsonSerializable(typeof(PassivateActor))]
[JsonSerializable(typeof(PauseActor))]
[JsonSerializable(typeof(ResumeActor))]
[JsonSerializable(typeof(CancelActorStep))]
[JsonSerializable(typeof(ControlActorReminder))]
[JsonSerializable(typeof(PurgeActorTenant))]
[JsonSerializable(typeof(QueryActorProgress))]
[JsonSerializable(typeof(ActorProgressReport))]
[JsonSerializable(typeof(QueryDeepestActorMailboxes))]
[JsonSerializable(typeof(DeepestActorMailboxes))]
[JsonSerializable(typeof(ApplyActorPause))]
[JsonSerializable(typeof(ActorPauseApplied))]
[JsonSerializable(typeof(AwaitActorParking))]
[JsonSerializable(typeof(ActorParkingAwaited))]
[JsonSerializable(typeof(ApplyActorStepCancel))]
[JsonSerializable(typeof(ActorStepCancelApplied))]
[JsonSerializable(typeof(ApplyActorTenantPurge))]
[JsonSerializable(typeof(ActorTenantPurgeApplied))]
internal sealed partial class ActorsJsonContext : JsonSerializerContext
{
    /// <summary>
    ///     Put this context behind whatever the application registered, so the application's own metadata still answers
    ///     first for a type both know. Done as the host starts, not in <c>UseActors()</c> itself, because the application
    ///     may set its serializer after that call
    /// </summary>
    public static void AppendTo(WolverineOptions options)
    {
        foreach (var serializer in options.ToSerializerDictionary().Values.OfType<SystemTextJsonSerializer>())
        {
            var json = serializer.Options;

            // With no resolver registered the serializer uses reflection for every type, and a resolver that knows only
            // these types would take its place. Options that were already used cannot be changed any more: an application
            // that shares such options with something else lists these types itself, as before
            if (json.TypeInfoResolver == null || json.IsReadOnly || json.TypeInfoResolverChain.Contains(Default)) continue;

            json.TypeInfoResolverChain.Add(Default);
        }
    }
}
