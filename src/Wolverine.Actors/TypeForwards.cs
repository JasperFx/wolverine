using System.Runtime.CompilerServices;
using Wolverine.Actors;

// GH-6284. Moved to core so Wolverine.Http can report an actor's progress from its status endpoint
[assembly: TypeForwardedTo(typeof(ActorProgress))]
[assembly: TypeForwardedTo(typeof(ActorProgressTransition))]

// GH-7047. Moved to core so Wolverine.Http and Wolverine.Grpc can answer an ask's outcomes with a status code
[assembly: TypeForwardedTo(typeof(ActorAskRefusal))]
[assembly: TypeForwardedTo(typeof(ActorAskTimeoutException))]
[assembly: TypeForwardedTo(typeof(ActorAskRefusedException))]
[assembly: TypeForwardedTo(typeof(ActorAskFailedException))]
