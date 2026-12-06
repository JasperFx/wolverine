using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;

namespace TodoWebService;

#region sample_hello_world_with_wolverine_http
public class HelloEndpoint
{
    [WolverineGet("/")]
    public string Get() => "Hello.";
}

#endregion
