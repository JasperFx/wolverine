using System.Globalization;
using System.Text.Json;
using Alba;
using Bobcat;
using Bobcat.Xunit;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Actors;

namespace ActorTests.Specs;

// GH-7047. The HTTP endpoints Wolverine generates for asking an actor, opts.AskActor<TMessage, TAnswer>(url) in
// MapWolverineEndpoints(): the request body is the message, asked through the actor's mailbox, and each outcome of the ask
// has a fixed status. The endpoints are registered on HttpActorSpecHost (reading_an_actors_state_over_http.cs). The
// gRPC twin, [AskActor] on a code-first contract method, is tested in ActorTests/Grpc/asking_an_actor_over_grpc_7047.cs
[BobcatFeature("Asking an actor over HTTP")]
[Collection<HostOf<asking_an_actor_over_http, HttpActorSpecHost>>]
public abstract class asking_an_actor_over_http(HttpActorSpecHost app)
    : ActorVocabulary(app.Host)
{
    private readonly Guid theThermostat = Guid.NewGuid();
    private IScenarioResult? _response;

    [BobcatRule("An answered ask is the 200 response, with the actor's answer as its body")]
    public class an_answered_ask(HttpActorSpecHost app) : asking_an_actor_over_http(app)
    {
        [BobcatSpec]
        public async Task an_answered_ask_is_the_response()
        {
            await GivenThermostat(theThermostat, "20.5");

            await WhenPostedTakeTemperature(theThermostat, 21.0);

            ThenTheStatusIs(200);
            await ThenTheBodyHasTheReadings("20.5, 21");
        }
    }

    [BobcatRule("A refused ask answers 409, with the reason it was refused")]
    public class a_refused_ask(HttpActorSpecHost app) : asking_an_actor_over_http(app)
    {
        [BobcatSpec]
        public async Task an_ask_to_a_paused_actor_answers_409()
        {
            await GivenThermostat(theThermostat, "20.5");
            await GivenPaused(theThermostat, "The sensor is being recalibrated");

            await WhenPostedTakeTemperature(theThermostat, 21.0);

            ThenTheStatusIs(409);
            await ThenTheProblemIs("The actor refused the ask", "reason", "Paused");
        }
    }

    [BobcatRule("An ask that is not answered in time answers 504")]
    public class an_ask_without_an_answer_in_time(HttpActorSpecHost app) : asking_an_actor_over_http(app)
    {
        [BobcatSpec]
        public async Task an_ask_that_is_not_answered_in_time_answers_504()
        {
            await GivenThermostat(theThermostat, "20.5");

            await WhenPostedThinkHardAboutIt(theThermostat);

            ThenTheStatusIs(504);
            await ThenTheProblemIs("The actor did not answer in time", "timeoutMilliseconds", "1000");
        }
    }

    [BobcatRule("An ask whose handler fails answers 500, without the handler's failure, which is logged on the server")]
    public class an_ask_whose_handler_fails(HttpActorSpecHost app) : asking_an_actor_over_http(app)
    {
        [BobcatSpec]
        public async Task an_ask_whose_handler_fails_answers_500()
        {
            await GivenThermostat(theThermostat, "20.5");

            await WhenPostedTakeTemperature(theThermostat, -1.0);

            ThenTheStatusIs(500);
            await ThenTheProblemDetailIs("The actor's handler failed the ask",
                "The actor's handler failed the ask. The failure is logged on the server.", "A thermostat cannot read -1");
        }
    }

    [Given("the thermostat {id} is installed with the readings {readings}")]
    public async Task GivenThermostat(Guid id, string readings)
    {
        await GivenReceived(new InstallThermostat(id));
        foreach (var value in readings.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            await GivenReceived(new RecordTemperature(id, double.Parse(value, CultureInfo.InvariantCulture)));
        }
    }

    [Given("an operator has paused the thermostat {id} because {reason}")]
    public async Task GivenPaused(Guid id, string reason)
    {
        var result = await theRegistry.PauseAsync(UriOf(typeof(Thermostat), id), reason);
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("POST /thermostats/temperatures asks the thermostat {id} to take the temperature {value}")]
    public async Task WhenPostedTakeTemperature(Guid id, double value) =>
        _response = await app.Host.Scenario(x =>
        {
            x.Post.Json(new TakeTemperature(id, value)).ToUrl("/thermostats/temperatures");
            x.IgnoreStatusCode();
        });

    [When("POST /thermostats/questions, whose ask waits 1 second, asks the thermostat {id} to think hard about it")]
    public async Task WhenPostedThinkHardAboutIt(Guid id) =>
        _response = await app.Host.Scenario(x =>
        {
            x.Post.Json(new ThinkHardAboutIt(id)).ToUrl("/thermostats/questions");
            x.IgnoreStatusCode();
        });

    [Then("the response status is {status}")]
    public void ThenTheStatusIs(int status) =>
        SpecAssert.Check("status", _response?.Context.Response.StatusCode ?? -1, status);

    [Then("the response body is the thermostat's answer, with the readings {readings}")]
    public async Task ThenTheBodyHasTheReadings(string readings)
    {
        var answer = await _response!.ReadAsJsonAsync<ThermostatReadings>();
        SpecAssert.Check("readings",
            string.Join(", ", (answer?.Readings ?? []).Select(x => x.ToString(CultureInfo.InvariantCulture))), readings);
    }

    [Then("the response is the problem {title}, whose {extension} is {value}")]
    public async Task ThenTheProblemIs(string title, string extension, string value)
    {
        var problem = await _response!.ReadAsJsonAsync<ProblemDetails>();
        SpecAssert.Check("title", problem?.Title, title);
        SpecAssert.Check(extension,
            problem?.Extensions.TryGetValue(extension, out var found) == true ? stringOf(found) : null, value);
    }

    [Then("the response is the problem {title}, whose detail is {detail} and leaves out the handler's failure {failure}")]
    public async Task ThenTheProblemDetailIs(string title, string detail, string failure)
    {
        var problem = await _response!.ReadAsJsonAsync<ProblemDetails>();
        SpecAssert.Check("title", problem?.Title, title);
        SpecAssert.Check("detail", problem?.Detail, detail);
        SpecAssert.Fact(problem?.Detail?.Contains(failure) != true, $"the detail leaves out '{failure}'");
    }

    private static string? stringOf(object? value) =>
        value is JsonElement element ? element.ToString() : value?.ToString();
}
