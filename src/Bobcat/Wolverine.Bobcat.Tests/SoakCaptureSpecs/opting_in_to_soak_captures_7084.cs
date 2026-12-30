using System.Text.Json;
using System.Text.Json.Serialization;
using Bobcat;
using Bobcat.CritterStack;
using JasperFx;
using Microsoft.Extensions.Hosting;

namespace Wolverine.Bobcat.Tests.SoakCaptureSpecs;

[Collection(nameof(SoakCaptureCollection))]
public class opting_in_to_soak_captures(SoakDirectory soak)
{
    private static Task<IHost> startAsync(string name) => Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.ServiceName = name;
            opts.Discovery.DisableConventionalDiscovery();
        })
        .StartAsync();

    [Fact]
    public async Task does_nothing_outside_a_soak()
    {
        using var host = await startAsync("ordinary");

        await soak.OutsideASoakAsync(() =>
        {
            host.CaptureSoakFailures().ShouldBeSameAs(host);
            return Task.CompletedTask;
        });

        SoakFailureCapture.Instance.IsCapturing(host.Services).ShouldBeFalse();

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task captures_a_host_until_it_stops()
    {
        using var host = await startAsync("stopping");

        host.CaptureSoakFailures();
        SoakFailureCapture.Instance.IsCapturing(host.Services).ShouldBeTrue();

        await host.StopAsync(TestContext.Current.CancellationToken);
        SoakFailureCapture.Instance.IsCapturing(host.Services).ShouldBeFalse();
    }

    [Fact]
    public async Task says_so_when_no_host_is_left_to_read()
    {
        using var host = await startAsync("gone");
        host.CaptureSoakFailures();
        await host.StopAsync(TestContext.Current.CancellationToken);

        var capture = await soak.FailAsync(() =>
        {
            ScenarioRecorder.Current!.FailureDescription = "failed after its host was stopped";
            return Task.CompletedTask;
        });

        capture.Files.ShouldBe(["left-out.json"]);
        capture.Read("left-out.json").Lines("leftOut").ShouldHaveSingleItem().ShouldContain("no host");
    }

    [Fact]
    public async Task a_host_with_no_storage_writes_no_file()
    {
        using var host = await startAsync("nothing to read");
        host.CaptureSoakFailures();

        var capture = await soak.FailAsync(() =>
        {
            ScenarioRecorder.Current!.FailureDescription = "failed";
            return Task.CompletedTask;
        });

        capture.Record.Error.ShouldBeNull();
        capture.Files.ShouldBeEmpty();

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public class what_a_soak_capture_masks
{
    [Theory]
    [InlineData("Host=db.internal;Port=5432;Database=orders;Username=app;Password=hunter2", "hunter2,db.internal")]
    [InlineData("Server=tcp:db.internal,1433;User Id=sa;Password='hunter;2';Encrypt=true", "hunter,db.internal")]
    [InlineData("Password=hunter2;Username=app;Host=db.internal", "hunter2,db.internal")]
    [InlineData("Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=root;SharedAccessKey=hunter2=", "hunter2,orders.servicebus")]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=orders;AccountKey=hunter2==", "hunter2")]
    [InlineData("could not reach amqp://app:hunter2@broker/orders", "hunter2")]
    [InlineData("https://queue.example.com/orders?sv=1&sig=hunter2%3D", "hunter2")]
    [InlineData("Authorization: Bearer hunter2hunter2", "hunter2")]
    [InlineData("{\"access_token\": \"hunter2\"}", "hunter2")]
    [InlineData("password authentication failed for user \"app_owner\"", "app_owner")]
    [InlineData("Login failed for user 'app_owner'.", "app_owner")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.hunter2", "hunter2")]
    public void a_credential_in_any_text(string text, string secrets)
    {
        var masked = CaptureMasking.Text(text);

        masked.ShouldContain("***");
        foreach (var secret in secrets.Split(',')) masked.ShouldNotContain(secret);
    }

    [Theory]
    [InlineData("user:42")]
    [InlineData("local://durable/")]
    [InlineData("rabbitmq://queue/orders")]
    [InlineData("event-subscriptions://marten/main/localhost.postgres/parcelscans/all")]
    [InlineData("Failed to connect to 127.0.0.1:5432")]
    [InlineData("42P01: relation \"orders.wolverine_nodes\" does not exist")]
    public void not_an_ordinary_identifier(string text) => CaptureMasking.Text(text).ShouldBe(text);

    public record Card([Pii] string Holder, string Scheme);

    [JsonConverter(typeof(OpaqueConverter))]
    public record Opaque([property: Pii] string Holder);

    public class OpaqueConverter : JsonConverter<Opaque>
    {
        public override Opaque Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, Opaque value, JsonSerializerOptions options) => writer.WriteStringValue(value.Holder);
    }

    public class Account
    {
        [Pii]
        public string Email { get; set; } = "ada@example.com";

        [Pii]
        public DateOnly? Born { get; set; } = new DateOnly(1815, 12, 10);

        [Pii]
        public string? Middle { get; set; }

        [Pii]
        public string Field = "Ada";

        public string ApiKey { get; set; } = "hunter2";
        public string Plan { get; set; } = "gold";
        public List<Card> Cards { get; set; } = [new("Ada Lovelace", "visa")];
        public Opaque Opaque { get; set; } = new("Ada Lovelace");
        public List<Opaque> Opaques { get; set; } = [new("Ada Lovelace")];
    }

    [Fact]
    public void pii_and_credentials_in_data()
    {
        var data = CaptureData.Node(new Account())!;
        var text = data.ToJsonString();

        data.Text("Plan").ShouldBe("gold");
        data.Text("Email").ShouldBe("***");
        data.Text("Born").ShouldBe("***");
        data.Text("Middle").ShouldBeNull();
        data.Text("Field").ShouldBe("***");
        data.Text("ApiKey").ShouldBe("***");
        data.Rows("Cards")[0].Text("Holder").ShouldBe("***");
        data.Rows("Cards")[0].Text("Scheme").ShouldBe("visa");
        data.Text("Opaque").ShouldBe("***");
        data.Text("Opaques").ShouldBe("***");
        text.ShouldNotContain("Ada");
        text.ShouldNotContain("1815");
    }

    [Fact]
    public void data_that_cannot_be_written_is_a_line_and_not_an_exception()
        => CaptureData.Node(new { Callback = new Action(() => { }) })!.ToString().ShouldStartWith("could not be written as JSON");

    [Fact]
    public void an_exception_keeps_its_text_only_when_the_infrastructure_raised_it()
    {
        var failure = new InvalidOperationException("Ada Lovelace has no address", new TimeoutException("no answer from the server"));

        CaptureMasking.Describe(failure, includeData: false).ShouldBe("InvalidOperationException <- TimeoutException: no answer from the server");
        CaptureMasking.Describe(failure, includeData: true).ShouldContain("Ada Lovelace");
    }
}
