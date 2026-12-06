using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;

namespace Pinger;

// The Pinger and the Ponger don't share a messages assembly: each has its own copy of
// these two types. [MessageIdentity] gives each type the same name on the wire in both
// applications, so Wolverine can match them up. With a shared assembly you wouldn't need it
[MessageIdentity("Ping")]
public record PingMessage(int Number);

[MessageIdentity("Pong")]
public record PongMessage(int Number);
