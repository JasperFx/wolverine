using System.Net;
using Azure;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class ConsumerGroupVerifierTests
{
    private readonly FakeCredential theCredential = new();
    private readonly WarningLogger theLogger = new();
    private readonly List<HttpRequestMessage> theRequests = [];
    private Uri? theManagementEndpoint;

    private Task verifyAsync(HttpStatusCode status, string body = "{}")
    {
        return verifyAsync(() => new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private async Task verifyAsync(Func<HttpResponseMessage> respond)
    {
        await using var transport = new AzureEventHubsTransport
        {
            FullyQualifiedNamespace = "myns.servicebus.windows.net", TokenCredential = theCredential
        };

        var verifier = new ConsumerGroupVerifier("sub", "my group", theManagementEndpoint)
        {
            HandlerSource = () => new FakeHandler(theRequests, respond)
        };

        await verifier.VerifyAsync(transport.Hubs["orders"], theLogger, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task asks_azure_for_the_group()
    {
        await verifyAsync(HttpStatusCode.OK);

        var request = theRequests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.RequestUri!.AbsoluteUri.ShouldBe(
            "https://management.azure.com/subscriptions/sub/resourceGroups/my%20group/providers/Microsoft.EventHub/namespaces/myns/eventhubs/orders/consumergroups/%24Default?api-version=2024-01-01");
        request.Headers.Authorization!.ToString().ShouldBe("Bearer token");
        theCredential.Scopes.ShouldBe(["https://management.azure.com/.default"]);
        theLogger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task can_ask_another_cloud()
    {
        theManagementEndpoint = new Uri("https://management.usgovcloudapi.net/");

        await verifyAsync(HttpStatusCode.OK);

        theRequests.Single().RequestUri!.Host.ShouldBe("management.usgovcloudapi.net");
        theCredential.Scopes.ShouldBe(["https://management.usgovcloudapi.net/.default"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "Azure has no consumer group '$Default' of event hub 'orders'")]
    [InlineData(HttpStatusCode.Forbidden, "Not allowed to look up consumer group '$Default'")]
    [InlineData(HttpStatusCode.Unauthorized, "Not allowed to look up consumer group '$Default'")]
    public async Task a_definite_no_stops_the_application(HttpStatusCode status, string expected)
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            verifyAsync(status, """{"error":{"code":"x","message":"What Azure says"}}"""));

        ex.Message.ShouldContain(expected);
        ex.Message.ShouldContain("What Azure says");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task no_answer_is_only_logged(HttpStatusCode status)
    {
        await verifyAsync(status, "<html>not json</html>");
        theLogger.Warnings.ShouldHaveSingleItem().ShouldContain("Could not verify consumer group '$Default'");
    }

    [Fact]
    public async Task an_unreachable_azure_is_only_logged()
    {
        await verifyAsync(() => throw new HttpRequestException("no network"));
        theLogger.Warnings.ShouldHaveSingleItem().ShouldContain("Could not verify consumer group '$Default'");
    }

    [Fact]
    public void needs_a_token_credential()
    {
        Should.Throw<InvalidOperationException>(() => new WolverineOptions()
                .UseAzureEventHubs("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b")
                .VerifyConsumerGroups("sub", "group"))
            .Message.ShouldContain("TokenCredential");

        Should.Throw<InvalidOperationException>(() => new WolverineOptions()
                .UseAzureEventHubs("myns.servicebus.windows.net", new AzureNamedKeyCredential("a", "b"))
                .VerifyConsumerGroups("sub", "group"))
            .Message.ShouldContain("TokenCredential");

        new WolverineOptions().UseAzureEventHubs("myns.servicebus.windows.net", theCredential)
            .VerifyConsumerGroups("sub", "group");
    }

    private class FakeHandler(List<HttpRequestMessage> requests, Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requests.Add(request);
            return Task.FromResult(respond());
        }
    }

    private class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}

public class FakeCredential : TokenCredential
{
    public List<string> Scopes { get; } = [];

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        Scopes.AddRange(requestContext.Scopes);
        return new AccessToken("token", DateTimeOffset.UtcNow.AddHours(1));
    }

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
