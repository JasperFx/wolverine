using System.Collections.Concurrent;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// GH-6939. The actors the ask specifications are written about: a thermostat that callers outside any actor ask about
// its readings, and relays that ask one another from inside their own handlers

public record InstallThermostat([property: SagaIdentity] Guid ThermostatId);

public record RecordTemperature([property: SagaIdentity] Guid ThermostatId, double Value);

/// <summary>Recorded only once the thermostat's valve (<see cref="Valve" />, keyed by the thermostat) is opened</summary>
public record RecordTemperatureSlowly([property: SagaIdentity] Guid ThermostatId, double Value);

/// <summary>Asked of a thermostat: its readings</summary>
public record WhatAreYourReadings([property: SagaIdentity] Guid ThermostatId);

/// <summary>Asked of a thermostat: take a reading, then answer with every reading. A reading below zero fails</summary>
public record TakeTemperature([property: SagaIdentity] Guid ThermostatId, double Value);

/// <summary>Asked of a thermostat: answer only after a long time, unless told to stop</summary>
public record ThinkHardAboutIt([property: SagaIdentity] Guid ThermostatId);

/// <summary>A thermostat's answer</summary>
public record ThermostatReadings(double[] Readings);

[WolverineIgnore]
[Actor("thermostat")]
public class Thermostat : Actor
{
    /// <summary>How many times each thermostat's TakeTemperature handler ran, kept outside its state</summary>
    public static readonly ConcurrentDictionary<Guid, int> TakeTemperatureRuns = new();

    /// <summary>The thermostats whose long answer was told to stop</summary>
    public static readonly ConcurrentDictionary<Guid, bool> ToldToStop = new();

    public Guid Id { get; set; }
    public List<double> Readings { get; set; } = [];

    public static Thermostat Start(InstallThermostat command) => new() { Id = command.ThermostatId };

    public void Handle(RecordTemperature command) => Readings.Add(command.Value);

    public async Task Handle(RecordTemperatureSlowly command)
    {
        await Valve.PassageOf(Id);
        Readings.Add(command.Value);
    }

    public ThermostatReadings Handle(WhatAreYourReadings question) => new(Readings.ToArray());

    public ThermostatReadings Handle(TakeTemperature command)
    {
        TakeTemperatureRuns.AddOrUpdate(Id, 1, (_, runs) => runs + 1);
        if (command.Value < 0) throw new InvalidOperationException($"A thermostat cannot read {command.Value}");

        Readings.Add(command.Value);
        return new ThermostatReadings(Readings.ToArray());
    }

    public async Task<ThermostatReadings> Handle(ThinkHardAboutIt question, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(10.Seconds(), cancellation);
        }
        catch (OperationCanceledException)
        {
            ToldToStop[Id] = true;
            throw;
        }

        return new ThermostatReadings(Readings.ToArray());
    }
}

/// <summary>Asks the first relay of <paramref name="Onward" /> to pass the rest on, and so on. The last one just answers</summary>
public record PassAlong([property: SagaIdentity] Guid RelayId, Guid[] Onward);

public record PassedAlong(string Outcome);

/// <summary>
///     A relay. Told or asked to pass something along, it asks the next relay from inside its own handler, and writes down
///     what came of its ask: "answered", "refused: {reason}" or "timed out". The last relay of the line writes down
///     "the end"
/// </summary>
[WolverineIgnore]
[Actor("relay")]
public class Relay : Actor
{
    public Guid Id { get; set; }
    public List<string> Outcomes { get; set; } = [];

    public async Task<PassedAlong> StartOrHandle(PassAlong command, IMessageContext context)
    {
        Id = command.RelayId;
        if (command.Onward.Length == 0)
        {
            Outcomes.Add("the end");
            return new PassedAlong("the end");
        }

        string outcome;
        try
        {
            await context.AskActorAsync<PassedAlong>(new PassAlong(command.Onward[0], command.Onward[1..]), 10.Seconds());
            outcome = "answered";
        }
        catch (ActorAskRefusedException e)
        {
            outcome = $"refused: {e.Reason}";
        }
        catch (ActorAskTimeoutException)
        {
            outcome = "timed out";
        }

        Outcomes.Add(outcome);
        return new PassedAlong(outcome);
    }
}
