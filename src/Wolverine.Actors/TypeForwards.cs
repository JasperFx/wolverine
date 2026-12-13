using System.Runtime.CompilerServices;
using Wolverine.Actors;

// GH-6284. Moved to core so Wolverine.Http can report an actor's progress from its status endpoint
[assembly: TypeForwardedTo(typeof(ActorProgress))]
[assembly: TypeForwardedTo(typeof(ActorProgressTransition))]
